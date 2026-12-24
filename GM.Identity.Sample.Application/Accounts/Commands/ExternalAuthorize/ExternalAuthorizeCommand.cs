using FluentValidation;
using GM.Exceptions;
using GM.Identity.Sample.Application.Accounts.Commands.Authorize;
using GM.Identity.Sample.Application.Common;
using GM.Identity.Authorization;
using GM.Identity.Sample.Application.Infrastructure.Services.OAuth;
using GM.Identity.Sample.Application.Events.Users;
using GM.Identity.Sample.Common.Resources;
using GM.Identity.Sample.Domain.BoundedContext.AuthorizationBoundedContext.UserSessionAggregate;
using GM.Identity.Sample.Domain.BoundedContext.IdentityBoundedContext.UserAggregate;
using GM.Identity.Sample.Domain.BoundedContext.MessagingBoundedContext.OutboxMessageAggregate;
using GM.Identity.Sample.Domain.SeedWork;
using GM.Mediator.Contracts;
using Mapster;
using Microsoft.EntityFrameworkCore;
using ValidationException = GM.Exceptions.ValidationException;
using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace GM.Identity.Sample.Application.Accounts.Commands.ExternalAuthorize;

public class ExternalAuthorizeCommand : IRequest<AuthorizeResponseDto>
{
    public string Code { get; set; } = null!;
    public string State { get; set; } = null!;
    public string RedirectUri { get; set; } = null!;
    public string? CodeVerifier { get; set; }
    public string Provider { get; set; } = null!;
    
    public Guid ClientId { get; set; }
    public string ClientSecret { get; set; } = null!;
}

public class ExternalAuthorizeCommandValidator : AbstractValidator<ExternalAuthorizeCommand>
{
    public ExternalAuthorizeCommandValidator()
    {
        RuleFor(x => x.Code).NotNull().NotEmpty();
        RuleFor(x => x.State).NotNull().NotEmpty();
        RuleFor(x => x.RedirectUri).NotNull().NotEmpty();
        RuleFor(x => x.Provider).NotNull().NotEmpty();
    }
}

public class ExternalAuthorizeCommandHandler(
    IOAuthService oAuthService,
    ISignInTicketStore tickets,
    IUnitOfWork unitOfWork,
    ISessionCache sessionCache,
    IAuthOptions options,
    IActorEstablisher actorEstablisher)
    : IRequestHandler<ExternalAuthorizeCommand, AuthorizeResponseDto>
{
    public async Task<AuthorizeResponseDto> Handle(ExternalAuthorizeCommand request, CancellationToken cancellationToken)
    {
        var client = await unitOfWork.AuthenticateClientAsync(request.ClientId, request.ClientSecret, cancellationToken);
        var identity = await oAuthService.CompleteLogin(request.Adapt<CompleteExternalLoginDto>(), cancellationToken);

        var user = await FindUserAsync(identity.Email, cancellationToken)
                   ?? await RegisterAsync(identity, cancellationToken);

        if (user.IsBlocked)
            throw new ValidationException("This account is blocked.");

        // Two-factor step-up, as after a password: name the enrolled methods and issue no session. There is no
        // password to send again with the code, so the challenge carries a ticket for this finished first factor.
        var twoFactorTypeIds = await unitOfWork.GetEnrolledTwoFactorTypeIdsAsync(user.Id, cancellationToken);
        var hasTotp = await unitOfWork.GetConfirmedTotpSecretAsync(user.Id, cancellationToken) != null;
        if (twoFactorTypeIds.Count > 0 || hasTotp)
        {
            var sentVia = await unitOfWork.SendOnlyTwoFactorCodeAsync(user, twoFactorTypeIds, hasTotp, cancellationToken);
            var ticket = await tickets.CreateAsync(new SignInTicket(user.Id, client.Id, identity.Provider));
            return AuthorizeResponseDto.TwoFactorChallenge(twoFactorTypeIds, hasTotp, (int?)sentVia, ticket);
        }

        // Issue a short-lived access token + a rotating refresh token, exactly like the password grant:
        // the session's absolute expiry is the refresh lifetime, while the Redis access entry carries the
        // shorter access TTL. The refresh grant (grant_type=refresh_token) then rotates these too.
        var settings = options;
        var now = DateTime.UtcNow;
        var accessToken = TokenGenerator.Generate();
        var refreshToken = TokenGenerator.Generate();
        var accessExpiry = now.AddMinutes(settings.AccessTokenMinutes);
        var refreshExpiry = now.AddDays(settings.RefreshTokenDays);
        var accessHash = TokenGenerator.Hash(accessToken);

        var session = UserSession.Create(
            user.Id,
            client.Id,
            identity.Provider,
            accessHash,
            refreshExpiry,
            TokenGenerator.Hash(refreshToken));

        actorEstablisher.Establish(user.Id, client.Id, session.Id);
        await unitOfWork.UserSessionRepository.AddAsync(session, cancellationToken);
        await unitOfWork.SaveChangesAsync(cancellationToken);

        // Publish the access session to Redis (keyed by the access token hash) for gateway-side validation.
        await sessionCache.SetAsync(
            accessHash,
            new SessionInfo(user.Id, session.Id, client.Id, accessExpiry, user.TenantId),
            cancellationToken);

        return new AuthorizeResponseDto(accessToken, accessExpiry, "bearer", refreshToken, refreshExpiry);
    }

    // The provider vouches for the address, so an account that has confirmed it is the same person's. One that
    // hasn't may have been made by somebody else, who would keep their password to it: that isn't linked.
    private async Task<User?> FindUserAsync(string email, CancellationToken cancellationToken)
    {
        // Authentication is cross-tenant (see AuthorizeCommand): resolve the user across tenants.
        var user = await unitOfWork.UserRepository
            .Query(true, null)
            .IgnoreQueryFilters()
            .Where(x => (x.Email == email || x.UserName == email) && x.IsActive && !x.IsDeleted && !x.IsHidden)
            .OrderByDescending(x => x.Email == email) // someone else may have taken the address as a user name
            .FirstOrDefaultAsync(cancellationToken);

        if (user is not null && (user.Email != email || !user.EmailConfirmed))
            throw new ValidationException(
                "An account with this email already exists and its email is not confirmed. Sign in with the password and confirm the email first.");
        return user;
    }

    // First sign-in: an account whose password nobody knows. The user can set their own later (UpdateUserPasswordInit).
    private async Task<User> RegisterAsync(ExternalIdentity identity, CancellationToken cancellationToken)
    {
        if (!identity.CanRegister)
            throw new ValidationException("There is no account with this email, and this app doesn't create accounts.");

        var user = User.Create(identity.Email, identity.Email, null);
        var (hash, salt) = PasswordHasher.Hash(TokenGenerator.Generate());
        user.SetUnknownPassword(hash, salt);
        user.ConfirmEmail();
        if (identity.FirstName is not null || identity.LastName is not null)
            user.SetPersonalInfo(identity.FirstName, identity.LastName, null, null);

        await unitOfWork.UserRepository.AddAsync(user, cancellationToken);
        await unitOfWork.OutboxMessageRepository.AddAsync(
            OutboxMessage.Create(new UserRegisteredIntegrationEvent(user.Email, user.UserName, null, [], [], []) { UserId = user.Id }),
            cancellationToken);
        actorEstablisher.Establish(user.Id, null, null);
        await unitOfWork.SaveChangesAsync(cancellationToken);
        return user;
    }
}
