using GM.Identity.Sample.Application.Events.Users;
using GM.Identity.Sample.Domain.BoundedContext.AuthorizationBoundedContext.UserSessionAggregate;
using GM.Identity.Sample.Domain.BoundedContext.IdentityBoundedContext.UserAggregate;
using GM.Identity.Sample.Domain.BoundedContext.IdentityBoundedContext.UserTwoFactorAuthTypeAggregate;
using GM.Identity.Sample.Domain.BoundedContext.MessagingBoundedContext.OutboxMessageAggregate;
using GM.Identity.Sample.Domain.Enums;
using GM.Identity.Sample.Persistence.Context;
using GM.Testing;
using GM.Testing.AspNetCore;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

using System;
using System.Collections.Generic;
using System.IdentityModel.Tokens.Jwt;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace GM.Identity.Sample.Tests;

/// <summary>
/// End-to-end proof of Google / Facebook / Apple sign-in from an app: authorization URL, provider callback, return
/// to the app and token exchange, with the providers' own endpoints faked. Covers who gets an account, who is
/// refused, and the second factor. Requires Postgres + Redis; no-ops if they aren't reachable.
/// </summary>
public sealed class ExternalSignInEndToEndTests : IAsyncLifetime
{
    private const string ClientId = "11111111-1111-1111-1111-111111111111";
    private const string ClientSecret = "secret";
    private const string GoogleClientId = "google-test-client";
    private const string AppleClientId = "apple-test-client";
    private const string AppUri = "helpio://auth/callback";
    private const string SignInOnlyAppUri = "helpio-specialist://auth/callback";
    private const string CallbackUrl = "http://localhost:5000/connect/external/callback";
    private const string Password = "Correct123!";

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private readonly FakeProvider _provider = new();
    private readonly ProviderFactory _factory;
    private readonly string _email = $"social-{Guid.NewGuid():N}@test.local";
    private bool _infraReady;

    public ExternalSignInEndToEndTests() => _factory = new ProviderFactory(_provider);

    public async Task InitializeAsync()
    {
        try
        {
            await InDatabaseAsync(db => db.Set<User>().IgnoreQueryFilters().AnyAsync(u => u.Email == _email));
            _infraReady = true;
        }
        catch
        {
            _infraReady = false; // Postgres/Redis unavailable — tests will no-op.
        }
    }

    public async Task DisposeAsync()
    {
        if (_infraReady)
        {
            await InDatabaseAsync(async db =>
            {
                var ids = await db.Set<User>().IgnoreQueryFilters().Where(u => u.Email == _email).Select(u => u.Id).ToListAsync();
                await db.Set<OutboxMessage>().Where(x => x.UserId != null && ids.Contains(x.UserId.Value)).ExecuteDeleteAsync();
                await db.Set<UserSession>().IgnoreQueryFilters().Where(x => x.UserId != null && ids.Contains(x.UserId.Value)).ExecuteDeleteAsync();
                await db.Set<UserTwoFactorAuthType>().IgnoreQueryFilters().Where(x => ids.Contains(x.UserId)).ExecuteDeleteAsync();
                await db.Set<UserPersonalInfo>().IgnoreQueryFilters().Where(x => ids.Contains(x.UserId)).ExecuteDeleteAsync();
                return await db.Set<User>().IgnoreQueryFilters().Where(u => ids.Contains(u.Id)).ExecuteDeleteAsync();
            });
        }
        await _factory.DisposeAsync();
    }

    [Theory]
    [InlineData("google")]
    [InlineData("facebook")]
    [InlineData("apple")]
    public async Task A_first_sign_in_creates_an_account_and_the_next_one_uses_it(string provider)
    {
        if (!_infraReady) return;
        _provider.SignsIn(provider, _email, firstName: "Nino", lastName: "Beridze");

        var tokens = await SignInAsync(provider);
        Assert.False(string.IsNullOrEmpty(tokens.AccessToken));
        Assert.False(string.IsNullOrEmpty(tokens.RefreshToken));
        Assert.Equal(CallbackUrl, _provider.LastTokenRequest["redirect_uri"]); // what the provider knows, not the app's address

        await SignInAsync(provider);

        var user = await InDatabaseAsync(db => db.Set<User>().IgnoreQueryFilters().Include(u => u.PersonalInfo).SingleAsync(u => u.Email == _email));
        Assert.True(user.EmailConfirmed);
        Assert.False(user.HasPassword);
        Assert.Equal("Nino", user.PersonalInfo!.FirstName);
        var events = await InDatabaseAsync(db => db.Set<OutboxMessage>()
            .CountAsync(x => x.UserId == user.Id && x.EventType.Contains(nameof(UserRegisteredIntegrationEvent))));
        Assert.Equal(1, events);
    }

