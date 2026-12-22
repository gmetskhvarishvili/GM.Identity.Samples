using GM.Identity.Authorization;
using GM.Identity.Sample.Application.Infrastructure.Services.OTP;
using GM.Identity.Sample.Application.Users.Commands.UpdateUserPassword;
using GM.Identity.Sample.Application.Users.Commands.UpdateUserPasswordInit;
using GM.Identity.Sample.Application.Users.Queries.GetUserDetails;
using GM.Identity.Sample.Domain.BoundedContext.IdentityBoundedContext.UserAggregate;
using GM.Identity.Sample.Domain.BoundedContext.MessagingBoundedContext.OutboxMessageAggregate;
using GM.Identity.Sample.Domain.Enums;
using GM.Identity.Sample.Persistence.Context;
using GM.Mediator.Contracts;
using GM.Testing.AspNetCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace GM.Identity.Sample.Tests;

/// <summary>
/// The two-step password change. Init checks the current password and the new one, then queues a code (a
/// UserPasswordUpdateInitiated outbox row) to a confirmed contact without changing anything; Update applies the new
/// password only with a code the OTP service accepts. The OTP service is faked. Requires Postgres + Redis; no-ops
/// if they aren't reachable.
/// </summary>
public sealed class UpdateUserPasswordEndToEndTests : IAsyncLifetime
{
    private const string CurrentPassword = "Correct123!";
    private const string NewPassword = "Different456!";
    private const string InitiatedMarker = "UserPasswordUpdateInitiatedIntegrationEvent";

    private readonly FakeOtpService _otp = new();
    private readonly GmWebApplicationFactory<Program> _factory;
    private Guid _userId;
    private bool _infraReady;

    public UpdateUserPasswordEndToEndTests() =>
        _factory = new GmWebApplicationFactory<Program>().ReplaceService<IOTPService>(_otp);

