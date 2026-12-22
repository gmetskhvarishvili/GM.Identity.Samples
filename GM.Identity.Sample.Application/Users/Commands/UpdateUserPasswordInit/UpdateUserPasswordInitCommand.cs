using FluentValidation;
using GM.EntityFramework.Domain.Common;
using GM.Exceptions;
using GM.Identity.Authorization;
using GM.Identity.Sample.Application.Common;
using GM.Identity.Sample.Application.Events.Users;
using GM.Identity.Sample.Common.Resources;
using GM.Identity.Sample.Domain.BoundedContext.MessagingBoundedContext.OutboxMessageAggregate;
using GM.Identity.Sample.Domain.Enums;
using GM.Identity.Sample.Domain.SeedWork;
using GM.Mediator.Contracts;
using ValidationException = GM.Exceptions.ValidationException;
using System;
using System.Threading;
using System.Threading.Tasks;

namespace GM.Identity.Sample.Application.Users.Commands.UpdateUserPasswordInit;

/// <summary>
/// First step of a password change: proves the caller knows the current password, checks the new one against the
/// password rules, and queues a one-time code to the contact the user picks. Nothing changes yet; UpdateUserPassword
/// applies the new password once it gets the code. A user who never chose a password (User.HasPassword) sets the
/// first one the same way, with the code alone as proof. So does an admin changing somebody else's: the code goes to
/// that user, who agrees to the change by passing it on.
/// </summary>
public class UpdateUserPasswordInitCommand : IRequest
{
    public Guid Id { get; set; }

    /// <summary>Required when users change their own password, unless they have never chosen one.</summary>
    public string? CurrentPassword { get; set; }
    public string Password { get; set; } = null!;

    /// <summary>Where the code goes: Email to the email address, SMS or WhatsApp to the phone number.</summary>
    public ConfirmationType ConfirmationType { get; set; }
}

public class UpdateUserPasswordInitCommandValidator : AbstractValidator<UpdateUserPasswordInitCommand>
{
    public UpdateUserPasswordInitCommandValidator(
        IPasswordPolicyOptions passwordPolicy, IBreachedPasswordChecker breachedPasswordChecker)
    {
        RuleFor(x => x.Id).NotNull().NotEmpty();
        RuleFor(x => x.Password).StrongPassword(passwordPolicy);
        RuleFor(x => x.Password).NotBreached(breachedPasswordChecker);
        RuleFor(x => x.Password).NotEqual(x => x.CurrentPassword)
            .WithMessage("The new password must differ from the current one.");
        RuleFor(x => x.ConfirmationType).IsInEnum();
    }
}

public class UpdateUserPasswordInitCommandHandler(IUnitOfWork unitOfWork, ICurrentActor currentActor)
    : IRequestHandler<UpdateUserPasswordInitCommand>
{
    public async Task Handle(UpdateUserPasswordInitCommand request, CancellationToken cancellationToken)
    {
        var entity = await unitOfWork.UserRepository
            .FirstOrDefaultAsync(x => x.Id == request.Id
                                      && x.IsActive
                                      && !x.IsDeleted
                                      && !x.IsHidden,
                false,
                null,
                cancellationToken);

        if (entity == null)
        {
            throw new NotFoundException(
                StringResource.User,
                StringResource.Id,
                request.Id);
        }

        // The endpoint lets somebody else through only with the permission. An unknown caller counts as the user.
        var isAdmin = currentActor.UserId is { } actorId && actorId != entity.Id;
        if (!isAdmin && entity.HasPassword
            && (string.IsNullOrEmpty(request.CurrentPassword)
                || !PasswordHasher.Verify(request.CurrentPassword, entity.PasswordHash, entity.PasswordSalt)))
        {
            throw new ValidationException(ExceptionsResource.InvalidCredentials);
        }

        // Only a confirmed contact: a code sent to an address nobody has proven they own approves nothing.
        var usesPhone = request.ConfirmationType.ConfirmsPhoneNumber();
        var destination = usesPhone ? entity.PhoneNumber : entity.Email;
        var confirmed = usesPhone ? entity.PhoneNumberConfirmed : entity.EmailConfirmed;

        if (string.IsNullOrWhiteSpace(destination))
        {
            throw new ValidationException(usesPhone
                ? $"This account has no phone number to send a {request.ConfirmationType} code to."
                : "This account has no email address to send a code to.");
        }

        if (!confirmed)
        {
            throw new ValidationException(usesPhone
                ? "The phone number is not confirmed. Confirm it first, or choose another contact."
                : "The email address is not confirmed. Confirm it first, or choose another contact.");
        }

        var evt = new UserPasswordUpdateInitiatedIntegrationEvent(
            PasswordUpdateCode.Subject(entity.Id),
            destination,
            (int)request.ConfirmationType)
        {
            UserId = entity.Id
        };

        await unitOfWork.OutboxMessageRepository.AddAsync(OutboxMessage.Create(evt), cancellationToken);

        await unitOfWork.SaveChangesAsync(cancellationToken);
    }
}

/// <summary>Where the password-change code is issued and verified.</summary>
public static class PasswordUpdateCode
{
    /// <summary>
    /// The code's subject: the user id, so UpdateUserPassword verifies it without knowing which contact it went to.
    /// </summary>
    public static string Subject(Guid userId) => userId.ToString();
}
