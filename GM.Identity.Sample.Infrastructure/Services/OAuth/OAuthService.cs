using System.IdentityModel.Tokens.Jwt;
using System.Net.Http.Json;
using GM.Exceptions;
using GM.Identity;
using GM.Identity.Sample.Application.Infrastructure.Services.OAuth;
using GM.Identity.Sample.Infrastructure.Options;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;
using StackExchange.Redis;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace GM.Identity.Sample.Infrastructure.Services.OAuth;

/// <summary>
/// Drives external-identity ("social" / enterprise) login for every configured provider through two shapes:
/// OpenID Connect providers (Google, Microsoft, LinkedIn, Apple, any enterprise OIDC IdP) whose token response
/// carries an <c>id_token</c> we read the email claim from, and plain OAuth 2.0 providers (Facebook, GitHub)
/// whose access token we use to call a userinfo endpoint. Adding a compliant OIDC provider is configuration-only.
/// The PKCE verifier is held in Redis (distributed, single-use) between the redirect and the callback.
/// </summary>
public class OAuthService(
    IOptions<OAuthOptions> options,
    IOptions<ExternalLoginOptions> externalLogin,
    IHttpClientFactory httpClientFactory,
    IConnectionMultiplexer redis,
    IConfiguration configuration) : IOAuthService
{
    // The PKCE verifier for an external-login round trip is held in Redis, keyed by the opaque state value, so
    // the state survives across the two requests (redirect, then callback) regardless of which instance handles
    // each — distributed and thread-safe, unlike a process-local dictionary — and self-evicts if the user never
    // returns. It is single-use: the callback consumes it atomically (GETDEL).
    private const string StateKeyPrefix = "gm-identity:oauth:pkce:";
    private static readonly TimeSpan StateTtl = TimeSpan.FromMinutes(10);

    private readonly OAuthOptions _providers = options.Value;
    private readonly ExternalLoginOptions _externalLogin = externalLogin.Value;

    public async Task<string> GetRedirectUri(GetRedirectUriDto request, CancellationToken cancellationToken)
    {
        var (name, provider) = ResolveProvider(request.Provider);

        // An app's own address can't be registered with a provider: it goes through our callback, and since
        // another app could claim the same scheme, the caller must bind the sign-in to a secret only it holds.
        var isApp = _externalLogin.ReturnUris.Contains(request.RedirectUri, StringComparer.Ordinal)
                    || IsSignInOnly(request.RedirectUri);
        if (isApp && string.IsNullOrWhiteSpace(request.CodeChallenge))
            throw new ValidationException("A code challenge is required to sign in from an app.");
        if (isApp && string.IsNullOrWhiteSpace(_externalLogin.CallbackUrl))
            throw new CustomException($"'{ExternalLoginOptions.SectionName}:CallbackUrl' is not configured.");

        var codeVerifier = PkceHelper.GenerateCodeVerifier();
        var login = new PendingLogin(
            name, codeVerifier, isApp ? _externalLogin.CallbackUrl! : request.RedirectUri, request.RedirectUri, request.CodeChallenge);
        var state = Guid.NewGuid().ToString("N");

        // Bind the sign-in to this state for the callback to reclaim (single-use, auto-expiring).
        await redis.GetDatabase().StringSetAsync(StateKeyPrefix + state, JsonSerializer.Serialize(login), StateTtl);

        var query = new Dictionary<string, string?>
        {
            ["client_id"] = provider.ClientId,
            ["redirect_uri"] = login.ProviderRedirectUri,
            ["response_type"] = "code",
            ["scope"] = provider.Scope,
            ["code_challenge"] = PkceHelper.GenerateCodeChallenge(codeVerifier),
            ["code_challenge_method"] = "S256",
            ["state"] = state,
        };

        // Provider-specific extras (Google's access_type/prompt, Apple's response_mode=form_post, …).
        foreach (var (key, value) in provider.AdditionalAuthorizationParameters)
            query[key] = value;

        return QueryHelpers.AddQueryString(provider.AuthorizationEndpoint, query);
    }

    public async Task<string?> FindReturnUri(string state)
    {
        var login = ReadPendingLogin(await redis.GetDatabase().StringGetAsync(StateKeyPrefix + state));

        // Only app sign-ins come through the callback; the address was checked against the allowed ones at the start.
        return login is not null && login.ProviderRedirectUri != login.RedirectUri ? login.RedirectUri : null;
    }

    public async Task<ExternalIdentity> CompleteLogin(CompleteExternalLoginDto request, CancellationToken cancellationToken)
    {
        var (name, provider) = ResolveProvider(request.Provider);

        // Atomically fetch-and-delete the sign-in bound to this state: a missing value means an unknown,
        // already-consumed, or expired state (replay/forgery) — reject it, like one started for another provider,
        // address or caller.
        var login = ReadPendingLogin(await redis.GetDatabase().StringGetDeleteAsync(StateKeyPrefix + request.State));
        if (login is null || login.Provider != name || login.RedirectUri != request.RedirectUri || !IsSameCaller(login, request))
            throw new ValidationException("Missing or invalid state");

        var token = await ExchangeCodeAsync(name, provider, request.Code, login, cancellationToken);

        var profile = provider.Kind switch
        {
            ProviderKind.Oidc => ReadIdToken(token, provider),
            ProviderKind.OAuth2 => await ReadUserInfoAsync(token, provider, cancellationToken),
            _ => throw new CustomException($"Unsupported provider kind '{provider.Kind}'."),
        };

        if (string.IsNullOrWhiteSpace(profile.Email))
            throw new ValidationException($"{name} did not share an email address.");

        // Accounts are matched by email, so an address the person never proved to own would open someone else's.
        if (!profile.IsEmailVerified && !provider.EmailIsAlwaysVerified)
            throw new ValidationException($"The email address on this {name} account is not verified.");

        return new ExternalIdentity(
            name, profile.Email, profile.FirstName, profile.LastName, CanRegister: !IsSignInOnly(login.RedirectUri));
    }

    private bool IsSignInOnly(string redirectUri) =>
        _externalLogin.SignInOnlyReturnUris.Contains(redirectUri, StringComparer.Ordinal);

    // The sign-in between the redirect and its completion. ProviderRedirectUri is what the provider was told (and must
    // be told again with the code); RedirectUri is what the caller asked for.
    private sealed record PendingLogin(
        string Provider, string CodeVerifier, string ProviderRedirectUri, string RedirectUri, string? CodeChallenge);

    private sealed record Profile(string? Email, bool IsEmailVerified, string? FirstName, string? LastName);

    private static PendingLogin? ReadPendingLogin(RedisValue value) =>
        value.IsNullOrEmpty ? null : JsonSerializer.Deserialize<PendingLogin>(value.ToString());

    private static bool IsSameCaller(PendingLogin login, CompleteExternalLoginDto request) =>
        string.IsNullOrEmpty(login.CodeChallenge)
        || (!string.IsNullOrEmpty(request.CodeVerifier)
            && string.Equals(PkceHelper.GenerateCodeChallenge(request.CodeVerifier), login.CodeChallenge, StringComparison.Ordinal));

    // Exchanges the authorization code for the provider's token response and returns the configured token
    // (id_token for OIDC, access_token for OAuth2). Sends Accept: application/json (GitHub returns form-encoded
    // otherwise) and a User-Agent (required by the GitHub API).
    private async Task<string> ExchangeCodeAsync(
        string providerName, OAuthProviderOptions provider, string code, PendingLogin login, CancellationToken cancellationToken)
    {
        var clientSecret = ResolveClientSecret(providerName, provider);

        var client = httpClientFactory.CreateClient();
        client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        client.DefaultRequestHeaders.UserAgent.ParseAdd("GM.Identity.Sample");

        var tokenResp = await client.PostAsync(provider.TokenEndpoint,
            new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["client_id"] = provider.ClientId,
                ["client_secret"] = clientSecret,
                ["code"] = code,
                ["code_verifier"] = login.CodeVerifier,
                ["redirect_uri"] = login.ProviderRedirectUri,
                ["grant_type"] = "authorization_code"
            }), cancellationToken);

        if (!tokenResp.IsSuccessStatusCode)
            throw new CustomException(
                $"Failed to exchange code with {providerName}, statusCode: {(int)tokenResp.StatusCode}");

        var tokenJson =
            await tokenResp.Content.ReadFromJsonAsync<Dictionary<string, object>>(cancellationToken: cancellationToken);
        var token = tokenJson is not null && tokenJson.TryGetValue(provider.TokenName, out var value)
            ? value?.ToString()
            : null;

        if (string.IsNullOrEmpty(token))
            throw new CustomException($"The provider '{providerName}' response did not contain '{provider.TokenName}'.");

        return token;
    }

    // For Apple the client secret is a per-request ES256 JWT built from the .p8 private key; every other
    // provider uses a static secret. Both are read from configuration at exchange time, so they can come from
    // any secret layer GM.Secrets loads (appsecrets.json, Doppler, AWS, Azure Key Vault, Vault) and a rotated
    // value applies on the next login without a restart.
    private string ResolveClientSecret(string providerName, OAuthProviderOptions provider)
    {
        if (provider.SecretKind == SecretKind.AppleJwt)
            return AppleClientSecretGenerator.Generate(provider, RequiredSecret($"OAuth:{providerName}:PrivateKey"));

        return RequiredSecret($"OAuth:{providerName}:ClientSecret");
    }

    // The error names the key, never a value.
    private string RequiredSecret(string key)
    {
        var value = configuration[key];
        return string.IsNullOrWhiteSpace(value)
            ? throw new CustomException($"Secret '{key}' is not configured.")
            : value;
    }

    // Straight from the provider's token endpoint over TLS, so the signature needs no separate check (OpenID Connect
    // Core 3.1.3.7); that it was issued to us still does.
    private static Profile ReadIdToken(string idToken, OAuthProviderOptions provider)
    {
        var jwt = new JwtSecurityTokenHandler().ReadJwtToken(idToken);
        if (!jwt.Audiences.Contains(provider.ClientId, StringComparer.Ordinal))
            throw new ValidationException("The provider's token was issued to another application.");

        string? Claim(string type) => jwt.Claims.FirstOrDefault(c => c.Type == type)?.Value;

        // Apple sends "true" as a string, Google as a boolean; both read as text here.
        var isVerified = string.Equals(Claim("email_verified"), "true", StringComparison.OrdinalIgnoreCase);
        return new Profile(Claim(provider.EmailClaim), isVerified, Claim("given_name"), Claim("family_name"));
    }

    // Calls the provider's userinfo endpoint with the access token and extracts the email. Handles both an
    // object response (Facebook: read the configured field) and an array response (GitHub /user/emails: pick
    // the primary verified address).
    private async Task<Profile> ReadUserInfoAsync(
        string accessToken, OAuthProviderOptions provider, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(provider.UserDetailsEndpoint))
            throw new CustomException("An OAuth2 provider must configure a UserDetailsEndpoint.");

        var client = httpClientFactory.CreateClient();
        client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        client.DefaultRequestHeaders.UserAgent.ParseAdd("GM.Identity.Sample");

        var url = provider.UserDetailsEndpoint!;
        if (provider.UserInfoTokenPlacement == UserInfoTokenPlacement.Query)
        {
            var separator = url.Contains('?') ? '&' : '?';
            url = $"{url}{separator}access_token={Uri.EscapeDataString(accessToken)}";
        }
        else
        {
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        }

        var response = await client.GetAsync(url, cancellationToken);
        if (!response.IsSuccessStatusCode)
            throw new CustomException($"Failed to fetch user info, statusCode: {(int)response.StatusCode}");

        var payload = await response.Content.ReadAsStringAsync(cancellationToken);
        using var doc = JsonDocument.Parse(payload);

        // GitHub's /user/emails returns an array of { email, primary, verified }.
        if (doc.RootElement.ValueKind == JsonValueKind.Array)
            return PickPrimaryEmail(doc.RootElement);

        string? Field(string name) => doc.RootElement.TryGetProperty(name, out var field) ? field.GetString() : null;
        return new Profile(Field(provider.EmailField), false, Field("first_name"), Field("last_name"));
    }

    // From an array of email records, the primary address if it is verified, else any verified one.
    private static Profile PickPrimaryEmail(JsonElement emails)
    {
        static bool IsTrue(JsonElement entry, string name) =>
            entry.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.True;

        var email = emails.EnumerateArray()
            .Where(entry => IsTrue(entry, "verified") && entry.TryGetProperty("email", out _))
            .OrderByDescending(entry => IsTrue(entry, "primary"))
            .Select(entry => entry.GetProperty("email").GetString())
            .FirstOrDefault();
        return new Profile(email, true, null, null);
    }

    // The provider with its name as configured, whatever case the caller used.
    private (string Name, OAuthProviderOptions Options) ResolveProvider(string provider)
    {
        var match = _providers.FirstOrDefault(p => string.Equals(p.Key, provider, StringComparison.OrdinalIgnoreCase));
        return match.Value is null
            ? throw new CustomException($"Unknown external identity provider '{provider}'.")
            : (match.Key, match.Value);
    }
}
