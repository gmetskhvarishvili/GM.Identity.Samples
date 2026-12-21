using GM.Identity.Authorization;
using GM.Identity.Sample.Domain.BoundedContext.AccessControlBoundedContext.ScopeAggregate;
using GM.Identity.Sample.Domain.BoundedContext.IdentityBoundedContext.UserAggregate;
using GM.Identity.Sample.Domain.BoundedContext.MessagingBoundedContext.OutboxMessageAggregate;
using GM.Identity.Sample.Domain.SeedWork;
using GM.Identity.Sample.Persistence.Context;
using GM.Testing;
using GM.Testing.AspNetCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Tasks;

namespace GM.Identity.Sample.Tests;

/// <summary>
/// GET/PATCH <c>users/{id}/Preferences</c>, which the gateways expose as <c>/me/preferences</c> with the id from the
/// token. Called as the user themself through a client holding only the own-account scope. Defaults when nothing is
/// stored, partial updates, a UserLanguageChanged outbox row only for a real language change, 400 for bad values,
/// and no access to another user's preferences. Requires Postgres + Redis; no-ops if they aren't reachable.
/// </summary>
public sealed class UserPreferencesEndToEndTests : IAsyncLifetime
{
    private const string LanguageChangedMarker = "UserLanguageChangedIntegrationEvent";

    private readonly GmWebApplicationFactory<Program> _factory = new();
    private readonly Guid _selfServiceClientId = Guid.NewGuid();
    private Guid _userId;
    private Guid _otherUserId;
    private bool _infraReady;

