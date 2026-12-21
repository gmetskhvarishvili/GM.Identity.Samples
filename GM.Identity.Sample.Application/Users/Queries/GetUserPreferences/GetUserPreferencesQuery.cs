using FluentValidation;
using GM.Exceptions;
using GM.Identity.Domain.Identity.UserPreferencesAggregate;
using GM.Identity.Sample.Application.Common;
using GM.Identity.Sample.Common.Resources;
using GM.Identity.Sample.Domain.SeedWork;
using GM.Mediator.Contracts;
using Microsoft.EntityFrameworkCore;
using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace GM.Identity.Sample.Application.Users.Queries.GetUserPreferences;

/// <summary>A user's language and theme; the defaults for anything they never set (no row until the first change).</summary>
public class GetUserPreferencesQuery : IRequest<UserPreferencesDto>
{
    public Guid Id { get; set; }
}

public class GetUserPreferencesQueryValidator : AbstractValidator<GetUserPreferencesQuery>
{
    public GetUserPreferencesQueryValidator()
    {
        RuleFor(x => x.Id).NotNull().NotEmpty();
    }
}

public class GetUserPreferencesQueryHandler(IUnitOfWork unitOfWork, ISupportedLanguagesProvider languages)
    : IRequestHandler<GetUserPreferencesQuery, UserPreferencesDto>
{
    public async Task<UserPreferencesDto> Handle(GetUserPreferencesQuery request, CancellationToken cancellationToken)
    {
        var user = await unitOfWork.UserRepository
            .Query(true, null)
            .Where(x => x.Id == request.Id && x.IsActive && !x.IsDeleted && !x.IsHidden)
            .Select(x => new { Preferences = x.Preferences == null ? null : new { x.Preferences.Language, x.Preferences.Theme } })
            .FirstOrDefaultAsync(cancellationToken);

        if (user == null)
        {
            throw new NotFoundException(
                StringResource.User,
                StringResource.Id,
                request.Id);
        }

        return new UserPreferencesDto
        {
            Language = user.Preferences?.Language ?? languages.DefaultLanguage,
            Theme = user.Preferences?.Theme ?? GMUserThemes.System,
        };
    }
}
