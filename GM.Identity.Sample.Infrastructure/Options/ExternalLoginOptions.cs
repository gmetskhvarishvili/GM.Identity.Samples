using System.Collections.Generic;

namespace GM.Identity.Sample.Infrastructure.Options;

/// <summary>
/// External sign-in for apps. Providers only redirect to registered web addresses, not to an app's own scheme
/// (<c>myapp://…</c>), so for the addresses in <see cref="ReturnUris"/> the provider is sent to
/// <see cref="CallbackUrl"/> and that endpoint passes the answer on to the app.
/// </summary>
public class ExternalLoginOptions
{
    public const string SectionName = "ExternalLogin";

    /// <summary>
    /// The public address of <c>/connect/external/callback</c> (through the gateway). Register exactly this
    /// address with every provider. Google and Facebook accept http://localhost for development; Apple needs https.
    /// </summary>
    public string? CallbackUrl { get; set; }

    /// <summary>The app addresses the callback may return to. Exact matches only.</summary>
    public List<string> ReturnUris { get; set; } = [];
}
