namespace GM.Identity.Sample.Application.Infrastructure.Services.OAuth;

/// <summary>What the provider sent back, plus the caller's proof that it started this sign-in.</summary>
public class CompleteExternalLoginDto
{
    public string Provider { get; set; } = null!;
    public string Code { get; set; } = null!;
    public string State { get; set; } = null!;
    public string RedirectUri { get; set; } = null!;

    /// <summary>The verifier behind the code challenge given at the start; required when there was one.</summary>
    public string? CodeVerifier { get; set; }
}

/// <summary>The person the provider signed in. The email is one the provider has verified.</summary>
/// <param name="Provider">The provider's configuration key, e.g. <c>Google</c>.</param>
/// <param name="CanRegister">False when the sign-in came from an app that takes existing accounts only.</param>
public record ExternalIdentity(string Provider, string Email, string? FirstName, string? LastName, bool CanRegister);
