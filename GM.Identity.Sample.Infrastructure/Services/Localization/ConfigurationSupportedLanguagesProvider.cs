using GM.Identity.Sample.Application.Common;
using GM.Identity.Sample.Infrastructure.Options;
using Microsoft.Extensions.Options;

using System;
using System.Collections.Generic;
using System.Linq;

namespace GM.Identity.Sample.Infrastructure.Services.Localization;

/// <summary>
/// Supported languages from configuration (<c>Localization:SupportedLanguages</c> and
/// <c>Localization:DefaultLanguage</c>), falling back to ka/ru/en with ka as the default. Replace this registration
/// with a platform-API-backed provider once one exists.
/// </summary>
public sealed class ConfigurationSupportedLanguagesProvider : ISupportedLanguagesProvider
{
    private static readonly string[] BuiltInLanguages = ["ka", "ru", "en"];

    public ConfigurationSupportedLanguagesProvider(IOptions<LocalizationOptions> options)
    {
        var configured = options.Value;
        SupportedLanguages = configured.SupportedLanguages.Count > 0
            ? configured.SupportedLanguages.Distinct(StringComparer.Ordinal).ToArray()
            : BuiltInLanguages;
        DefaultLanguage = string.IsNullOrWhiteSpace(configured.DefaultLanguage)
            ? SupportedLanguages[0]
            : configured.DefaultLanguage;

        if (!IsSupported(DefaultLanguage))
        {
            throw new InvalidOperationException(
                $"Localization:DefaultLanguage '{DefaultLanguage}' is not in Localization:SupportedLanguages.");
        }
    }

    public string DefaultLanguage { get; }

    public IReadOnlyList<string> SupportedLanguages { get; }

    public bool IsSupported(string? language) => language is not null && SupportedLanguages.Contains(language);
}
