using System.Threading;
using System.Threading.Tasks;

namespace GM.Identity.Sample.Application.Infrastructure.Services.OAuth;

public interface IOAuthService
{
    public Task<string> GetRedirectUri(GetRedirectUriDto request, CancellationToken cancellationToken);

    /// <summary>
    /// The app address the callback should pass the provider's answer on to, or null when <paramref name="state"/>
    /// is unknown or expired. Doesn't use the state up: completing the sign-in does.
    /// </summary>
    public Task<string?> FindReturnUri(string state);

    /// <summary>Exchanges the code and returns who signed in. Works once per state.</summary>
    public Task<ExternalIdentity> CompleteLogin(CompleteExternalLoginDto request, CancellationToken cancellationToken);
}
