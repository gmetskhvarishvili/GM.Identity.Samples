using System.Net.Http;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Builder;
using System;
using GM.Caching.Redis;
using GM.DistributedLock.Redis;
using GM.Gateway;
using GM.HealthChecks;
using GM.HealthChecks.Caching;
using GM.HealthChecks.DistributedLock;
using GM.Identity.Sample.Gateway.API;
using GM.Identity.Authorization;
using GM.RateLimiting.Http;
using GM.RateLimiting.Redis;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Yarp.ReverseProxy.Transforms;

var builder = WebApplication.CreateBuilder(args);

// Kestrel:Limits from appsettings.json (the 60 MB request body cap for file uploads); the builder doesn't bind them.
builder.Services.Configure<KestrelServerOptions>(builder.Configuration.GetSection("Kestrel"));

// ---------------------------------------------------------------------------------------------
// Backing store: Redis-backed cache + distributed lock, plus the lock-free atomic Redis rate-limit
// store so edge limits are enforced consistently across every gateway instance.
// ---------------------------------------------------------------------------------------------
var redisConnection = builder.Configuration.GetConnectionString("Redis")
    ?? throw new InvalidOperationException("ConnectionStrings:Redis is required (set ConnectionStrings:Redis or env ConnectionStrings__Redis).");

builder.Services.AddGMRedisCaching(options =>
{
    options.ConnectionString = redisConnection;
    options.KeyPrefix = "identity-gw:";
});
builder.Services.AddGMRedisDistributedLock(options => options.ConnectionString = redisConnection);
builder.Services.AddGMRedisRateLimitStore(redisConnection);

// ---------------------------------------------------------------------------------------------
// YARP reverse proxy + GM edge rate limiting, both loaded from configuration (see appsettings.json).
// Routes opt into a rate-limit policy and an authorization policy through their Metadata â€” no code
// per route.
// ---------------------------------------------------------------------------------------------
builder.Services.AddGMGateway(
        builder.Configuration,
        configureHttp: options => options.DefaultPartition = RateLimitPartition.Ip)
    // Inject the caller's identity from the validated token into trusted X-* headers the backend reads
    // (client-supplied copies are stripped first so they cannot be spoofed).
    .AddGMActorForwarding()
    // "Current user" routes: /me, /me/sessions, /me/permissions and /me/preferences go to the backend's ordinary users/{id}
    // endpoints with {id} taken from the validated token (the same user forwarded as X-User-Id), never from the
    // caller. The backend lets a user act on their own id without an admin permission, so a caller can only
    // ever reach their own info/sessions/permissions.
    .AddTransforms(context =>
    {
        var backendPath = context.Route.RouteId switch
        {
            "me" => "/api/v1.0/users/{userId}",
            "me-sessions" => "/api/v1.0/users/{userId}/Sessions",
            "me-permissions" => "/api/v1.0/users/{userId}/Permissions",
            "me-preferences" => "/api/v1.0/users/{userId}/Preferences",
            _ => null,
        };
        if (backendPath is null) return;

        context.AddRequestTransform(transformContext =>
        {
            var user = transformContext.HttpContext.User;
            var userId = user.FindFirst("sub")?.Value ?? user.FindFirst(ClaimTypes.NameIdentifier)?.Value;
            if (!Guid.TryParse(userId, out var id))
            {
                transformContext.HttpContext.Response.StatusCode = StatusCodes.Status401Unauthorized;
                return ValueTask.CompletedTask;
            }

            transformContext.Path = backendPath.Replace("{userId}", id.ToString("D"), StringComparison.Ordinal);
            return ValueTask.CompletedTask;
        });
    });

// ---------------------------------------------------------------------------------------------
// Edge authentication: validate the opaque bearer token against the Redis session store and populate
// the principal (NameIdentifier=userId, session_id). AddGMActorForwarding above then turns those claims
// into the trusted X-User-Id / X-Session-Id headers for the backend, and AuthorizationPolicy="default"
// routes (/me, /me/sessions) get an authenticated user. Anonymous routes (/connect, create-user) carry
// no token and pass through untouched.
// ---------------------------------------------------------------------------------------------
builder.Services.AddAuthentication(OpaqueTokenAuthenticationHandler.SchemeName)
    .AddScheme<AuthenticationSchemeOptions, OpaqueTokenAuthenticationHandler>(
        OpaqueTokenAuthenticationHandler.SchemeName, configureOptions: null);

