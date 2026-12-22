using GM.Identity.Sample.Application.Infrastructure.Services.OAuth;
using GM.Mediator.Contracts;
using Microsoft.AspNetCore.WebUtilities;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace GM.Identity.Sample.Application.Accounts.Queries.GetExternalReturnUrl;

/// <summary>
/// The app address, with the provider's answer added, that the external sign-in callback sends the browser to. Null
/// when the state is unknown or expired: there is no address to trust then.
/// </summary>
public class GetExternalReturnUrlQuery : IRequest<string?>
{
    public string? State { get; set; }
    public string? Code { get; set; }

    /// <summary>The provider's error, e.g. <c>access_denied</c> when the user cancelled.</summary>
    public string? Error { get; set; }
}

public class GetExternalReturnUrlQueryHandler(IOAuthService oAuthService) : IRequestHandler<GetExternalReturnUrlQuery, string?>
{
    public async Task<string?> Handle(GetExternalReturnUrlQuery request, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(request.State))
            return null;

        var returnUri = await oAuthService.FindReturnUri(request.State);
        if (returnUri is null)
            return null;

        var answer = new Dictionary<string, string?> { ["state"] = request.State };
        if (string.IsNullOrEmpty(request.Code))
            answer["error"] = string.IsNullOrEmpty(request.Error) ? "unknown" : request.Error;
        else
            answer["code"] = request.Code;
        return QueryHelpers.AddQueryString(returnUri, answer);
    }
}
