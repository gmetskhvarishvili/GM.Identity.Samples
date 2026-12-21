namespace GM.Identity.Sample.API.Users;

/// <summary>
/// A user's language and theme. Not carried in the access token: clients read it here after sign-in, cache it, and
/// overwrite their local copy with it.
/// </summary>
public class UserPreferencesModel
{
    /// <summary>Language code, e.g. <c>ka</c>, <c>ru</c> or <c>en</c>. <c>ka</c> until the user picks one.</summary>
    public string Language { get; set; } = null!;

    /// <summary><c>system</c> (follow the device setting), <c>light</c> or <c>dark</c>. <c>system</c> until the user picks one.</summary>
    public string Theme { get; set; } = null!;
}