// ---------------------------------------------------------------------------------------------
// Authorization: routes opt into the built-in "default" policy (an authenticated user) via their
// Metadata (AuthorizationPolicy). Authentication is the opaque-token handler above; there are no
// custom edge policies — permission/scope enforcement lives on the backend API.
// ---------------------------------------------------------------------------------------------
builder.Services.AddAuthorization();

// ---------------------------------------------------------------------------------------------
// CORS: browser front ends on another origin (Cors:AllowedOrigins) may call the gateway. Tokens travel
// in the Authorization header, not cookies, so credentials stay disallowed.
// ---------------------------------------------------------------------------------------------
var allowedOrigins = builder.Configuration.GetSection("Cors:AllowedOrigins").Get<string[]>() ?? [];
builder.Services.AddCors(options => options.AddDefaultPolicy(policy => policy
    .WithOrigins(allowedOrigins)
    .AllowAnyHeader()
    .AllowAnyMethod()));

// ---------------------------------------------------------------------------------------------
// Health: liveness self-check + Redis cache and distributed-lock readiness.
// ---------------------------------------------------------------------------------------------
builder.Services.AddGMHealthChecks()
    .AddGMCacheCheck()
    .AddGMDistributedLockCheck();

// HTTP client used to fetch the backend's OpenAPI document for the gateway's Swagger. Dev-only cert
// bypass, matching the reverse-proxy cluster.
builder.Services.AddHttpClient("identity-docs")
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler
    {
        ServerCertificateCustomValidationCallback = HttpClientHandler.DangerousAcceptAnyServerCertificateValidator,
    });

var app = builder.Build();

// An auth handler that reads a form POST body (e.g. to extract access_token) would consume the request
// body before YARP can forward it (leaving the proxy with 0 bytes vs the promised Content-Length).
// Buffer URL-encoded form POSTs so the body can be re-read, and rewind it before the proxy runs. Multipart file
// uploads are left alone: they stream through to the files API instead of being buffered here.
app.Use(async (context, next) =>
{
    if (HttpMethods.IsPost(context.Request.Method)
        && context.Request.ContentType?.StartsWith("application/x-www-form-urlencoded", StringComparison.OrdinalIgnoreCase) == true)
        context.Request.EnableBuffering();

    await next();
});

app.UseRouting();

// Before authentication: a preflight (OPTIONS) carries no token and must be answered here, not rejected
// by a route's authorization policy.
app.UseCors();

// Swagger UI at the root URL (no /swagger prefix), rendering the Identity API's OpenAPI document
// proxied through the gateway (see the "identity-docs" route). Served anonymously, before auth;
// "Try it out" calls go back through the gateway origin, so edge auth + rate limiting apply.
app.UseSwaggerUI(options =>
{
    options.SwaggerEndpoint("/api-docs/identity/v1.json", "Identity API v1");
    options.RoutePrefix = string.Empty;
    options.DocumentTitle = "GM Identity Gateway";
});

app.UseAuthentication();
app.UseAuthorization();

// Rewind the (buffered) body the auth pipeline may have consumed, so the proxy forwards it intact.
app.Use(async (context, next) =>
{
    if (context.Request.Body.CanSeek)
        context.Request.Body.Position = 0;

    await next();
});

// The gateway's filtered OpenAPI document (served to the root Swagger UI).
app.MapGatewayOpenApiDoc();

// /health/live, /health/ready, /health/startup.
app.MapGMHealthChecks();

// /connect/authz/* is the Identity API's internal decision service for resource servers (they call the API
// directly, passing the user/client id). It must not be reachable through the gateway, where anyone could ask
// about any user; front ends read their own permissions from /me/permissions. A literal path beats the
// /connect/{**catch-all} proxy route, so this answers first.
app.Map("/connect/authz/{**rest}", () => Results.NotFound());

// Reverse proxy pipeline: per-route rate limiting enforced at the edge before forwarding.
app.MapGMGateway();

await app.RunAsync();
