namespace GM.Identity.Sample.API.Users;

/// <summary>Partial update of a user's preferences: send only what changes; a missing or null field stays as it is.</summary>
public class UpdateUserPreferencesModel
{
    /// <summary>A supported language code (<c>ka</c>, <c>ru</c>, <c>en</c> by default).</summary>
    public string? Language { get; set; }

    /// <summary><c>system</c>, <c>light</c> or <c>dark</c>.</summary>
    public string? Theme { get; set; }
}
