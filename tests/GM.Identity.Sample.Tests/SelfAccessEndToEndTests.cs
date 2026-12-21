using GM.Identity.Authorization;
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

    private readonly GmWebApplicationFactory<Program> _factory = new();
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
        Assert.Contains(_plainUserName, await response.Content.ReadAsStringAsync());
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
        HttpMethod method, string path, Guid userId, HttpContent? content = null, string? clientId = null)
    {
        var request = new HttpRequestMessage(method, path) { Content = content };
        request.Headers.Add("X-User-Id", userId.ToString("D"));
        request.Headers.Add("X-Client-Id", clientId ?? _selfServiceClientId.ToString("D"));
        return _factory.CreateClient().SendAsync(request);
    }
}
