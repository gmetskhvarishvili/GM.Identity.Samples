using GM.Identity.Domain.Identity.UserPreferencesAggregate.Entities;

using System;

namespace GM.Identity.Sample.Domain.BoundedContext.IdentityBoundedContext.UserAggregate;

/// <summary>
/// The sample's concrete preferences entity (language and theme). Its shape and behaviour live in the GM.Identity
/// base <see cref="GMUserPreferences"/>; it is owned 1:1 by <see cref="User"/> and persisted with it, in its own
/// table so it stays apart from credentials and could move to a profile service later.
/// </summary>
public class UserPreferences : GMUserPreferences
{
    private UserPreferences() { } // EF Core materialization

    private UserPreferences(Guid userId, string language, string theme) : base(userId, language, theme) { }

    public static UserPreferences Create(Guid userId, string language, string theme) => new(userId, language, theme);
}
