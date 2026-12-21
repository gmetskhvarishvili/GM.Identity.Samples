using FluentValidation;
using GM.Exceptions;
using GM.Identity.Domain.Identity.UserPreferencesAggregate;
using GM.Identity.Sample.Application.Common;
using GM.Identity.Sample.Application.Events.Users;
using GM.Identity.Sample.Common.Resources;
using GM.Identity.Sample.Domain.BoundedContext.MessagingBoundedContext.OutboxMessageAggregate;
using GM.Identity.Sample.Domain.SeedWork;
using GM.Mediator.Contracts;
using Microsoft.EntityFrameworkCore;
using System;
using System.Threading;
using System.Threading.Tasks;

namespace GM.Identity.Sample.Application.Users.Commands.UpdateUserPreferences;

/// <summary>
/// Partial update of a user's preferences: a null field is left as it is. Creates the row on the first change.
/// A real language change queues UserLanguageChanged in the same save; a theme change raises nothing.
/// </summary>
public class UpdateUserPreferencesCommand : IRequest<UserPreferencesDto>
{
    public Guid Id { get; set; }

    /// <summary>A supported language code (see <see cref="ISupportedLanguagesProvider"/>), or null to keep the current one.</summary>
    public string? Language { get; set; }

    /// <summary>One of <see cref="GMUserThemes"/>, or null to keep the current one.</summary>
    public string? Theme { get; set; }
}

public class UpdateUserPreferencesCommandValidator : AbstractValidator<UpdateUserPreferencesCommand>
{
    public UpdateUserPreferencesCommandValidator(ISupportedLanguagesProvider languages)
    {
        RuleFor(x => x.Id).NotNull().NotEmpty();
        RuleFor(x => x.Language)
            .Must(languages.IsSupported)
            .When(x => x.Language is not null)
            .WithMessage(_ => $"Language must be one of: {string.Join(", ", languages.SupportedLanguages)}.");
        RuleFor(x => x.Theme)
            .Must(GMUserThemes.IsValid)
            .When(x => x.Theme is not null)
            .WithMessage($"Theme must be one of: {string.Join(", ", GMUserThemes.All)}.");
    }
}

public class UpdateUserPreferencesCommandHandler(IUnitOfWork unitOfWork, ISupportedLanguagesProvider languages)
    : IRequestHandler<UpdateUserPreferencesCommand, UserPreferencesDto>
{
    public async Task<UserPreferencesDto> Handle(UpdateUserPreferencesCommand request, CancellationToken cancellationToken)
    {
        var entity = await unitOfWork.UserRepository
            .Query(false, null)
            .Include(x => x.Preferences)
            .FirstOrDefaultAsync(x => x.Id == request.Id
                                      && x.IsActive
                                      && !x.IsDeleted
                                      && !x.IsHidden,
                cancellationToken);

        if (entity == null)
        {
            throw new NotFoundException(
                StringResource.User,
                StringResource.Id,
                request.Id);
        }

        var languageChanged = entity.UpdatePreferences(
            request.Language, request.Theme, languages.DefaultLanguage, GMUserThemes.System);

        if (languageChanged)
        {
            var evt = new UserLanguageChangedIntegrationEvent(entity.Preferences!.Language) { UserId = entity.Id };
            await unitOfWork.OutboxMessageRepository.AddAsync(OutboxMessage.Create(evt), cancellationToken);
        }

        await unitOfWork.SaveChangesAsync(cancellationToken);

        return new UserPreferencesDto
        {
            Language = entity.Preferences!.Language,
            Theme = entity.Preferences.Theme,
        };
    }
}
