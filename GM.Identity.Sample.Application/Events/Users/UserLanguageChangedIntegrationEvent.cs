using GM.Messaging.Domain.Events;
using Wolverine.Attributes;

namespace GM.Identity.Sample.Application.Events.Users;

// Raised when a user's language actually changes, so other services (notifications, for one) can talk to them in
// it. Written to the outbox in the same save as the change. UserId and OccurredAtUtc are inherited from
// IntegrationEvent; set UserId via object initializer. Theme changes raise nothing: no other service needs them.
// MessageIdentity pins the cross-service wire name — must match the consumer alias.
[MessageIdentity("user.language.changed")]
public sealed record UserLanguageChangedIntegrationEvent(string Language) : IntegrationEvent;
