using GM.Identity.Sample.Application.Users.Commands.CreateUser;
using GM.Identity.Sample.Domain.BoundedContext.IdentityBoundedContext.UserAggregate;
using GM.Identity.Sample.Persistence.Context;
using GM.Mediator.Contracts;
using GM.Testing;
using GM.Testing.AspNetCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

using System;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;

namespace GM.Identity.Sample.Tests;

/// <summary>
/// PUT /api/v1/Users/{id} with a personalInfo body, for a user who has none yet, creates the user_personal_info
/// row, and a second PUT updates that row. The first save used to fail with a 500 (EF UPDATEd a row that didn't
/// exist) until GM.Identity stopped treating the client-assigned Guid keys as store-generated. Calls run as the
/// seeded admin through the seeded client. Requires PostgreSQL + Redis; no-ops if they aren't reachable.
/// </summary>
public sealed class UpdateUserPersonalInfoEndToEndTests : IAsyncLifetime
{
    private const string SeededClientId = "11111111-1111-1111-1111-111111111111";

    private readonly GmWebApplicationFactory<Program> _factory = new();
    private readonly string _userName = $"personal-{Guid.NewGuid():N}";
    private Guid _adminId;
    private Guid _userId;
    private bool _infraReady;

    public async Task InitializeAsync()
    {
        try
        {
            using var scope = _factory.Services.CreateScope();
            var context = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            _adminId = await context.Set<User>().IgnoreQueryFilters()
                .Where(u => u.Email == "admin@local").Select(u => u.Id).FirstAsync();
            _infraReady = true;
        }
        catch
        {
            _infraReady = false; // Postgres/Redis unavailable — tests will no-op.
        }
    }

    public async Task DisposeAsync()
    {
        if (_infraReady && _userId != Guid.Empty)
        {
            try
            {
                using var scope = _factory.Services.CreateScope();
                var context = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
                await context.Set<UserPersonalInfo>().IgnoreQueryFilters().Where(p => p.UserId == _userId).ExecuteDeleteAsync();
                await context.Set<User>().IgnoreQueryFilters().Where(u => u.Id == _userId).ExecuteDeleteAsync();
            }
            catch { /* best-effort cleanup */ }
        }
        await _factory.DisposeAsync();
    }

    [Fact]
    public async Task Put_with_personal_info_creates_it_for_a_user_without_one_then_updates_it()
    {
        if (!_infraReady) return;

        _userId = await SendAsync(new CreateUserCommand
        {
            Username = _userName,
            Email = $"{_userName}@test.local",
            Password = "Kx9!vR2#mQ7$wZ4p",
        });
        Assert.Null(await PersonalInfoAsync());

        await PutAsync(new { firstName = "Ada", lastName = "Lovelace", personalNumber = "01001012345", birthDate = "1815-12-10T00:00:00Z" });

        var created = await PersonalInfoAsync();
        Assert.NotNull(created);
        Assert.Equal("Ada", created.FirstName);
        Assert.Equal("Lovelace", created.LastName);
        Assert.Equal("01001012345", created.PersonalNumber);

        await PutAsync(new { firstName = "Ada", lastName = "King" });

        var updated = await PersonalInfoAsync();
        Assert.NotNull(updated);
        Assert.Equal(created.Id, updated.Id); // the same row, updated in place
        Assert.Equal("King", updated.LastName);
    }

    private async Task PutAsync(object personalInfo)
    {
        var body = new { username = _userName, email = $"{_userName}@test.local", personalInfo };

        // Plays the gateway: the seeded admin (every permission) acting through the seeded client (every scope).
        using var request = new HttpRequestMessage(HttpMethod.Put, $"/api/v1/Users/{_userId}");
        request.Headers.Add("X-User-Id", _adminId.ToString("D"));
        request.Headers.Add("X-Client-Id", SeededClientId);
        request.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");

        var response = await _factory.CreateClient().SendAsync(request);
        await response.ShouldBeOkAsync();
    }

    private async Task<UserPersonalInfo?> PersonalInfoAsync()
    {
        using var scope = _factory.Services.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        return await context.Set<UserPersonalInfo>().IgnoreQueryFilters().AsNoTracking()
            .SingleOrDefaultAsync(p => p.UserId == _userId);
    }

    private async Task<TResult> SendAsync<TResult>(IRequest<TResult> request)
    {
        using var scope = _factory.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<IMediator>().Send(request);
    }
}
