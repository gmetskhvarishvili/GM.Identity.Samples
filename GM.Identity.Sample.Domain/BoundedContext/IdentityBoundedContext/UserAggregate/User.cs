using GM.EntityFramework.Domain.Abstractions;
using GM.Identity.Sample.Domain.BoundedContext.AccessControlBoundedContext.ClientScopeAggregate;
using GM.Identity.Sample.Domain.BoundedContext.AccessControlBoundedContext.OperationAggregate;
using GM.Identity.Sample.Domain.BoundedContext.AccessControlBoundedContext.PermissionAggregate;
using GM.Identity.Sample.Domain.BoundedContext.AccessControlBoundedContext.RoleAggregate;
using GM.Identity.Sample.Domain.BoundedContext.AccessControlBoundedContext.RolePermissionAggregate;
using GM.Identity.Sample.Domain.BoundedContext.AccessControlBoundedContext.ScopeAggregate;
using GM.Identity.Sample.Domain.BoundedContext.AccessControlBoundedContext.ScopeOperationAggregate;
using GM.Identity.Sample.Domain.BoundedContext.AccessControlBoundedContext.UserRoleAggregate;
using GM.Identity.Sample.Domain.BoundedContext.AuthorizationBoundedContext.ClientSessionAggregate;
using GM.Identity.Sample.Domain.BoundedContext.AuthorizationBoundedContext.UserSessionAggregate;
using GM.Identity.Sample.Domain.BoundedContext.IdentityBoundedContext.ClientAggregate;
using GM.Identity.Sample.Domain.BoundedContext.IdentityBoundedContext.TwoFactorAuthTypeAggregate;
using GM.Identity.Sample.Domain.BoundedContext.IdentityBoundedContext.UserTwoFactorAuthTypeAggregate;
using GM.Identity.Domain.Identity.UserAggregate.Entities;

using System;

namespace GM.Identity.Sample.Domain.BoundedContext.IdentityBoundedContext.UserAggregate;

public class User : GMUser
<Client, ClientSession, ClientScope, Scope, ScopeOperation, Operation,
    User, UserSession, TwoFactorAuthType, UserTwoFactorAuthType,
    UserRole, Role, RolePermission, Permission>, IAggregateRoot
{
    private User()
    {

    }

    private User(
        string username,
        string? email,
        string? phoneNumber) : base(
        username,
        email,
        phoneNumber)
    {
    }

    public static User Create(
        string username,
        string? email,
        string? phoneNumber) => new(username, email, phoneNumber);

    /// <summary>
    /// Whether the user chose the password. False for an account a provider (Google, Facebook, Apple) made, until
    /// its owner sets one: nobody knows the password it holds, so nobody can be asked for it.
    /// </summary>
    public bool HasPassword { get; private set; }

    /// <summary>Stores a password the user chose.</summary>
    public new void UpdatePassword(string passwordHash, string passwordSalt)
    {
        base.UpdatePassword(passwordHash, passwordSalt);
        HasPassword = true;
    }

    /// <summary>Fills the required password of an account that signs in another way, with one nobody knows.</summary>
    public void SetUnknownPassword(string passwordHash, string passwordSalt)
    {
        base.UpdatePassword(passwordHash, passwordSalt);
        HasPassword = false;
    }

    /// <summary>Language and theme, held 1:1. Null until the user first changes one of them (defaults apply).</summary>
    public UserPreferences? Preferences { get; private set; }

    /// <summary>
    /// Changes the given preferences (null leaves one as it is), creating the 1:1 row on first use from the
    /// defaults. Returns whether the effective language changed, so a language event is raised only for a real change.
    /// </summary>
    public bool UpdatePreferences(string? language, string? theme, string defaultLanguage, string defaultTheme)
    {
        var languageBefore = Preferences?.Language ?? defaultLanguage;
        Preferences ??= UserPreferences.Create(Id, defaultLanguage, defaultTheme);

        if (theme is not null) Preferences.SetTheme(theme);
        if (language is not null) Preferences.SetLanguage(language);

        return !string.Equals(Preferences.Language, languageBefore, StringComparison.Ordinal);
    }

    /// <summary>Optional personal details, held 1:1 and owned by the user aggregate.</summary>
    public UserPersonalInfo? PersonalInfo { get; private set; }

    /// <summary>Sets or updates the user's personal details (creates the 1:1 row on first use).</summary>
    public void SetPersonalInfo(string? firstName, string? lastName, string? personalNumber, DateTime? birthDate)
    {
        if (PersonalInfo is null)
            PersonalInfo = UserPersonalInfo.Create(Id, firstName, lastName, personalNumber, birthDate);
        else
            PersonalInfo.Update(firstName, lastName, personalNumber, birthDate);
    }
}
