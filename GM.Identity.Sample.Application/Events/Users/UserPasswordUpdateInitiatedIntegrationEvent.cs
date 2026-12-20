using GM.Messaging.Domain.Events;
using Wolverine.Attributes;

namespace GM.Identity.Sample.Application.Events.Users;

// Raised by UpdateUserPasswordInit once the current password checks out and the new one meets the rules. GM.OTP
// generates a code under Subject (the user id, what UpdateUserPassword verifies against, whichever channel
// delivered it) and GM.Notifications sends it to Destination over Channel (0 = Email, 1 = SMS, 2 = WhatsApp).
// The new password itself never leaves this service: UpdateUserPassword receives it again with the code.
// UserId is inherited from IntegrationEvent; set it via object initializer. MessageIdentity pins the cross-service
// wire name and must match the alias on the consumer side (GM.OTP).
[MessageIdentity("user.password.update.initiated")]
public sealed record UserPasswordUpdateInitiatedIntegrationEvent(
    [property: SensitiveData] string Subject,
    [property: SensitiveData] string Destination,
    int Channel) : IntegrationEvent;
