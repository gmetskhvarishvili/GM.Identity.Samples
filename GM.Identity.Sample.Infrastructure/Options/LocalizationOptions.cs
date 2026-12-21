using System.Collections.Generic;

namespace GM.Identity.Sample.Infrastructure.Options;

/// <summary>
/// The supported languages, bound from the <c>Localization</c> configuration section. Left empty here on purpose:
/// the configuration binder appends to a pre-filled list, so the built-in defaults live in
/// <see cref="Services.Localization.ConfigurationSupportedLanguagesProvider"/> and apply only when nothing is configured.
/// </summary>
public sealed class LocalizationOptions
{
    public const string SectionName = "Localization";

    public string? DefaultLanguage { get; set; }
    public List<string> SupportedLanguages { get; set; } = [];
}
