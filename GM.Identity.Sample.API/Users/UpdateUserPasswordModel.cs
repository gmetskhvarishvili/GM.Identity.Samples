using FluentValidation;
using System.ComponentModel.DataAnnotations;
using GM.Identity.Sample.Common.Resources;

namespace GM.Identity.Sample.API.Users;

/// <summary>Update user password model: the new password and the code Update User Password Init sent.</summary>
public class UpdateUserPasswordModel
{
    /// <summary>The new password (the same one sent to Update User Password Init).</summary>
    [Display(ResourceType = typeof(StringResource), Name = "Password")]
    public string Password { get; set; } = null!;

    /// <summary>The one-time code sent to the contact chosen in Update User Password Init.</summary>
    public string Code { get; set; } = null!;

    /// <summary>Whether to end the user's sessions, except the one the change is made from. True when left out.</summary>
    public bool SignOutOtherDevices { get; set; } = true;
}

public class UpdateUserPasswordModelValidator : AbstractValidator<UpdateUserPasswordModel>
{
    public UpdateUserPasswordModelValidator()
    {
        RuleFor(x => x.Password).NotNull().NotEmpty();
        RuleFor(x => x.Code).NotNull().NotEmpty();
    }
}
