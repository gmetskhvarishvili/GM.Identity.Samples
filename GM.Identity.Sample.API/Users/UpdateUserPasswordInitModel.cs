using FluentValidation;
using GM.Identity.Sample.Domain.Enums;
using System.ComponentModel.DataAnnotations;
using GM.Identity.Sample.Common.Resources;

namespace GM.Identity.Sample.API.Users;

/// <summary>Update user password init model: starts a password change and sends a code to approve it.</summary>
public class UpdateUserPasswordInitModel
{
    /// <summary>
    /// The user's current password, when users change their own. Leave it out when they have never chosen one
    /// (hasPassword is false), or when an admin changes somebody else's.
    /// </summary>
    [Display(ResourceType = typeof(StringResource), Name = "Password")]
    public string? CurrentPassword { get; set; }

    /// <summary>The new password, checked against the password rules.</summary>
    [Display(ResourceType = typeof(StringResource), Name = "Password")]
    public string Password { get; set; } = null!;

    /// <summary>Where the code goes: Email (0), SMS (1) or WhatsApp (2). The contact must be confirmed.</summary>
    [Display(ResourceType = typeof(StringResource), Name = "ConfirmationType")]
    public ConfirmationType ConfirmationType { get; set; }
}

public class UpdateUserPasswordInitModelValidator : AbstractValidator<UpdateUserPasswordInitModel>
{
    public UpdateUserPasswordInitModelValidator()
    {
        RuleFor(x => x.Password).NotNull().NotEmpty();
        RuleFor(x => x.ConfirmationType).IsInEnum();
    }
}
