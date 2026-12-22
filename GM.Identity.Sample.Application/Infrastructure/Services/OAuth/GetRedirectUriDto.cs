namespace GM.Identity.Sample.Application.Infrastructure.Services.OAuth;

public class GetRedirectUriDto
{
    public string Provider { get; set; } = null!;
    public string RedirectUri { get; set; } = null!;

    /// <summary>BASE64URL(SHA256(verifier)) of a secret the caller keeps until it completes the sign-in.</summary>
    public string? CodeChallenge { get; set; }
}