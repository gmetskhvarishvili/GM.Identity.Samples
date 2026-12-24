using GM.Exceptions;
using GM.Identity.Sample.Application.ConsentDocuments.Commands.AddConsentDocumentVersion;
using GM.Identity.Sample.Application.ConsentDocuments.Commands.CreateConsentDocument;
using GM.Identity.Sample.Application.ConsentDocuments.Queries.GetConsentDocumentsList;
using GM.Identity.Sample.Application.Users.Commands.RecordUserConsent;
using GM.Identity.Sample.Application.Users.Queries.GetPendingConsents;
using GM.Identity.Sample.Domain.BoundedContext.ComplianceBoundedContext.ConsentDocumentAggregate;
using GM.Identity.Sample.Domain.BoundedContext.IdentityBoundedContext.UserAggregate;
using GM.Identity.Sample.Domain.BoundedContext.ComplianceBoundedContext.UserConsentAggregate;
using GM.Identity.Sample.Persistence.Context;
using GM.Mediator.Contracts;
using GM.Testing.AspNetCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

using System;
using System.Linq;
using System.Net;
using System.Net.Http.Json;
using System.Threading.Tasks;

namespace GM.Identity.Sample.Tests;

/// <summary>
/// End-to-end proof of the consent-document registry: a mandatory document is reported as pending for a user who
/// has not accepted its current version; accepting it clears the pending state; and bumping the document version
/// makes the prior acceptance outstanding again. Requires Postgres + Redis; no-ops if unavailable.
/// </summary>
public sealed class ConsentDocumentsEndToEndTests : IAsyncLifetime
{
    private readonly GmWebApplicationFactory<Program> _factory = new();
    private readonly string _userName = $"consent-{Guid.NewGuid():N}";
    private readonly string _consentType = $"ToS-{Guid.NewGuid():N}";
    private Guid _userId;
    private bool _infraReady;

