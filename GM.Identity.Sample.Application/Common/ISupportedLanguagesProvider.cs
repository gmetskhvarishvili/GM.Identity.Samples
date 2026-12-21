using System.Collections.Generic;

namespace GM.Identity.Sample.Application.Common;

/// <summary>
/// The languages a user may pick and the one they get until they pick. The list is owned by the platform; this
/// sample reads it from configuration (<c>Localization</c> section), and a deployment can swap the implementation
/// for one backed by a platform API (cached, so the read path never waits on another service).
/// </summary>
public interface ISupportedLanguagesProvider
{
    /// <summary>The language a user has until they choose one.</summary>
    string DefaultLanguage { get; }

    /// <summary>Every language code a user may choose, such as <c>ka</c>, <c>ru</c>, <c>en</c>.</summary>
    IReadOnlyList<string> SupportedLanguages { get; }

    /// <summary>Whether <paramref name="language"/> is one of <see cref="SupportedLanguages"/> (exact match).</summary>
    bool IsSupported(string? language);
}
