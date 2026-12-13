using GM.EntityFramework.Domain.Specifications;
using System;

// Filters run in SQL: EF translates ToLower() to lower(), but not the culture or StringComparison overloads.
#pragma warning disable CA1304, CA1311, CA1862

namespace GM.Identity.Sample.Domain.BoundedContext.ComplianceBoundedContext.ConsentDocumentAggregate.Specifications;

public class ConsentDocumentSpecification : BaseSpecification<ConsentDocument>
{
    public ConsentDocumentSpecification(Guid? id, string? consentType, string? title, string? version, string? content,
        bool? isMandatory, bool? isCurrent,
        AuditDateRange dateRange, PagingOptions paging, OrderingOptions ordering,
        VisibilityScope visibility = VisibilityScope.VisibleOnly)
    {
        AddVisibilityFilter(visibility);

        if (id.HasValue && id.Value != Guid.Empty)
            AddCriteria(d => d.Id == id);

        if (!string.IsNullOrWhiteSpace(consentType))
            AddCriteria(d => d.ConsentType.ToLower().Contains(consentType.ToLower()));

        if (!string.IsNullOrWhiteSpace(title))
            AddCriteria(d => d.Title.ToLower().Contains(title.ToLower()));

        // Exact (case-insensitive): a partial match would make "1.0" also find "11.0" or "1.0.1".
        if (!string.IsNullOrWhiteSpace(version))
            AddCriteria(d => d.Version.ToLower() == version.ToLower());

        if (!string.IsNullOrWhiteSpace(content))
            AddCriteria(d => d.Content.ToLower().Contains(content.ToLower()));

        if (isMandatory.HasValue)
            AddCriteria(d => d.IsMandatory == isMandatory);

        if (isCurrent.HasValue)
            AddCriteria(d => d.IsCurrent == isCurrent);

        ApplyListQuery(dateRange, paging, ordering);
    }
}