    public async Task InitializeAsync()
    {
        try
        {
            using var scope = _factory.Services.CreateScope();
            var context = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            _userId = await AddUserAsync(context, "prefs");
            _otherUserId = await AddUserAsync(context, "prefs-other");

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
                Guid[] ids = [_userId, _otherUserId];
                await context.Set<OutboxMessage>().Where(m => m.UserId != null && ids.Contains(m.UserId.Value)).ExecuteDeleteAsync();
                await context.Set<User>().IgnoreQueryFilters().Where(u => ids.Contains(u.Id)).ExecuteDeleteAsync();
                await scope.ServiceProvider.GetRequiredService<IScopeCache>().RemoveClientAsync(_selfServiceClientId);
            }
            catch { /* best-effort cleanup */ }
        }
        await _factory.DisposeAsync();
    }

    [Fact]
    public async Task A_user_who_never_set_preferences_gets_the_defaults()
    {
        if (!_infraReady) return;

        var response = await SendAsync(HttpMethod.Get, _userId, _userId);
        await response.ShouldBeOkAsync();

        var preferences = await ReadAsync(response);
        Assert.Equal("ka", preferences.Language);
        Assert.Equal("system", preferences.Theme);
        Assert.False(await HasRowAsync());
    }

    [Fact]
    public async Task Changing_only_the_theme_keeps_the_language_and_publishes_nothing()
    {
        if (!_infraReady) return;

        var response = await SendAsync(HttpMethod.Patch, _userId, _userId, new { theme = "dark" });
        await response.ShouldBeOkAsync();

        var preferences = await ReadAsync(response);
        Assert.Equal("ka", preferences.Language);
        Assert.Equal("dark", preferences.Theme);
        Assert.True(await HasRowAsync());
        Assert.Equal(0, await CountLanguageChangedAsync());

        var reread = await ReadAsync(await SendAsync(HttpMethod.Get, _userId, _userId));
        Assert.Equal("dark", reread.Theme);
    }

    [Fact]
    public async Task Changing_the_language_publishes_one_event_and_repeating_it_publishes_none()
    {
        if (!_infraReady) return;

        var response = await SendAsync(HttpMethod.Patch, _userId, _userId, new { language = "ru" });
        await response.ShouldBeOkAsync();
        var preferences = await ReadAsync(response);
        Assert.Equal("ru", preferences.Language);
        Assert.Equal("system", preferences.Theme);
        Assert.Equal(1, await CountLanguageChangedAsync());

        await (await SendAsync(HttpMethod.Patch, _userId, _userId, new { language = "ru", theme = "light" })).ShouldBeOkAsync();
        Assert.Equal(1, await CountLanguageChangedAsync());
    }

    [Theory]
    [InlineData("blue", null)]
    [InlineData(null, "de")]
    public async Task An_unknown_theme_or_unsupported_language_is_a_400_and_changes_nothing(string? theme, string? language)
    {
        if (!_infraReady) return;

        var response = await SendAsync(HttpMethod.Patch, _userId, _userId, new { theme, language });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.False(await HasRowAsync());
    }

    [Fact]
    public async Task A_user_cannot_read_or_change_another_users_preferences()
    {
        if (!_infraReady) return;

        Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(HttpMethod.Get, _otherUserId, _userId)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden,
            (await SendAsync(HttpMethod.Patch, _otherUserId, _userId, new { theme = "dark" })).StatusCode);
    }

    [Fact]
    public async Task Without_a_forwarded_user_the_preferences_answer_401()
    {
        if (!_infraReady) return;

        var request = new HttpRequestMessage(HttpMethod.Get, $"/api/v1/Users/{_userId}/Preferences");
        request.Headers.Add("X-Client-Id", _selfServiceClientId.ToString("D"));
        Assert.Equal(HttpStatusCode.Unauthorized, (await _factory.CreateClient().SendAsync(request)).StatusCode);
    }

    [Fact]
    public async Task A_deleted_users_preferences_are_gone()
    {
        if (!_infraReady) return;

        await (await SendAsync(HttpMethod.Patch, _userId, _userId, new { theme = "dark" })).ShouldBeOkAsync();

        var request = new HttpRequestMessage(HttpMethod.Delete, $"/api/v1/Users/{_userId}");
        AddActor(request, _userId);
        Assert.Equal(HttpStatusCode.OK, (await _factory.CreateClient().SendAsync(request)).StatusCode);

        // The user is soft-deleted; their preferences row stays (a hard delete would cascade) but is unreachable.
        Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(HttpMethod.Get, _userId, _userId)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound,
            (await SendAsync(HttpMethod.Patch, _userId, _userId, new { theme = "light" })).StatusCode);
    }

    private static async Task<Guid> AddUserAsync(ApplicationDbContext context, string prefix)
    {
        var name = $"{prefix}-{Guid.NewGuid():N}";
        var user = User.Create(name, $"{name}@test.local", null);
        var (hash, salt) = PasswordHasher.Hash("Correct123!");
        user.UpdatePassword(hash, salt);
        await context.Set<User>().AddAsync(user);
        await context.SaveChangesAsync();
        return user.Id;
    }

    private Task<HttpResponseMessage> SendAsync(HttpMethod method, Guid targetUserId, Guid actingUserId, object? body = null)
    {
        var request = new HttpRequestMessage(method, $"/api/v1/Users/{targetUserId}/Preferences")
        {
            Content = body is null ? null : JsonContent.Create(body),
        };
        AddActor(request, actingUserId);
        return _factory.CreateClient().SendAsync(request);
    }

    private void AddActor(HttpRequestMessage request, Guid userId)
    {
        request.Headers.Add("X-User-Id", userId.ToString("D"));
        request.Headers.Add("X-Client-Id", _selfServiceClientId.ToString("D"));
    }

    private static async Task<PreferencesResponse> ReadAsync(HttpResponseMessage response) =>
        (await response.Content.ReadFromJsonAsync<PreferencesResponse>(new JsonSerializerOptions(JsonSerializerDefaults.Web)))!;

    private async Task<bool> HasRowAsync()
    {
        using var scope = _factory.Services.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        return await context.Set<UserPreferences>().IgnoreQueryFilters().AnyAsync(p => p.UserId == _userId);
    }

    private async Task<int> CountLanguageChangedAsync()
    {
        using var scope = _factory.Services.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        return await context.Set<OutboxMessage>()
            .CountAsync(m => m.UserId == _userId && m.EventType.Contains(LanguageChangedMarker));
    }

    private sealed record PreferencesResponse(string Language, string Theme);
}