    [Fact]
    public async Task A_sign_in_only_app_takes_people_with_an_account_and_makes_no_new_ones()
    {
        if (!_infraReady) return;
        _provider.SignsIn("google", _email);

        Assert.Equal(HttpStatusCode.BadRequest, (await CompleteAsync("google", SignInOnlyAppUri)).StatusCode);
        Assert.False(await InDatabaseAsync(db => db.Set<User>().IgnoreQueryFilters().AnyAsync(u => u.Email == _email)));

        // Nor by finishing it as the other app's sign-in.
        var (state, verifier) = await StartAsync("google", SignInOnlyAppUri);
        Assert.False((await ExchangeAsync("google", state, verifier)).IsSuccessStatusCode);

        await AddUserAsync(isEmailConfirmed: true);
        Assert.True((await CompleteAsync("google", SignInOnlyAppUri)).IsSuccessStatusCode);
    }

    [Fact]
    public async Task An_account_made_by_a_provider_cannot_be_opened_with_a_password()
    {
        if (!_infraReady) return;
        _provider.SignsIn("google", _email);
        await SignInAsync("google");

        var response = await PostFormAsync("/connect/token", new()
        {
            ["grant_type"] = "password", ["username"] = _email, ["password"] = Password,
        });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task An_email_the_provider_has_not_verified_is_refused()
    {
        if (!_infraReady) return;
        await AddUserAsync(isEmailConfirmed: true);
        _provider.SignsIn("google", _email, isEmailVerified: false);

        Assert.False((await CompleteAsync("google")).IsSuccessStatusCode);
    }

    [Fact]
    public async Task An_account_that_never_confirmed_the_email_is_not_taken_over()
    {
        if (!_infraReady) return;
        await AddUserAsync(isEmailConfirmed: false);
        _provider.SignsIn("google", _email);

        Assert.Equal(HttpStatusCode.BadRequest, (await CompleteAsync("google")).StatusCode);
    }

    [Fact]
    public async Task Someone_using_the_email_as_a_user_name_does_not_block_its_owner()
    {
        if (!_infraReady) return;
        var squatter = User.Create(_email, $"other-{_email}", null);
        squatter.UpdatePassword("hash", "salt");
        await InDatabaseAsync(db => { db.Add(squatter); return db.SaveChangesAsync(); });
        try
        {
            await AddUserAsync(isEmailConfirmed: true, userName: $"owner-{_email}");
            _provider.SignsIn("google", _email);
            Assert.False(string.IsNullOrEmpty((await SignInAsync("google")).AccessToken));
        }
        finally
        {
            await InDatabaseAsync(db => db.Set<User>().IgnoreQueryFilters().Where(u => u.Id == squatter.Id).ExecuteDeleteAsync());
        }
    }

    [Fact]
    public async Task A_token_issued_to_another_application_is_refused()
    {
        if (!_infraReady) return;
        _provider.SignsIn("google", _email, audience: "someone-else");

        Assert.False((await CompleteAsync("google")).IsSuccessStatusCode);
    }

    [Fact]
    public async Task Only_the_app_that_started_can_finish_and_only_once()
    {
        if (!_infraReady) return;
        _provider.SignsIn("google", _email);

        var (state, _) = await StartAsync("google");
        Assert.False((await ExchangeAsync("google", state, verifier: PkceHelper.GenerateCodeVerifier())).IsSuccessStatusCode);

        var (other, verifier) = await StartAsync("google");
        Assert.False((await ExchangeAsync("facebook", other, verifier)).IsSuccessStatusCode); // started with Google

        var (fresh, freshVerifier) = await StartAsync("google");
        Assert.True((await ExchangeAsync("google", fresh, freshVerifier)).IsSuccessStatusCode);
        Assert.False((await ExchangeAsync("google", fresh, freshVerifier)).IsSuccessStatusCode);
    }

    [Fact]
    public async Task An_app_has_to_give_a_code_challenge()
    {
        if (!_infraReady) return;

        var response = await _factory.CreateClient().GetAsync(
            $"/connect/external/google?RedirectUri={Uri.EscapeDataString(AppUri)}");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task The_callback_returns_a_form_post_or_a_cancellation_to_the_app()
    {
        if (!_infraReady) return;
        var client = _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

        var (state, _) = await StartAsync("apple");
        var posted = await client.PostAsync("/connect/external/callback",
            new FormUrlEncodedContent(new Dictionary<string, string> { ["state"] = state, ["code"] = "a+b/c" }));
        Assert.Equal(HttpStatusCode.Redirect, posted.StatusCode);
        Assert.StartsWith(AppUri, posted.Headers.Location!.OriginalString);
        Assert.Equal("a+b/c", QueryOf(posted.Headers.Location!.OriginalString)["code"]);

        var cancelled = await client.GetAsync($"/connect/external/callback?state={state}&error=access_denied");
        Assert.Equal("access_denied", QueryOf(cancelled.Headers.Location!.OriginalString)["error"]);

        var unknown = await client.GetAsync("/connect/external/callback?state=made-up&code=x");
        Assert.Equal(HttpStatusCode.BadRequest, unknown.StatusCode);
    }

    [Fact]
    public async Task With_a_second_factor_the_ticket_replaces_the_password()
    {
        if (!_infraReady) return;
        await AddUserAsync(isEmailConfirmed: true, TwoFactorMethod.Email, TwoFactorMethod.Sms);
        _provider.SignsIn("google", _email);

        var challenge = await SignInAsync("google");
        Assert.Null(challenge.AccessToken);
        Assert.True(challenge.TwoFactorRequired);
        Assert.False(string.IsNullOrEmpty(challenge.SignInTicket));

        var sent = await PostFormAsync("/connect/two-factor/send", new()
        {
            ["sign_in_ticket"] = challenge.SignInTicket!, ["two_factor_auth_type_id"] = "1",
        });
        await sent.ShouldBeOkAsync();

        var madeUp = await PostFormAsync("/connect/two-factor/send", new()
        {
            ["sign_in_ticket"] = "made-up", ["two_factor_auth_type_id"] = "1",
        });
        Assert.Equal(HttpStatusCode.BadRequest, madeUp.StatusCode);
    }

    [Fact]
    public async Task A_ticket_dies_after_too_many_wrong_codes()
    {
        if (!_infraReady) return;
        using var scope = _factory.Services.CreateScope();
        var tickets = scope.ServiceProvider.GetRequiredService<Application.Infrastructure.Services.OAuth.ISignInTicketStore>();
        var issued = new Application.Infrastructure.Services.OAuth.SignInTicket(Guid.NewGuid(), Guid.Parse(ClientId), "Google");
        var ticket = await tickets.CreateAsync(issued);

        for (var i = 0; i < 4; i++) await tickets.CountWrongCodeAsync(ticket);
        Assert.Equal(issued, await tickets.FindAsync(ticket));

        await tickets.CountWrongCodeAsync(ticket);
        Assert.Null(await tickets.FindAsync(ticket));
        Assert.False(await tickets.RemoveAsync(ticket));
    }

    private async Task<(string State, string Verifier)> StartAsync(string provider, string appUri = AppUri)
    {
        var verifier = PkceHelper.GenerateCodeVerifier();
        var response = await _factory.CreateClient().GetAsync(QueryHelpers.AddQueryString($"/connect/external/{provider}",
            new Dictionary<string, string?>
            {
                ["RedirectUri"] = appUri, ["CodeChallenge"] = PkceHelper.GenerateCodeChallenge(verifier),
            }));
        await response.ShouldBeOkAsync();
        var url = await response.Content.ReadAsStringAsync();
        var query = QueryOf(url.StartsWith('"') ? JsonSerializer.Deserialize<string>(url)! : url);
        Assert.Equal(CallbackUrl, query["redirect_uri"]);
        return (query["state"], verifier);
    }

    private Task<HttpResponseMessage> ExchangeAsync(string provider, string state, string verifier, string appUri = AppUri) =>
        _factory.CreateClient().PostAsJsonAsync($"/connect/external/{provider}/token", new
        {
            code = "provider-code", state, redirectUri = appUri, codeVerifier = verifier, clientId = ClientId, clientSecret = ClientSecret,
        });

    private async Task<HttpResponseMessage> CompleteAsync(string provider, string appUri = AppUri)
    {
        var (state, verifier) = await StartAsync(provider, appUri);
        return await ExchangeAsync(provider, state, verifier, appUri);
    }

    private async Task<TokenResponse> SignInAsync(string provider)
    {
        var response = await CompleteAsync(provider);
        await response.ShouldBeOkAsync();
        return JsonSerializer.Deserialize<TokenResponse>(await response.Content.ReadAsStringAsync(), JsonOptions)!;
    }

    private Task<HttpResponseMessage> PostFormAsync(string path, Dictionary<string, string> form) =>
        _factory.CreateClient().PostAsync(path, new FormUrlEncodedContent(
            new Dictionary<string, string>(form) { ["client_id"] = ClientId, ["client_secret"] = ClientSecret }));

    private Task<int> AddUserAsync(bool isEmailConfirmed, params TwoFactorMethod[] methods) =>
        AddUserAsync(isEmailConfirmed, _email, methods);

    private Task<int> AddUserAsync(bool isEmailConfirmed, string userName, params TwoFactorMethod[] methods) => InDatabaseAsync(db =>
    {
        var user = User.Create(userName, _email, "+995555000222");
        var (hash, salt) = PasswordHasher.Hash(Password);
        user.UpdatePassword(hash, salt);
        if (isEmailConfirmed) user.ConfirmEmail();
        db.Add(user);
        db.AddRange(methods.Select(m => UserTwoFactorAuthType.Create(user.Id, (int)m)));
        return db.SaveChangesAsync();
    });

    private async Task<TResult> InDatabaseAsync<TResult>(Func<ApplicationDbContext, Task<TResult>> query)
    {
        using var scope = _factory.Services.CreateScope();
        return await query(scope.ServiceProvider.GetRequiredService<ApplicationDbContext>());
    }

    private static Dictionary<string, string> QueryOf(string url) =>
        QueryHelpers.ParseQuery(url[url.IndexOf('?')..]).ToDictionary(p => p.Key, p => p.Value.ToString());

    private sealed record TokenResponse(string? AccessToken, string? RefreshToken, bool TwoFactorRequired, string? SignInTicket);

    private sealed class ProviderFactory : GmWebApplicationFactory<Program>
    {
        public ProviderFactory(FakeProvider provider)
        {
            using var key = System.Security.Cryptography.ECDsa.Create(System.Security.Cryptography.ECCurve.NamedCurves.nistP256);
            // Set here, or a developer's own appsecrets.json would decide them.
            WithConfig("ExternalLogin:SignInOnlyReturnUris:0", SignInOnlyAppUri);
            WithConfig("OAuth:Google:ClientId", GoogleClientId);
            WithConfig("OAuth:Apple:ClientId", AppleClientId);
            WithConfig("OAuth:Apple:PrivateKey", key.ExportPkcs8PrivateKeyPem());
            WithServices(services => services.AddHttpClient(string.Empty).ConfigurePrimaryHttpMessageHandler(() => provider));
        }
    }

    /// <summary>Answers the token and user-info calls of all three providers for one signed-in person.</summary>
    private sealed class FakeProvider : HttpMessageHandler
    {
        private string _tokenResponse = "{}";
        private string _userInfo = "{}";

        public Dictionary<string, string> LastTokenRequest { get; private set; } = [];

        public void SignsIn(string provider, string email, bool isEmailVerified = true, string? firstName = null, string? lastName = null, string? audience = null)
        {
            if (provider == "facebook")
            {
                _tokenResponse = """{"access_token":"fb-token"}""";
                _userInfo = JsonSerializer.Serialize(new { id = "1", email, first_name = firstName, last_name = lastName });
                return;
            }

            var claims = new List<Claim>
            {
                new("email", email),
                new("email_verified", isEmailVerified ? "true" : "false", provider == "apple" ? ClaimValueTypes.String : ClaimValueTypes.Boolean),
            };
            if (firstName is not null) claims.Add(new Claim("given_name", firstName));
            if (lastName is not null) claims.Add(new Claim("family_name", lastName));
            audience ??= provider == "apple" ? AppleClientId : GoogleClientId;
            var idToken = new JwtSecurityTokenHandler().WriteToken(new JwtSecurityToken("https://provider.test", audience, claims));
            _tokenResponse = JsonSerializer.Serialize(new { id_token = idToken });
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Method == HttpMethod.Get)
                return Json(_userInfo);
            LastTokenRequest = QueryOf("?" + await request.Content!.ReadAsStringAsync(cancellationToken));
            return Json(_tokenResponse);
        }

        private static HttpResponseMessage Json(string body) =>
            new(HttpStatusCode.OK) { Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json") };
    }
}
