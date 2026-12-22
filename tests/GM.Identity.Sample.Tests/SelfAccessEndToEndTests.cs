using GM.Identity.Authorization;
using GM.Identity.Sample.Application.Infrastructure.Services.OTP;
using GM.Identity.Sample.Domain.BoundedContext.AuthorizationBoundedContext.UserSessionAggregate;
using GM.Identity.Sample.Domain.BoundedContext.MessagingBoundedContext.OutboxMessageAggregate;
using GM.Identity.Sample.Domain.BoundedContext.AccessControlBoundedContext.ScopeAggregate;
using GM.Identity.Sample.Domain.BoundedContext.IdentityBoundedContext.UserAggregate;
using GM.Identity.Sample.Domain.SeedWork;
using GM.Identity.Sample.Persistence.Context;
using GM.Testing;
using GM.Testing.AspNetCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Tasks;

namespace GM.Identity.Sample.Tests;

/// <summary>
/// End-to-end proof that the per-user <c>users/{id}</c> endpoints also serve the user themself — what a gateway
/// exposes as <c>/me</c> by putting the caller's id from the token into the path. When <c>{id}</c> is the
/// forwarded user (X-User-Id) no permission is needed and a client holding only the own-account scope may call;
/// another user's id, or an admin-only action on oneself, is still forbidden. Requires Postgres + Redis;
/// no-ops if they aren't reachable.
/// </summary>
public sealed class SelfAccessEndToEndTests : IAsyncLifetime
{
    // The seeded OAuth client, granted every seeded scope (read, manage and own account).
    private const string SeededClientId = "11111111-1111-1111-1111-111111111111";

    private readonly GmWebApplicationFactory<Program> _factory =
        new GmWebApplicationFactory<Program>().ReplaceService<IOTPService>(new FakeOtpService());
    private readonly string _plainUserName = $"self-plain-{Guid.NewGuid():N}";
    // A customer-facing client: granted only the own-account scope (wired in the Redis scope projection).
    private readonly Guid _selfServiceClientId = Guid.NewGuid();
    private Guid _adminId;
    private Guid _plainUserId;
    private bool _infraReady;

    public async Task InitializeAsync()
    {
        try
        {
            using var scope = _factory.Services.CreateScope();
            var context = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            _adminId = await context.Set<User>().IgnoreQueryFilters()
                .Where(u => u.Email == "admin@local").Select(u => u.Id).FirstAsync();

            var plain = User.Create(_plainUserName, $"{_plainUserName}@test.local", null); // no roles
            var (hash, salt) = PasswordHasher.Hash("Correct123!");
            plain.UpdatePassword(hash, salt);
            await context.Set<User>().AddAsync(plain);
            await context.SaveChangesAsync();
            _plainUserId = plain.Id;

            var ownAccountScopeId = await context.Set<Scope>()
                .Where(s => s.Name == ScopeOperations.OwnAccountScope && !s.IsDeleted).Select(s => s.Id).FirstAsync();
            await scope.ServiceProvider.GetRequiredService<IScopeCache>()
                .AddClientScopeAsync(_selfServiceClientId, ownAccountScopeId);
            _infraReady = true;
        }
        catch
        {
            _infraReady = false;
        }
    }

    public async Task DisposeAsync()
    {
        if (_infraReady)
        {
            try
            {
                using var scope = _factory.Services.CreateScope();
                var context = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
                await context.Set<UserSession>().IgnoreQueryFilters().Where(s => s.UserId == _plainUserId).ExecuteDeleteAsync();
                await context.Set<OutboxMessage>().Where(m => m.UserId == _plainUserId).ExecuteDeleteAsync();
                await context.Set<User>().IgnoreQueryFilters().Where(u => u.Id == _plainUserId).ExecuteDeleteAsync();
                await scope.ServiceProvider.GetRequiredService<IScopeCache>().RemoveClientAsync(_selfServiceClientId);
            }
            catch { /* best-effort cleanup */ }
        }
        await _factory.DisposeAsync();
    }

    [Fact]
    public async Task A_user_reads_their_own_details_without_permission_through_a_self_service_client()
    {
        if (!_infraReady) return;

        var response = await SendAsync(HttpMethod.Get, $"/api/v1/Users/{_plainUserId}", _plainUserId);
        await response.ShouldBeOkAsync();
        var body = await response.Content.ReadAsStringAsync();
        Assert.Contains(_plainUserName, body);
        Assert.Contains("\"hasPassword\":true", body);
    }

