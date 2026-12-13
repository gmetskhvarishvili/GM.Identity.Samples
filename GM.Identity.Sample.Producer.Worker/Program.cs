using System.Linq;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using System;
using GM.EntityFramework.Domain.Common;
using GM.EntityFramework.Persistence.Infrastructure;
using GM.Identity.Sample.Infrastructure;
using GM.Identity.Sample.Persistence;
using GM.Identity.Sample.Persistence.Context;
using Microsoft.EntityFrameworkCore;

var builder = Host.CreateApplicationBuilder(args);

// No request and no caller here: the worker relays the outbox and runs migrations/seeding as the system, so the
// ApplicationDbContext's actor (tenant filter, audit stamps) is the "nobody" actor.
builder.Services.AddSingleton<ICurrentActor>(NullCurrentActor.Instance);

builder.Services.AddProducerWorkerInfrastructure(builder.Configuration);
builder.Services.AddPersistence(builder.Configuration, runOutboxRelay: true);

var app = builder.Build();

using (var scope = app.Services.CreateScope())
{
    try
    {
        var context = scope.ServiceProvider.GetService<ApplicationDbContext>();
        if (context != null)
        {
            if ((await context.Database.GetPendingMigrationsAsync()).Any())
                await context.Database.MigrateAsync();

            var logger = scope.ServiceProvider.GetService<ILogger<ApplicationDbContextSeed>>();
            if (logger != null)
                new ApplicationDbContextSeed().SeedAsync(context, logger).Wait();
        }
    }
    catch (Exception ex)
    {
        var logger = app.Services.GetRequiredService<ILogger<Program>>();
        logger.LogError(ex, "An error occurred while migrating or initializing the database.");
    }
}

await app.RunAsync();
