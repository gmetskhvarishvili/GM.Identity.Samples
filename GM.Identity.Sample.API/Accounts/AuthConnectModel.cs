using FluentValidation;
using System.ComponentModel.DataAnnotations;
using GM.Identity.Sample.Common.Resources;

namespace GM.Identity.Sample.API.Accounts;

/// <summary>Auth connect model.</summary>
public class AuthConnectModel
{
    /// <summary>The redirect uri.</summary>
    [Display(ResourceType = typeof(StringResource), Name = "RedirectUri")]
    public string RedirectUri { get; set; } = null!; 

    /// <summary>PKCE challenge, BASE64URL(SHA256(verifier)). Required when the redirect uri is an app address.</summary>
    [Display(ResourceType = typeof(StringResource), Name = "CodeVerifier")]
    public string? CodeChallenge { get; set; }
}

public class AuthConnectModelValidator : AbstractValidator<AuthConnectModel>
{
    public AuthConnectModelValidator()
    {
        RuleFor(x => x.RedirectUri).NotNull().NotEmpty();
    }
}