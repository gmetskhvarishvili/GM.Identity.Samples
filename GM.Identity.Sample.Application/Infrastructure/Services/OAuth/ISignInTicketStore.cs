using System;
using System.Threading.Tasks;

namespace GM.Identity.Sample.Application.Infrastructure.Services.OAuth;

/// <summary>A finished first factor that still needs the second one.</summary>
public record SignInTicket(Guid UserId, Guid ClientId, string Provider);

/// <summary>
/// Keeps the first factor of an external sign-in while the user completes the second one. The password flow sends
/// the password again with the code; an external sign-in has none, so it sends the ticket instead. A ticket is
/// opaque, short-lived, and gone after a successful sign-in or too many wrong codes.
/// </summary>
public interface ISignInTicketStore
{
    Task<string> CreateAsync(SignInTicket ticket);

    /// <summary>The ticket, or null when it is unknown, expired, used or has too many wrong codes.</summary>
    Task<SignInTicket?> FindAsync(string ticket);

    Task CountWrongCodeAsync(string ticket);

    /// <summary>Uses the ticket up. False when another request already did.</summary>
    Task<bool> RemoveAsync(string ticket);
}
