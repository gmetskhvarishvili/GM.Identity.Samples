using FluentValidation;
using GM.EntityFramework.Domain.Common;
using GM.Exceptions;
using GM.Identity.Authorization;
using GM.Identity.Sample.Application.Common;
using GM.Identity;
using GM.Identity.Sample.Application.Infrastructure.Services.OTP;
using GM.Identity.Sample.Application.Users.Commands.UpdateUserPasswordInit;
using GM.Identity.Sample.Common.Resources;
using GM.Identity.Sample.Application.Events.Users;
using GM.Identity.Sample.Domain.SeedWork;
using GM.Mediator.Contracts;
using System;
using System.Threading;
using System.Threading.Tasks;

namespace GM.Identity.Sample.Application.Users.Commands.UpdateUserPassword;

/// <summary>
/// Second step of a password change: applies the new password once the code UpdateUserPasswordInit sent checks
/// out. The new password comes again with the code (it is never stored between the steps) and is re-validated.
/// </summary>
public class UpdateUserPasswordCommand : IRequest
{
    public Guid Id { get; set; }
    public string Password { get; set; } = null!;

    /// <summary>The one-time code UpdateUserPasswordInit sent to the user's chosen contact.</summary>
    public string Code { get; set; } = null!;

    /// <summary>Whether to end the user's sessions, except the one the change is made from.</summary>
    public bool SignOutOtherDevices { get; set; } = true;
}

public class UpdateUserPasswordCommandValidator : AbstractValidator<UpdateUserPasswordCommand>
{
    public UpdateUserPasswordCommandValidator(
        IPasswordPolicyOptions passwordPolicy, IBreachedPasswordChecker breachedPasswordChecker)
    {
        RuleFor(x => x.Id).NotNull().NotEmpty();
        RuleFor(x => x.Code).NotNull().NotEmpty();
        RuleFor(x => x.Password).StrongPassword(passwordPolicy);
        RuleFor(x => x.Password).NotBreached(breachedPasswordChecker);
    }
}

public class UpdateUserPasswordCommandHandler(
    IUnitOfWork unitOfWork, IOTPService otpService, ICurrentActor currentActor)
    : IRequestHandler<UpdateUserPasswordCommand>
{
    public async Task Handle(UpdateUserPasswordCommand request, CancellationToken cancellationToken)
    {
        // the root aggregate
        var entity = await unitOfWork.UserRepository
            .FirstOrDefaultAsync(x => x.Id == request.Id
                                      && x.IsActive
                                      && !x.IsDeleted
                                      && !x.IsHidden,
                true,
                null,
                cancellationToken);

        if (entity == null)
        {
            throw new NotFoundException(
                StringResource.User,
                StringResource.Id,
                request.Id);
        }

        // Throws when the code is wrong, expired or already used.
        await otpService.VerifyOTP(new VerifyOTPDto
        {
            Subject = PasswordUpdateCode.Subject(entity.Id),
            Purpose = OtpPurpose.UpdatePassword,
            Code = request.Code,
        }, cancellationToken);

        var (hash, salt) = PasswordHasher
            .Hash(request.Password);

        entity.UpdatePassword(hash, salt);

        // Unless the caller chose otherwise, a password change ends the user's sessions, except the one it is made from: that one has just proven
        // itself with the code. An admin's own session is not among them, so then all of them end. Stage the update, the alert and the session
        // revocations (each raises a domain event that drives cache eviction after commit), then commit in one save.
        unitOfWork.UserRepository.Update(entity);
        await unitOfWork.QueueSecurityAlertAsync(
            entity.Id, entity.Email, entity.PhoneNumber, SecurityAlertTypes.PasswordChanged, cancellationToken);
        if (request.SignOutOtherDevices)
            await unitOfWork.UserSessionRepository.RevokeOthersForUserAsync(entity.Id, currentActor.SessionId, cancellationToken);
        await unitOfWork.SaveChangesAsync(cancellationToken);
    }
}
