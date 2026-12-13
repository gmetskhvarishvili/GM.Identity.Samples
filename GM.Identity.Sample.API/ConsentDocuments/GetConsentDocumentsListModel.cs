using FluentValidation;
using GM.API.Models;
using System;
using System.ComponentModel.DataAnnotations;
using GM.Identity.Sample.Common.Resources;

namespace GM.Identity.Sample.API.ConsentDocuments;

/// <summary>Get consent documents list model.</summary>
public class GetConsentDocumentsListModel : GetBaseListModel
{
    /// <summary>The id of the consent document.</summary>
    [Display(ResourceType = typeof(StringResource), Name = "Id")]
    public Guid? Id { get; set; }

    /// <summary>The consent type filter.</summary>
    [Display(ResourceType = typeof(StringResource), Name = "ConsentType")]
    public string? ConsentType { get; set; }

    /// <summary>Text the title contains (case-insensitive).</summary>
    [Display(ResourceType = typeof(StringResource), Name = "Title")]
    public string? Title { get; set; }

    /// <summary>The exact version (case-insensitive), e.g. 1.0.</summary>
    [Display(ResourceType = typeof(StringResource), Name = "Version")]
    public string? Version { get; set; }

    /// <summary>Text the content contains (case-insensitive).</summary>
    [Display(ResourceType = typeof(StringResource), Name = "Content")]
    public string? Content { get; set; }

    /// <summary>Filter to mandatory (or non-mandatory) documents.</summary>
    [Display(ResourceType = typeof(StringResource), Name = "IsMandatory")]
    public bool? IsMandatory { get; set; }

    /// <summary>Filter to current versions only (true) or superseded ones (false); omit for all.</summary>
    [Display(ResourceType = typeof(StringResource), Name = "IsCurrent")]
    public bool? IsCurrent { get; set; }
}

/// <inheritdoc />
public class GetConsentDocumentsListModelValidator : AbstractValidator<GetConsentDocumentsListModel>
{
    /// <inheritdoc />
    public GetConsentDocumentsListModelValidator()
    {
    }
}
