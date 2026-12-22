using FluentValidation;
using GM.Identity.Sample.Domain.SeedWork;
using GM.Mediator.Contracts;
using Microsoft.EntityFrameworkCore;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace GM.Identity.Sample.Application.Users.Queries.GetUserConsents;

/// <summary>
/// Returns a user's recorded consent acceptances, newest first, each with the document as it was accepted (also when a
/// newer version has replaced it or it was deleted since).
/// </summary>
public class GetUserConsentsQuery : IRequest<IReadOnlyList<UserConsentDto>>
{
    public Guid UserId { get; set; }
}

public class GetUserConsentsQueryValidator : AbstractValidator<GetUserConsentsQuery>
{
    public GetUserConsentsQueryValidator() => RuleFor(x => x.UserId).NotNull().NotEmpty();
}

public class GetUserConsentsQueryHandler(IUnitOfWork unitOfWork)
    : IRequestHandler<GetUserConsentsQuery, IReadOnlyList<UserConsentDto>>
{
    public async Task<IReadOnlyList<UserConsentDto>> Handle(GetUserConsentsQuery request, CancellationToken cancellationToken)
    {
        var consents = await unitOfWork.UserConsentRepository
            .Query(false, null)
            .IgnoreQueryFilters()
            .Where(x => x.UserId == request.UserId && x.IsActive && !x.IsDeleted && !x.IsHidden)
            .OrderByDescending(x => x.AcceptedAt)
            .Select(x => new UserConsentDto
            {
                ConsentType = x.ConsentType,
                DocumentVersion = x.DocumentVersion,
                AcceptedAt = x.AcceptedAt,
            })
            .ToListAsync(cancellationToken);

        var types = consents.Select(x => x.ConsentType).Distinct().ToList();
        var documents = await unitOfWork.ConsentDocumentRepository
            .Query(false, null)
            .IgnoreQueryFilters()
            .Where(x => types.Contains(x.ConsentType))
            .Select(x => new { x.ConsentType, x.Version, x.Title, x.Content, x.CreatedAt })
            .ToListAsync(cancellationToken);

        foreach (var consent in consents)
        {
            // A deleted version can be published again with another text: the one accepted is the last from before.
            var document = documents
                .Where(x => x.ConsentType == consent.ConsentType && x.Version == consent.DocumentVersion
                            && x.CreatedAt <= consent.AcceptedAt)
                .MaxBy(x => x.CreatedAt);
            consent.Title = document?.Title;
            consent.Content = document?.Content;
        }

        return consents;
    }
}

public class UserConsentDto
{
    public string ConsentType { get; set; } = null!;
    public string DocumentVersion { get; set; } = null!;
    public DateTime AcceptedAt { get; set; }

    /// <summary>The accepted document's title; null when the document isn't in the registry.</summary>
    public string? Title { get; set; }

    /// <summary>The accepted document's text (or a URL to it); null when the document isn't in the registry.</summary>
    public string? Content { get; set; }
}
