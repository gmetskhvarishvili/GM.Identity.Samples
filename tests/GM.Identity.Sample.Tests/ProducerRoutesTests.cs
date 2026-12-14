using GM.Identity.Sample.Application.Events.Users;
using GM.Messaging.Domain.Events;
using Xunit;

using System;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.Json;

namespace GM.Identity.Sample.Tests;

/// <summary>
/// Every integration event the identity service writes to its outbox needs a route in the producer worker's
/// ProducerTopology:Routes. Without one the relay can't publish it: the outbox row is retried and then dead-lettered,
/// so the event (a 2FA code, a security alert, a password reset) silently never leaves the service.
/// </summary>
public sealed class ProducerRoutesTests
{
    [Fact]
    public void Every_integration_event_has_a_producer_route()
    {
        var events = typeof(TwoFactorChallengeIssuedIntegrationEvent).Assembly.GetTypes()
            .Where(t => t is { IsClass: true, IsAbstract: false } && typeof(IntegrationEvent).IsAssignableFrom(t))
            .Select(t => t.FullName!)
            .ToList();
        Assert.NotEmpty(events);

        using var settings = JsonDocument.Parse(File.ReadAllText(
            Path.Combine(RepositoryRoot(), "GM.Identity.Sample.Producer.Worker", "appsettings.json")));
        var routed = settings.RootElement.GetProperty("ProducerTopology").GetProperty("Routes").EnumerateArray()
            .Select(r => r.GetProperty("MessageType").GetString()!.Split(',')[0].Trim())
            .ToHashSet(StringComparer.Ordinal);

        Assert.All(events, e => Assert.Contains(e, routed)); // a failure names the event that has no route
    }

    // From this source file's path (recorded at compile time), so it works wherever the tests are built to.
    private static string RepositoryRoot([CallerFilePath] string thisFile = "")
    {
        for (var dir = new DirectoryInfo(Path.GetDirectoryName(thisFile)!); dir is not null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "GM.Identity.Samples.slnx")))
                return dir.FullName;
        throw new InvalidOperationException("Could not find the repository root (GM.Identity.Samples.slnx).");
    }
}