    [Fact]
    public async Task A_user_without_a_password_sees_that_and_can_ask_to_set_one()
    {
        if (!_infraReady) return;
        using (var scope = _factory.Services.CreateScope())
        {
            var context = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var user = await context.Set<User>().SingleAsync(u => u.Id == _plainUserId);
            var (hash, salt) = PasswordHasher.Hash("Unknown123!");
            user.SetUnknownPassword(hash, salt);
            await context.SaveChangesAsync();
        }

        var details = await SendAsync(HttpMethod.Get, $"/api/v1/Users/{_plainUserId}", _plainUserId);
        Assert.Contains("\"hasPassword\":false", await details.Content.ReadAsStringAsync());

        // The email isn't confirmed, so no code goes out; what matters is that no current password is asked for.
        var init = await SendAsync(HttpMethod.Post, $"/api/v1/Users/{_plainUserId}/Password/Init", _plainUserId,
            System.Net.Http.Json.JsonContent.Create(new { password = "Different456!", confirmationType = 0 }));
        Assert.Contains("not confirmed", await init.Content.ReadAsStringAsync());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_password_change_ends_the_other_sessions_but_not_the_one_it_is_made_from(bool byTheUser)
    {
        if (!_infraReady) return;
        var current = await AddSessionAsync();
        var other = await AddSessionAsync();

        // An admin's session is somebody else's, so none of the user's own is kept.
        var response = await SendAsync(HttpMethod.Put, $"/api/v1/Users/{_plainUserId}/Password",
            byTheUser ? _plainUserId : _adminId,
            JsonContent.Create(new { password = "Different456!", code = FakeOtpService.ValidCode }),
            byTheUser ? null : SeededClientId,
            byTheUser ? current : Guid.NewGuid());

        await response.ShouldBeOkAsync();
        Assert.Equal(!byTheUser, await IsRevokedAsync(current));
        Assert.True(await IsRevokedAsync(other));
    }

    [Theory]
    [InlineData(null)]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_password_change_leaves_the_other_sessions_alone_only_when_asked_to(bool? signOut)
    {
        if (!_infraReady) return;
        var current = await AddSessionAsync();
        var other = await AddSessionAsync();

        var response = await SendAsync(HttpMethod.Put, $"/api/v1/Users/{_plainUserId}/Password", _plainUserId,
            WithChoice(new() { ["password"] = "Different456!", ["code"] = FakeOtpService.ValidCode }, signOut),
            sessionId: current);

        await response.ShouldBeOkAsync();
        Assert.False(await IsRevokedAsync(current));
        Assert.Equal(signOut ?? true, await IsRevokedAsync(other));
    }

    [Theory]
    [InlineData(null)]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_password_reset_leaves_the_sessions_alone_only_when_asked_to(bool? signOut)
    {
        if (!_infraReady) return;
        var session = await AddSessionAsync();

        var response = await _factory.CreateClient().PostAsync("/api/v1/Users/Password/Recover", WithChoice(new()
        {
            ["email"] = $"{_plainUserName}@test.local", ["password"] = "Different456!", ["code"] = FakeOtpService.ValidCode,
        }, signOut));

        await response.ShouldBeOkAsync();
        Assert.Equal(signOut ?? true, await IsRevokedAsync(session));
    }

    [Fact]
    public async Task The_session_list_marks_the_one_it_is_asked_for_from()
    {
        if (!_infraReady) return;
        var current = await AddSessionAsync();
        var other = await AddSessionAsync();

        var response = await SendAsync(HttpMethod.Get, $"/api/v1/Users/{_plainUserId}/Sessions", _plainUserId, sessionId: current);

        await response.ShouldBeOkAsync();
        var sessions = (await response.Content.ReadFromJsonAsync<JsonElement>()).EnumerateArray()
            .ToDictionary(s => s.GetProperty("id").GetGuid(), s => s.GetProperty("isCurrent").GetBoolean());
        Assert.True(sessions[current]);
        Assert.False(sessions[other]);
    }

    /// <summary>The app doesn't show the birth date; it sends back the one it read, so that a save keeps it.</summary>
    [Fact]
    public async Task A_birth_date_sent_back_as_it_was_read_is_kept()
    {
        if (!_infraReady) return;
        var path = $"/api/v1/Users/{_plainUserId}";
        async Task SaveAsync(object birthDate) => await (await SendAsync(HttpMethod.Put, path, _plainUserId,
            JsonContent.Create(new
            {
                username = _plainUserName, email = $"{_plainUserName}@test.local",
                personalInfo = new { firstName = "Nino", birthDate },
            }))).ShouldBeOkAsync();
        async Task<string?> ReadAsync() =>
            (await (await SendAsync(HttpMethod.Get, path, _plainUserId)).Content.ReadFromJsonAsync<JsonElement>())
            .GetProperty("personalInfo").GetProperty("birthDate").GetString();

        await SaveAsync("1990-05-17T00:00:00Z");
        var read = await ReadAsync();
        await SaveAsync(read!);

        Assert.StartsWith("1990-05-17", read);
        Assert.Equal(read, await ReadAsync());
    }

    /// <summary>Null leaves the choice out of the request, as an older app does.</summary>
    private static JsonContent WithChoice(Dictionary<string, object> body, bool? signOut)
    {
        if (signOut is not null) body["signOutOtherDevices"] = signOut.Value;
        return JsonContent.Create(body);
    }

    private async Task<Guid> AddSessionAsync()
    {
        using var scope = _factory.Services.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var session = UserSession.Create(_plainUserId, Guid.Parse(SeededClientId), null,
            TokenGenerator.Hash(TokenGenerator.Generate()), DateTime.UtcNow.AddHours(1), null);
        await context.Set<UserSession>().AddAsync(session);
        await context.SaveChangesAsync();
        return session.Id;
    }

    private async Task<bool> IsRevokedAsync(Guid sessionId)
    {
        using var scope = _factory.Services.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        return (await context.Set<UserSession>().AsNoTracking().SingleAsync(s => s.Id == sessionId)).IsRevoked;
    }

    [Fact]
    public async Task An_admin_changes_somebody_elses_password_with_the_code_that_user_got()
    {
        if (!_infraReady) return;
        await ConfirmEmailAsync();
        var path = $"/api/v1/Users/{_plainUserId}/Password";

        var init = await SendAsync(HttpMethod.Post, $"{path}/Init", _adminId,
            JsonContent.Create(new { password = "Different456!", confirmationType = 0 }), SeededClientId);
        await init.ShouldBeOkAsync();

        var wrongCode = await SendAsync(HttpMethod.Put, path, _adminId,
            JsonContent.Create(new { password = "Different456!", code = "000000" }), SeededClientId);
        Assert.Equal(HttpStatusCode.BadRequest, wrongCode.StatusCode);

        var update = await SendAsync(HttpMethod.Put, path, _adminId,
            JsonContent.Create(new { password = "Different456!", code = FakeOtpService.ValidCode }), SeededClientId);
        await update.ShouldBeOkAsync();
    }

    [Fact]
    public async Task Users_changing_their_own_password_must_know_the_current_one()
    {
        if (!_infraReady) return;
        await ConfirmEmailAsync();

        var init = await SendAsync(HttpMethod.Post, $"/api/v1/Users/{_plainUserId}/Password/Init", _plainUserId,
            JsonContent.Create(new { password = "Different456!", confirmationType = 0 }));
        Assert.Equal(HttpStatusCode.BadRequest, init.StatusCode);
    }

    [Fact]
    public async Task Somebody_without_the_permission_cannot_change_another_users_password()
    {
        if (!_infraReady) return;

        var init = await SendAsync(HttpMethod.Post, $"/api/v1/Users/{_adminId}/Password/Init", _plainUserId,
            JsonContent.Create(new { password = "Different456!", confirmationType = 0 }), SeededClientId);
        Assert.Equal(HttpStatusCode.Forbidden, init.StatusCode);
    }

    private async Task ConfirmEmailAsync()
    {
        using var scope = _factory.Services.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        (await context.Set<User>().SingleAsync(u => u.Id == _plainUserId)).ConfirmEmail();
        await context.SaveChangesAsync();
    }

    [Fact]
    public async Task A_user_cannot_read_another_user()
    {
        if (!_infraReady) return;

        var response = await SendAsync(HttpMethod.Get, $"/api/v1/Users/{_adminId}", _plainUserId);
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task A_user_updates_their_own_profile()
    {
        if (!_infraReady) return;

        var response = await SendAsync(HttpMethod.Put, $"/api/v1/Users/{_plainUserId}", _plainUserId,
            JsonContent.Create(new
            {
                username = _plainUserName,
                email = $"{_plainUserName}@test.local",
                phoneNumber = "+995555000111",
            }));
        await response.ShouldBeOkAsync();

        using var scope = _factory.Services.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var phoneNumber = await context.Set<User>().IgnoreQueryFilters().AsNoTracking()
            .Where(u => u.Id == _plainUserId).Select(u => u.PhoneNumber).FirstAsync();
        Assert.Equal("+995555000111", phoneNumber);
    }

    [Fact]
    public async Task Admin_only_actions_stay_forbidden_on_oneself()
    {
        if (!_infraReady) return;

        Assert.Equal(HttpStatusCode.Forbidden,
            (await SendAsync(HttpMethod.Put, $"/api/v1/Users/{_plainUserId}/Block", _plainUserId)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden,
            (await SendAsync(HttpMethod.Get, $"/api/v1/Users/{_plainUserId}/Roles", _plainUserId)).StatusCode);
    }

    [Fact]
    public async Task A_self_service_client_cannot_act_on_another_user_even_for_an_admin()
    {
        if (!_infraReady) return;

        // The admin holds every permission, but this client lacks read:identity: only their own id is open to it.
        var response = await SendAsync(HttpMethod.Get, $"/api/v1/Users/{_plainUserId}", _adminId);
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task User_permissions_list_every_permission_the_user_holds_through_roles()
    {
        if (!_infraReady) return;

        var response = await SendAsync(HttpMethod.Get, $"/api/v1/Users/{_adminId}/Permissions", _adminId, clientId: SeededClientId);
        await response.ShouldBeOkAsync();

        var permissions = await response.Content.ReadFromJsonAsync<List<string>>();
        Assert.Contains("GetPermissionsList", permissions!);   // the seeded Administrator role holds every action
        Assert.Equal(permissions!.Count, permissions.Distinct().Count());
    }

    [Fact]
    public async Task A_user_without_roles_has_no_permissions_and_needs_none_to_ask()
    {
        if (!_infraReady) return;

        var response = await SendAsync(HttpMethod.Get, $"/api/v1/Users/{_plainUserId}/Permissions", _plainUserId);
        await response.ShouldBeOkAsync();
        Assert.Empty((await response.Content.ReadFromJsonAsync<List<string>>())!);
    }

    [Fact]
    public async Task Without_a_forwarded_user_the_self_endpoints_answer_401()
    {
        if (!_infraReady) return;

        var request = new HttpRequestMessage(HttpMethod.Get, $"/api/v1/Users/{_plainUserId}/Permissions");
        request.Headers.Add("X-Client-Id", _selfServiceClientId.ToString("D"));
        var response = await _factory.CreateClient().SendAsync(request);
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task A_user_deletes_only_their_own_account()
    {
        if (!_infraReady) return;

        Assert.Equal(HttpStatusCode.Forbidden,
            (await SendAsync(HttpMethod.Delete, $"/api/v1/Users/{_adminId}", _plainUserId)).StatusCode);

        var response = await SendAsync(HttpMethod.Delete, $"/api/v1/Users/{_plainUserId}", _plainUserId);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        using var scope = _factory.Services.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        Assert.True(await context.Set<User>().IgnoreQueryFilters().AsNoTracking()
            .Where(u => u.Id == _plainUserId).Select(u => u.IsDeleted).FirstAsync());
        Assert.False(await context.Set<User>().IgnoreQueryFilters().AsNoTracking()
            .Where(u => u.Id == _adminId).Select(u => u.IsDeleted).FirstAsync());

        // Gone now: asking again is 404.
        Assert.Equal(HttpStatusCode.NotFound,
            (await SendAsync(HttpMethod.Delete, $"/api/v1/Users/{_plainUserId}", _plainUserId)).StatusCode);
    }

    private Task<HttpResponseMessage> SendAsync(
        HttpMethod method, string path, Guid userId, HttpContent? content = null, string? clientId = null,
        Guid? sessionId = null)
    {
        var request = new HttpRequestMessage(method, path) { Content = content };
        request.Headers.Add("X-User-Id", userId.ToString("D"));
        request.Headers.Add("X-Client-Id", clientId ?? _selfServiceClientId.ToString("D"));
        if (sessionId is not null) request.Headers.Add("X-Session-Id", sessionId.Value.ToString("D"));
        return _factory.CreateClient().SendAsync(request);
    }
}
