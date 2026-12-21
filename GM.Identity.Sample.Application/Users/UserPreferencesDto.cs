namespace GM.Identity.Sample.Application.Users;

/// <summary>A user's effective preferences: what they chose, or the defaults for anything they haven't.</summary>
public class UserPreferencesDto
{
    public string Language { get; set; } = null!;
    public string Theme { get; set; } = null!;
}
