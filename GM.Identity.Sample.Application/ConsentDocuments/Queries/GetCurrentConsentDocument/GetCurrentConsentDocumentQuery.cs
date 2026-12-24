using FluentValidation;
using GM.Exceptions;
using GM.Identity.Sample.Common.Resources;
using GM.Identity.Sample.Domain.SeedWork;
using GM.Mediator.Contracts;
using System;
using System.Threading;
using System.Threading.Tasks;

namespace GM.Identity.Sample.Application.ConsentDocuments.Queries.GetCurrentConsentDocument;

/// <summary>The published version of a document, for anyone to read. Nothing about superseded or hidden ones.</summary>
public class GetCurrentConsentDocumentQuery : IRequest<CurrentConsentDocumentDto>
{
    public string ConsentType { get; set; } = null!;
}

public class GetCurrentConsentDocumentQueryValidator : AbstractValidator<GetCurrentConsentDocumentQuery>
{
    public GetCurrentConsentDocumentQueryValidator()
    {
        RuleFor(x => x.ConsentType).NotEmpty();
    }
}

public class GetCurrentConsentDocumentQueryHandler(IUnitOfWork unitOfWork)
    : IRequestHandler<GetCurrentConsentDocumentQuery, CurrentConsentDocumentDto>
{
    public async Task<CurrentConsentDocumentDto> Handle(
        GetCurrentConsentDocumentQuery request, CancellationToken cancellationToken)
    {
        var document = await unitOfWork.ConsentDocumentRepository.FirstOrDefaultAsync(
            x => x.ConsentType == request.ConsentType && x.IsCurrent && x.IsActive && !x.IsDeleted && !x.IsHidden,
            true,
            null,
            cancellationToken)
            ?? throw new NotFoundException(
                StringResource.ConsentDocument,
                StringResource.ConsentType,
                request.ConsentType);

        return new CurrentConsentDocumentDto
        {
            ConsentType = document.ConsentType,
            Title = document.Title,
            Content = document.Content,
            Version = document.Version,
            PublishedAt = document.CreatedAt,
        };
    }
}

public class CurrentConsentDocumentDto
{
    public string? ConsentType { get; set; }
    public string? Title { get; set; }
    public string? Content { get; set; }
    public string? Version { get; set; }

    /// <summary>When this version was published (UTC).</summary>
    public DateTime PublishedAt { get; set; }
}