    public async Task InitializeAsync()
    {
        try
        {
            using (var scope = _factory.Services.CreateScope())
            {
                var context = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
                var user = User.Create(_userName, $"{_userName}@test.local", null);
                var (hash, salt) = PasswordHasher.Hash("Consent123!"); // password_hash is required
                user.UpdatePassword(hash, salt);
                await context.Set<User>().AddAsync(user);
                await context.SaveChangesAsync();
                _userId = user.Id;
            }

            using (var scope = _factory.Services.CreateScope())
            {
                var mediator = scope.ServiceProvider.GetRequiredService<IMediator>();
                await mediator.Send(new CreateConsentDocumentCommand
                {
                    ConsentType = _consentType,
                    Title = "Terms of Service",
                    Content = "body",
                    Version = "v1",
                    IsMandatory = true,
                });
            }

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
                await context.Set<UserConsent>().IgnoreQueryFilters().Where(x => x.UserId == _userId).ExecuteDeleteAsync();
                await context.Set<ConsentDocument>().IgnoreQueryFilters()
                    .Where(x => x.ConsentType == _consentType).ExecuteDeleteAsync();
                await context.Set<User>().IgnoreQueryFilters().Where(u => u.Id == _userId).ExecuteDeleteAsync();
            }
            catch { /* best-effort cleanup */ }
        }
        await _factory.DisposeAsync();
    }

    [Fact]
    public async Task Mandatory_consent_is_pending_until_accepted_and_reopens_on_new_version()
    {
        if (!_infraReady) return;

        // The mandatory v1 document is outstanding for the user.
        var item = Assert.Single(await PendingAsync(), p => p.ConsentType == _consentType);
        Assert.Equal("v1", item.Version);

        // Accepting the current version clears it.
        await AcceptAsync("v1");
        Assert.DoesNotContain(await PendingAsync(), p => p.ConsentType == _consentType);

        // Publishing a new version makes the prior acceptance outstanding again.
        using (var scope = _factory.Services.CreateScope())
        {
            var mediator = scope.ServiceProvider.GetRequiredService<IMediator>();
            await mediator.Send(new AddConsentDocumentVersionCommand
            {
                ConsentType = _consentType,
                Title = "Terms of Service",
                Content = "body v2",
                Version = "v2",
                IsMandatory = true,
            });
        }

        var reopened = Assert.Single(await PendingAsync(), p => p.ConsentType == _consentType);
        Assert.Equal("v2", reopened.Version);

        // Accepting the new version clears it again.
        await AcceptAsync("v2");
        Assert.DoesNotContain(await PendingAsync(), p => p.ConsentType == _consentType);
    }

    [Fact]
    public async Task Creating_a_new_version_of_an_existing_type_supersedes_the_current_one()
    {
        if (!_infraReady) return;

        await CreateAsync("v2");

        using (var scope = _factory.Services.CreateScope())
        {
            var context = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var versions = await context.Set<ConsentDocument>().IgnoreQueryFilters()
                .Where(x => x.ConsentType == _consentType).ToListAsync();
            Assert.False(versions.Single(x => x.Version == "v1").IsCurrent);
            Assert.True(versions.Single(x => x.Version == "v2").IsCurrent);
        }

        var pending = Assert.Single(await PendingAsync(), p => p.ConsentType == _consentType);
        Assert.Equal("v2", pending.Version);
    }

    [Fact]
    public async Task The_list_filters_by_title_version_and_content()
    {
        if (!_infraReady) return;

        var marker = Guid.NewGuid().ToString("N");
        using (var scope = _factory.Services.CreateScope())
        {
            await scope.ServiceProvider.GetRequiredService<IMediator>().Send(new CreateConsentDocumentCommand
            {
                ConsentType = _consentType,
                Title = $"Privacy Notice {marker}",
                Content = $"We keep your data safe ({marker}).",
                Version = "v1.0",
                IsMandatory = false,
            });
        }

        // The seeded "Terms of Service" v1 shares the type; each filter must pick out only the new document.
        Assert.Equal(["v1.0"], await VersionsAsync(q => q.Title = $"privacy NOTICE {marker}")); // contains, any case
        Assert.Equal(["v1.0"], await VersionsAsync(q => q.Content = marker.ToUpperInvariant()));
        Assert.Equal(["v1.0"], await VersionsAsync(q => q.Version = "V1.0"));                    // exact, any case
        Assert.Empty(await VersionsAsync(q => q.Version = "1.0"));                                // not a partial match
        Assert.Equal(["v1", "v1.0"], (await VersionsAsync(_ => { })).OrderBy(v => v, StringComparer.Ordinal));
    }

    private async Task<string[]> VersionsAsync(Action<GetConsentDocumentsListQuery> filter)
    {
        var query = new GetConsentDocumentsListQuery { ConsentType = _consentType, PageSize = 50 };
        filter(query);
        using var scope = _factory.Services.CreateScope();
        var page = await scope.ServiceProvider.GetRequiredService<IMediator>().Send(query);
        return page.Items.Select(d => d.Version ?? string.Empty).ToArray();
    }

    [Fact]
    public async Task Anyone_can_read_the_current_version_and_only_that_one()
    {
        if (!_infraReady) return;

        await CreateAsync("v2");
        var client = _factory.CreateClient(); // no token

        var document = await client.GetFromJsonAsync<System.Text.Json.JsonElement>($"/api/v1/ConsentDocuments/Current/{_consentType}");
        Assert.Equal("v2", document.GetProperty("version").GetString());
        Assert.Equal("body v2", document.GetProperty("content").GetString());

        var unknown = await client.GetAsync($"/api/v1/ConsentDocuments/Current/{Guid.NewGuid():N}");
        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
        var list = await client.GetAsync("/api/v1/ConsentDocuments");
        Assert.Equal(HttpStatusCode.Unauthorized, list.StatusCode);
    }

    [Fact]
    public async Task The_seeded_cancellation_policy_is_readable_but_never_has_to_be_accepted()
    {
        if (!_infraReady) return;

        var response = await _factory.CreateClient().GetAsync("/api/v1/ConsentDocuments/Current/CancellationPolicy");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.DoesNotContain(await PendingAsync(), p => p.ConsentType == "CancellationPolicy");
    }

    [Fact]
    public async Task Creating_an_existing_version_again_is_rejected()
    {
        if (!_infraReady) return;

        await Assert.ThrowsAsync<AlreadyExistsException>(() => CreateAsync("v1"));
    }

    private async Task CreateAsync(string version)
    {
        using var scope = _factory.Services.CreateScope();
        var mediator = scope.ServiceProvider.GetRequiredService<IMediator>();
        await mediator.Send(new CreateConsentDocumentCommand
        {
            ConsentType = _consentType,
            Title = "Terms of Service",
            Content = $"body {version}",
            Version = version,
            IsMandatory = true,
        });
    }

    private async Task AcceptAsync(string version)
    {
        using var scope = _factory.Services.CreateScope();
        var mediator = scope.ServiceProvider.GetRequiredService<IMediator>();
        await mediator.Send(new RecordUserConsentCommand
        {
            UserId = _userId,
            ConsentType = _consentType,
            DocumentVersion = version,
        });
    }

    private async Task<System.Collections.Generic.IReadOnlyList<PendingConsentDto>> PendingAsync()
    {
        using var scope = _factory.Services.CreateScope();
        var mediator = scope.ServiceProvider.GetRequiredService<IMediator>();
        return await mediator.Send(new GetPendingConsentsQuery { UserId = _userId });
    }
}
