using GM.Identity.Domain.Identity.UserPreferencesAggregate;
using GM.Identity.Sample.Application.Users.Commands.UpdateUserPreferences;
using GM.Identity.Sample.Domain.BoundedContext.IdentityBoundedContext.UserAggregate;
using GM.Identity.Sample.Infrastructure.Options;
using GM.Identity.Sample.Infrastructure.Services.Localization;
using Microsoft.Extensions.Options;
using Xunit;

using System;

namespace GM.Identity.Sample.Tests;

/// <summary>
/// Preferences without infrastructure: the defaults, the partial-update rules on the user aggregate (and when a
/// language change counts as one), the validator, and the configuration-backed supported-languages list.
/// </summary>
public sealed class UserPreferencesTests
{
    private static readonly ConfigurationSupportedLanguagesProvider Languages =
        new(Options.Create(new LocalizationOptions()));

    [Fact]
    public void A_new_user_has_no_preferences_row()
    {
        Assert.Null(User.Create("prefs", "prefs@test.local", null).Preferences);
    }

    [Fact]
    public void The_first_theme_change_creates_the_row_with_the_default_language_and_is_no_language_change()
    {
        var user = User.Create("prefs", "prefs@test.local", null);

        var languageChanged = user.UpdatePreferences(null, GMUserThemes.Dark, "ka", GMUserThemes.System);

        Assert.False(languageChanged);
        Assert.Equal("ka", user.Preferences!.Language);
        Assert.Equal(GMUserThemes.Dark, user.Preferences.Theme);
        Assert.Equal(user.Id, user.Preferences.UserId);
    }

    [Fact]
    public void Choosing_the_default_language_first_is_no_language_change()
    {
        var user = User.Create("prefs", "prefs@test.local", null);

        Assert.False(user.UpdatePreferences("ka", null, "ka", GMUserThemes.System));
        Assert.Equal(GMUserThemes.System, user.Preferences!.Theme);
    }

    [Fact]
    public void Only_a_different_language_counts_as_a_change()
    {
        var user = User.Create("prefs", "prefs@test.local", null);

        Assert.True(user.UpdatePreferences("ru", null, "ka", GMUserThemes.System));
        Assert.False(user.UpdatePreferences("ru", GMUserThemes.Light, "ka", GMUserThemes.System));
        Assert.True(user.UpdatePreferences("en", null, "ka", GMUserThemes.System));
        Assert.Equal("en", user.Preferences!.Language);
        Assert.Equal(GMUserThemes.Light, user.Preferences.Theme);
    }

    [Fact]
    public void Validator_rejects_an_unknown_theme_and_an_unsupported_language()
    {
        var validator = new UpdateUserPreferencesCommandValidator(Languages);

        var result = validator.Validate(new UpdateUserPreferencesCommand { Id = Guid.NewGuid(), Theme = "blue", Language = "de" });

        Assert.Contains(result.Errors, e => e.PropertyName == nameof(UpdateUserPreferencesCommand.Theme));
        Assert.Contains(result.Errors, e => e.PropertyName == nameof(UpdateUserPreferencesCommand.Language));
    }

    [Theory]
    [InlineData("ka", null)]
    [InlineData(null, "dark")]
    [InlineData(null, null)]
    [InlineData("en", "system")]
    public void Validator_accepts_any_partial_update_of_valid_values(string? language, string? theme)
    {
        var validator = new UpdateUserPreferencesCommandValidator(Languages);

        Assert.True(validator.Validate(new UpdateUserPreferencesCommand { Id = Guid.NewGuid(), Language = language, Theme = theme }).IsValid);
    }

    [Fact]
    public void Without_configuration_the_languages_are_ka_ru_en_with_ka_as_default()
    {
        Assert.Equal("ka", Languages.DefaultLanguage);
        Assert.Equal(["ka", "ru", "en"], Languages.SupportedLanguages);
    }

    [Fact]
    public void Configured_languages_replace_the_built_in_list()
    {
        var provider = new ConfigurationSupportedLanguagesProvider(Options.Create(
            new LocalizationOptions { DefaultLanguage = "en", SupportedLanguages = ["en", "ka"] }));

        Assert.Equal("en", provider.DefaultLanguage);
        Assert.False(provider.IsSupported("ru"));
    }

    [Fact]
    public void A_default_language_outside_the_supported_list_fails_fast()
    {
        Assert.Throws<InvalidOperationException>(() => new ConfigurationSupportedLanguagesProvider(Options.Create(
            new LocalizationOptions { DefaultLanguage = "de", SupportedLanguages = ["en", "ka"] })));
    }
}