    public async Task InitializeAsync()
    {
        try
        {
            using var scope = _factory.Services.CreateScope();
            var context = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            // Confirmed email, unconfirmed phone.
            var user = User.Create($"pwd-{Guid.NewGuid():N}", $"pwd-{Guid.NewGuid():N}@test.local", "+995555000111");
            var (hash, salt) = PasswordHasher.Hash(CurrentPassword);
            user.UpdatePassword(hash, salt);
            user.ConfirmEmail();
            await context.Set<User>().AddAsync(user);
            await context.SaveChangesAsync();
            _userId = user.Id;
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
                await context.Set<OutboxMessage>().Where(m => m.UserId == _userId).ExecuteDeleteAsync();
                await context.Set<User>().IgnoreQueryFilters().Where(u => u.Id == _userId).ExecuteDeleteAsync();
            }
            catch { /* best-effort cleanup */ }
        }
        await _factory.DisposeAsync();
    }

    [Fact]
    public async Task Init_queues_a_code_to_the_confirmed_email_and_changes_nothing()
    {
        if (!_infraReady) return;

        await SendAsync(Init(ConfirmationType.Email));

        Assert.Equal(1, await CountInitiatedAsync());
        Assert.True(await PasswordIsAsync(CurrentPassword));
    }

    [Fact]
    public async Task Init_with_a_wrong_current_password_is_rejected()
    {
        if (!_infraReady) return;

        var init = Init(ConfirmationType.Email);
        init.CurrentPassword = "Wrong123!";

        await Assert.ThrowsAnyAsync<Exception>(() => SendAsync(init));
        Assert.Equal(0, await CountInitiatedAsync());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public async Task Init_without_the_current_password_is_rejected(string? currentPassword)
    {
        if (!_infraReady) return;

        var init = Init(ConfirmationType.Email);
        init.CurrentPassword = currentPassword;

        await Assert.ThrowsAnyAsync<Exception>(() => SendAsync(init));
        Assert.Equal(0, await CountInitiatedAsync());
    }

    [Fact]
    public async Task A_user_who_never_chose_a_password_sets_the_first_one_with_the_code_alone()
    {
        if (!_infraReady) return;
        await ForgetPasswordAsync();
        Assert.False(await HasPasswordAsync());

        var init = Init(ConfirmationType.Email);
        init.CurrentPassword = null;
        await SendAsync(init);
        Assert.Equal(1, await CountInitiatedAsync());

        await SendAsync(new UpdateUserPasswordCommand { Id = _userId, Password = NewPassword, Code = FakeOtpService.ValidCode });
        Assert.True(await PasswordIsAsync(NewPassword));
        Assert.True(await HasPasswordAsync());

        // From here on it is an ordinary account: the password is asked for.
        await Assert.ThrowsAnyAsync<Exception>(() => SendAsync(init));
    }

    [Fact]
    public async Task Init_with_a_new_password_that_breaks_the_rules_is_rejected()
    {
        if (!_infraReady) return;

        var init = Init(ConfirmationType.Email);
        init.Password = "short";

        await Assert.ThrowsAnyAsync<Exception>(() => SendAsync(init));
        Assert.Equal(0, await CountInitiatedAsync());
    }

    [Fact]
    public async Task Init_to_an_unconfirmed_phone_is_rejected()
    {
        if (!_infraReady) return;

        await Assert.ThrowsAnyAsync<Exception>(() => SendAsync(Init(ConfirmationType.SMS)));
        Assert.Equal(0, await CountInitiatedAsync());
    }

    [Fact]
    public async Task Update_with_the_code_applies_the_new_password()
    {
        if (!_infraReady) return;

        await SendAsync(Init(ConfirmationType.Email));
        await SendAsync(new UpdateUserPasswordCommand { Id = _userId, Password = NewPassword, Code = FakeOtpService.ValidCode });

        Assert.True(await PasswordIsAsync(NewPassword));
        Assert.Equal(_userId.ToString(), _otp.LastVerified?.Subject);
        Assert.Equal(OtpPurpose.UpdatePassword, _otp.LastVerified?.Purpose);
    }

    [Fact]
    public async Task Update_with_a_wrong_code_keeps_the_old_password()
    {
        if (!_infraReady) return;

        await SendAsync(Init(ConfirmationType.Email));
        await Assert.ThrowsAnyAsync<Exception>(() =>
            SendAsync(new UpdateUserPasswordCommand { Id = _userId, Password = NewPassword, Code = "000000" }));

        Assert.True(await PasswordIsAsync(CurrentPassword));
    }

    private UpdateUserPasswordInitCommand Init(ConfirmationType confirmationType) => new()
    {
        Id = _userId,
        CurrentPassword = CurrentPassword,
        Password = NewPassword,
        ConfirmationType = confirmationType,
    };

    private async Task ForgetPasswordAsync()
    {
        using var scope = _factory.Services.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var user = await context.Set<User>().SingleAsync(u => u.Id == _userId);
        var (hash, salt) = PasswordHasher.Hash(Guid.NewGuid().ToString());
        user.SetUnknownPassword(hash, salt);
        await context.SaveChangesAsync();
    }

    private async Task<bool> HasPasswordAsync()
    {
        using var scope = _factory.Services.CreateScope();
        var details = await scope.ServiceProvider.GetRequiredService<IMediator>().Send(new GetUserDetailsQuery { Id = _userId });
        return details.HasPassword;
    }

    private async Task SendAsync(IRequest request)
    {
        using var scope = _factory.Services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<IMediator>().Send(request);
    }

    private async Task<int> CountInitiatedAsync()
    {
        using var scope = _factory.Services.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        return await context.Set<OutboxMessage>()
            .CountAsync(m => m.UserId == _userId && m.EventType.Contains(InitiatedMarker));
    }

    private async Task<bool> PasswordIsAsync(string password)
    {
        using var scope = _factory.Services.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var user = await context.Set<User>().AsNoTracking().IgnoreQueryFilters().SingleAsync(u => u.Id == _userId);
        return PasswordHasher.Verify(password, user.PasswordHash, user.PasswordSalt);
    }
}

/// <summary>Stands in for the OTP API: accepts <see cref="ValidCode"/>, rejects anything else.</summary>
internal sealed class FakeOtpService : IOTPService
{
    public const string ValidCode = "123456";

    public VerifyOTPDto? LastVerified { get; private set; }

    public Task VerifyOTP(VerifyOTPDto request, CancellationToken cancellationToken)
    {
        LastVerified = request;
        return request.Code == ValidCode
            ? Task.CompletedTask
            : throw new GM.Exceptions.ValidationException("OTP verification failed");
    }
}
