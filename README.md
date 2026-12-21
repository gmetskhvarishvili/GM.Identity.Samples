<p align="center">
  <img src="icon.png" alt="GM.Identity Samples" width="140" height="140" />
</p>

# GM.Identity Samples

[![CI](https://github.com/gmetskhvarishvili/GM.Identity.Samples/actions/workflows/ci.yml/badge.svg)](https://github.com/gmetskhvarishvili/GM.Identity.Samples/actions/workflows/ci.yml)
[![License: MIT](https://img.shields.io/badge/License-MIT-blue.svg)](LICENSE)

A layered **DDD + CQRS** identity & access-management sample built on the **GM.\*** ecosystem: an
identity server behind a **YARP** API gateway, with **opaque bearer tokens**, **Redis-backed sessions
and RBAC**, and per-action **permission** checks. Targets **.NET 10**, **PostgreSQL** and **Redis**.

It assembles real building blocks from
**[GM.Identity](https://www.nuget.org/packages/GM.Identity)** (PBKDF2 hashing, opaque tokens, claims),
**[GM.API](https://www.nuget.org/packages/GM.API)** (Web API startup, versioning, Swagger, idempotency,
health, current-actor, secrets),
**[GM.Gateway](https://www.nuget.org/packages/GM.Gateway)** (YARP edge + rate limiting + actor forwarding),
**[GM.Mediator](https://www.nuget.org/packages/GM.Mediator)** (CQRS dispatch),
**[GM.EntityFramework](https://www.nuget.org/packages/GM.EntityFramework)** (repository / unit of work /
domain-event store / actor auditing),
**[GM.Caching](https://www.nuget.org/packages/GM.Caching)** + **[GM.DistributedLock](https://www.nuget.org/packages/GM.DistributedLock)** (Redis),
**[GM.RateLimiting](https://www.nuget.org/packages/GM.RateLimiting)**, **[GM.Idempotency](https://www.nuget.org/packages/GM.Idempotency)**,
**[GM.HealthChecks](https://www.nuget.org/packages/GM.HealthChecks)**, **[GM.Secrets](https://www.nuget.org/packages/GM.Secrets)**,
**[GM.Scheduling](https://www.nuget.org/packages/GM.Scheduling)** (reconciliation jobs) and
**[GM.Messaging](https://www.nuget.org/packages/GM.Messaging)** (Wolverine outbox).

## Authentication & authorization flow

Tokens are **opaque** (random strings; only their hash is stored). A session is written to Redis at
login, the **gateway** validates the bearer token against that store and forwards the caller's identity
as trusted headers, and the **API** enforces per-action permissions from a Redis RBAC projection — no
database round-trip on the hot path.

```mermaid
sequenceDiagram
    participant C as Client
    participant G as Gateway.API (YARP)
    participant A as Identity API
    participant R as Redis
    participant D as PostgreSQL

    C->>G: POST /connect/token (username/password)
    G->>A: proxy /connect/token
    A->>D: verify credentials, create UserSession
    A->>R: session:{hash(token)} = {userId, sessionId, ...}
    A-->>C: { access_token (opaque), expiresAt }

    C->>G: GET /api/v1/Permissions  (Authorization: Bearer <token>)
    G->>R: lookup session:{hash(token)}
    R-->>G: { userId, sessionId }
    G->>A: proxy + X-User-Id / X-Session-Id (client copies stripped)
    A->>R: HasPermission(userId, "GetPermissionsList")?<br/>userRoles → rolePermissions (any role grants)
    R-->>A: allow / deny
    A-->>C: 200 (allowed) · 403 (missing) · 401 (no identity)
```

- **Opaque tokens & sessions** — `TokenGenerator.Generate()` issues the token; only `TokenGenerator.Hash(token)`
  is persisted (as `UserSession.TokenHash`) and used as the Redis session key. Sessions carry a TTL and are
  removed on revoke; a background job reconciles them from the DB.
- **Gateway validation** — a custom `Bearer` authentication handler looks the token up in Redis and builds
  the principal; `GM.Gateway`'s actor forwarding injects `X-User-Id` / `X-Session-Id` (stripping any
  client-supplied copies, anti-spoof). The API trusts these because it is only reachable through the gateway.
- **RBAC in Redis** — `userId → {roleId}` and `roleId → {permissionId}` are Redis SETs. A user is granted a
  permission when **any** of their roles holds it. Write-through on assignment + a reconciliation job keep it
  in sync with PostgreSQL (the source of truth).
- **`[HasPermission(nameof(Action))]`** gates each management action; the permission name equals the action
  name and is resolved to its id via Redis. There are no separate "me" endpoints: per-user actions marked
  `SelfRouteKey = "id"` let a user act on their own `users/{id}` without the permission, through a client granted
  only `manage:own-account`. The gateways expose them as `/me`, `/me/sessions`, `/me/permissions` and `/me/preferences`, filling
  `{id}` from the token, never the request. A front end caches `/me/permissions` and checks it locally to show or hide
  actions; the API still enforces every permission.
- **User preferences** — language (`ka`, `ru`, `en`; default `ka`) and theme (`system`, `light`, `dark`; default
  `system`) live in their own `user_preferences` table, apart from credentials, and are **not** in the access token.
  `GET /me/preferences` returns the defaults until the user changes something; `PATCH /me/preferences` takes only
  the fields that change and returns all of them. A real language change publishes `UserLanguageChanged`
  (`user.language.changed`); theme changes publish nothing. Clients cache the values, apply a change locally at once
  and sync it in the background, and re-read `/me/preferences` after every sign-in (overwriting the local copy).
  Supported languages come from `Localization` (see [configuration](docs/configuration.md)).
- **`/connect/authz/permission` and `/connect/authz/scope`** are the Identity API's decision service for resource
  servers (the Service API asks "may user X do Y?" by id). The gateways do not expose them.
- **`[RequiresScope("operation")]`** enforces the OAuth *client* dimension, orthogonally to RBAC: a call is
  allowed only when one of the calling client's granted scopes covers the required operation
  (`Client → Scope → Operation`). It reads the client from the token-derived `X-Client-Id` and checks a
  second Redis projection (`clientId → {scopeId}`, `scopeId → {operationId}`), write-through on
  client-scope / scope-operation changes and reconciled by a background job — the mirror image of the RBAC
  cache. Every management endpoint across all controllers is gated: `read:identity` on reads,
  `manage:identity` on writes. An endpoint carrying both attributes needs the acting **user** to hold the
  permission **and** the calling **client** to be granted the scope; the seeder grants the sample client
  both scopes.
- **Multi-tenancy** is enforced by a global EF query filter on every tenant-owned aggregate (users, roles,
  permissions, clients, scopes, operations) keyed on the ambient `ICurrentActor.TenantId`, so a caller only
  ever sees its own tenant's rows (writes are stamped automatically). The tenant is **token-resolved**: login
  pins the Redis session to the user's (or client's) own tenant, and the gateway turns that into the trusted
  `tenant_id` claim it forwards as `X-Tenant-Id` (stripping any client copy). A tenant-bound caller never
  sends `X-Tenant-Id` — sending a different tenant gets **403**; only a global user (`null` tenant, like the
  seeded admin) may pick a tenant with `X-Tenant-Id` (hidden from the gateways' Swagger). Authentication is cross-tenant (login
  and the reconcile jobs bypass the filter). The RBAC and scope Redis projections are id-keyed and therefore
  tenant-agnostic, which is why the tenant must come from the token rather than the caller.
- **Two-factor step-up** — a user enrolled in any two-factor method (enrolled the same child-collection way
  roles are, at user creation) cannot complete a password grant: the response is a challenge
  (`twoFactorRequired: true` naming the enrolled methods). The user picks where the one-time code goes —
  Email, SMS or WhatsApp, the seeded methods 1–3 — with `POST /connect/two-factor/send`, and it is dispatched
  via the outbox like contact confirmation (with only one delivery method and no authenticator app, the
  password grant sends it right away). The caller then completes login with `grant_type=two_factor` + the `code`,
  which re-verifies the password, validates the code, and issues the session. Code generation and delivery
  are handled out-of-process by the companion **GM.OTP** sample (it consumes the `user.twofactor.challenge`
  event and backs the OTP verify API), keeping OTP mechanics outside the identity server. External
  (Google/Facebook) logins issue the same rotating access + refresh tokens as the password grant.

## Architecture

```
GM.Identity.Sample.Domain/            # DDD aggregates & bounded contexts (Identity/AccessControl/Authorization/Messaging)
GM.Identity.Sample.Application/        # CQRS commands + queries (GM.Mediator handlers), permission/session cache contracts
GM.Identity.Sample.Common/            # shared resources & localized exceptions (GM.Exceptions)
GM.Identity.Sample.Infrastructure/    # OAuth/OTP, Redis permission & session caches, reconciliation jobs (GM.Scheduling), health
GM.Identity.Sample.Persistence/       # ApplicationDbContext, EF configs, migrations, RBAC/admin seeding
GM.Identity.Sample.API/               # identity server: controllers, [HasPermission], composition root
GM.Identity.Sample.Gateway.API/       # public YARP gateway: opaque-token auth, /connect, create-user, /me, file upload/download
GM.Identity.Sample.Admin.Gateway.API/ # admin YARP gateway: all routes, file upload/download
GM.Identity.Sample.Producer.Worker/   # outbox relay to RabbitMQ (AddPersistence(..., runOutboxRelay: true))
tests/GM.Identity.Sample.Tests/       # xUnit + GM.Testing (domain guards + WAF end-to-end RBAC)
```

Dependencies flow inward: Domain has no infrastructure dependencies; Application depends on Domain;
Persistence and Infrastructure implement outward concerns; the APIs are the composition roots.
`ImplicitUsings` is disabled solution-wide — every file carries explicit `using` directives.

GM.Messaging (6.0) is registered in one call, `services.AddGMOutbox<OutboxMessage, ApplicationDbContext>(configuration,
relay: ...)` in `AddPersistence`: outbox administration, erasure events, the save interceptors on `ApplicationDbContext`
and the `[SensitiveData]` key ring from `Messaging:SensitiveData`. The outbox relay runs only in the Producer.Worker,
which calls `AddPersistence(configuration, runOutboxRelay: true)` (plus `AddGMMessaging(configuration)` for RabbitMQ).
The API calls `AddPersistence` without the flag, so publishing stays in one host; it gets the outbox wake-up instead,
which tells the relay over RabbitMQ that a save added events so it publishes at once (when RabbitMQ isn't reachable the
relay just polls). (Since GM.Messaging 2.0 the relay leases each message before publishing it, so running it in several
processes would also be safe.) The sample's `OutboxMessage` derives from `GMOutboxMessage` and is built with
`OutboxMessage.Create(evt)` (the event's `UserId` is the message's user). The `outbox_messages` table
lives in the shared `messaging` schema; the `UpgradeGMMessagingTo2` and `UpgradeGMMessagingTo3` migrations add the 2.0 and 3.0 columns.
GM.Messaging 4.0 needs no database change, but it declares each exchange with the alternate exchange
`gm.unrouted`, so messages with no queue bound for them are kept instead of dropped. RabbitMQ won't
redeclare an existing exchange with a new argument: on a broker that already has the sample's exchanges,
delete them once (the services recreate them when they start).
GM.Messaging 6.0's database and broker changes are on the consuming side (the inbox's `ordering_key` column and single
active consumer on sequential queues). This sample only publishes and maps no inbox, so it needs no migration for 6.0.

Personal data in events is encrypted (since GM.Messaging 4.4): `UserRegistered`'s email, username and phone
number, `TwoFactorChallengeIssued`'s destination, and the `Subject` of every user event (the username,
often an email address) are `[SensitiveData]`, so the outbox and RabbitMQ only hold ciphertext and consumers
get the plain values. The user id (`UserId`) stays readable. The key ring is
`Messaging:SensitiveData` (a sample key in appsettings; use a secret store in production). The OTP and
Notifications samples consume these events with the same key ring.

The API maps GM.Messaging's admin endpoints (`app.MapGMMessagingAdmin(...)` in its `Program.cs`, GM.Messaging.AspNetCore)
under `/admin/messaging`: the outbox backlog, dead letters, requeue and purge, plus endpoints for the other GM.Messaging
parts the API registers. They're for administrators, so they require the `MessagingAdmin` policy: a bearer token this API issued (validated with GM.Identity's
opaque-token scheme, as at the gateways) whose user holds the `MessagingAdmin` permission through a role. The permission is
seeded with the `[HasPermission]` ones and granted to the Administrator role. Without a valid token a request gets 401;
without the permission, 403.

## Documentation

Deeper reference material lives in [`docs/`](docs):

- **[Sample flows & dependency diagrams](docs/sample-flows.md)** — every request path (password/2FA, OAuth/OIDC, passkeys, account lifecycle, sessions, RBAC admin, audit) as sequence diagrams, plus project/package/runtime dependency graphs, ER models, state machines, and a C4 (Structurizr) model across the Identity, OTP, and Notifications samples. A rendered [`sample-flows.html`](docs/sample-flows.html) is included.
- **[Security model & threat notes](docs/security.md)** — trust boundaries, how every credential/token is stored and verified, hardening (lockout, rate limiting, PKCE), and a production checklist of what is intentionally sample-grade.
- **[Architecture decision records](docs/architecture-decisions.md)** — the *why* behind the core patterns: clean architecture, GM.\* base-entity inheritance, event-driven cache projection, opaque hashed tokens, outbox/inbox + separate services, the two gateways, soft-delete, and multi-tenancy.
- **[Multi-tenancy & scope isolation](docs/tenancy.md)** — the `TenantId` model, cross-tenant authentication, the token-pinned tenant, and how visibility and scope hardening interact with it.
- **[Configuration reference](docs/configuration.md)** — every setting the Identity API, gateways, OTP, and Notifications services read, with defaults and override rules.
- **[Integration event catalog](docs/events.md)** — every event crossing a service boundary: payload, publisher, consumer, and the outbox/inbox delivery semantics.
- **[Extending the sample](docs/extending.md)** — how-to recipes: promote an entity onto a GM.\* base, add an RBAC endpoint, an OAuth grant, a 2FA method, a notification channel, or register a client.

## Requirements

- [Docker](https://docs.docker.com/get-docker/) — the whole stack (PostgreSQL, Redis, the Identity API and
  both gateways) runs in containers:
  ```bash
  docker compose up --build
  ```
  The service images restore the pinned GM.\* package versions from the repo-local
  [`./nuget-local`](nuget-local) feed (see [`NuGet.config`](NuGet.config)) plus nuget.org, so the build is
  self-contained — no host .NET SDK or machine-wide package feed required. On the host: API
  `http://localhost:7122`, gateway `http://localhost:7225`, admin gateway `http://localhost:7226` (each
  serves Swagger UI at its root).
- To run the services **on the host** instead (e.g. while developing), you need the [.NET 10
  SDK](https://dotnet.microsoft.com/download) and just the infrastructure containers:
  ```bash
  docker compose up -d postgres redis
  ```
  This starts PostgreSQL (`GMIdentitySample`, `postgres`/`123456`, port 5432) and Redis (6379), matching
  [`GM.Identity.Sample.API/appsettings.json`](GM.Identity.Sample.API/appsettings.json).

## Running

The quickest path is `docker compose up --build` (everything in containers — see Requirements). To run the
services on the host instead:

1. Start infrastructure: `docker compose up -d postgres redis`.
2. Run the identity server — it applies EF Core migrations and seeds RBAC (a permission per gated action,
   an `Administrator` role holding them all, an `admin` user, an OAuth client, and the `identity.read` /
   `identity.manage` scopes granted to it) on startup:
   ```bash
   dotnet run --project GM.Identity.Sample.API
   ```
3. Run the public gateway (validates tokens, forwards identity, exposes `/connect`, create-user and `/me`):
   ```bash
   dotnet run --project GM.Identity.Sample.Gateway.API
   ```
   Optionally run `GM.Identity.Sample.Admin.Gateway.API` for the full admin surface. Each service serves
   Swagger UI at its root URL.

### Signing in

The seeder creates an admin user and an OAuth client with known dev credentials:

| What | Value | Config override |
| --- | --- | --- |
| Admin user | `admin` / `Admin123!` | `Seed:AdminPassword` |
| Client id | `11111111-1111-1111-1111-111111111111` | `Seed:ClientId` |
| Client secret | `secret` | `Seed:ClientSecret` |

Override any of them via configuration/environment for anything beyond local dev (double underscore =
config nesting, e.g. `Seed__AdminPassword="<strong-password>"`).

`/connect/token` is form-encoded (OAuth style). Get a token from the gateway, then call gated endpoints:

```bash
# password grant → { access_token, expiresAt, refreshToken, refreshTokenExpiresAt }
curl -k -X POST https://localhost:7225/connect/token \
  -d grant_type=password -d username=admin@local -d password=Admin123! \
  -d client_id=11111111-1111-1111-1111-111111111111 -d client_secret=secret

curl -k https://localhost:7225/api/v1/Permissions -H 'Authorization: Bearer <access_token>'
curl -k https://localhost:7225/me                 -H 'Authorization: Bearer <access_token>'
curl -k https://localhost:7225/me/permissions     -H 'Authorization: Bearer <access_token>'
curl -k https://localhost:7225/me/preferences     -H 'Authorization: Bearer <access_token>'
curl -k -X PATCH https://localhost:7225/me/preferences -H 'Authorization: Bearer <access_token>' \
  -H 'Content-Type: application/json' -d '{"theme":"dark"}'

# refresh grant → rotates and returns a new access + refresh token (the old pair is revoked)
curl -k -X POST https://localhost:7225/connect/token \
  -d grant_type=refresh_token -d refresh_token=<refresh_token> \
  -d client_id=11111111-1111-1111-1111-111111111111 -d client_secret=secret
```

A [Bruno](https://www.usebruno.com/) collection in [`bruno/`](bruno) runs the same flow against the admin
gateway: open the folder in Bruno, select the `Local` environment (gateway address and login live in
`bruno/environments/Local.bru`) and run the collection — `Login` stores the
access token, then the `Clients` requests list clients, page by last key, fetch one client's details, and
check that a call without a token gets 401. The `Permissions` folder walks every permissions endpoint on a
throwaway permission (create, read, update, deactivate/activate, hide/unhide, delete, restore) and deletes it
again at the end.

If the user is enrolled in a 2FA method, the password grant returns `{ twoFactorRequired: true,
twoFactorAuthTypeIds: [...] }` instead of tokens. The ids are the user's methods (1 Email, 2 SMS,
3 WhatsApp); `twoFactorAuthenticatorApp` says an authenticator app can supply the code instead. Send the code
over the method the user picks (skip this when `twoFactorCodeSentVia` is set: the user had only one method, so
it was already sent):

```bash
curl -k -X POST https://localhost:7225/connect/two-factor/send \
  -d username=admin@local -d password=Admin123! -d two_factor_auth_type_id=3 \
  -d client_id=11111111-1111-1111-1111-111111111111 -d client_secret=secret
```

Then complete the login with the code:

```bash
curl -k -X POST https://localhost:7225/connect/token \
  -d grant_type=two_factor -d username=admin@local -d password=Admin123! -d code=<one-time-code> \
  -d client_id=11111111-1111-1111-1111-111111111111 -d client_secret=secret
```

### Files

Both gateways forward two routes to [GM.FileStorage.Samples](https://github.com/gmetskhvarishvili/GM.FileStorage.Samples)'
files API (`files-api`, `https://localhost:7140` by default), so signed-in users can keep files such as a profile
image:

| Route | Forwards to |
|---|---|
| `POST /api/{version}/files` (multipart `file`) | upload; returns the file's id |
| `GET /api/{version}/files/{id}/content` | download |

Both need a sign-in. The gateway replaces any `X-User-Id` / `X-Tenant-Id` the client sent with the signed-in user's,
so the files API records the upload under that user and tenant, and another tenant's file is a 404. Uploads stream
through without being buffered, up to 60 MB at the gateway (the files API allows 50 MB per file), and have their own
rate limit (`uploads`, 30 a minute). Run the files API alongside, or point
`ReverseProxy:Clusters:files-api:Destinations:primary:Address` at it. The uploaded file's id is what a user's
profile image file id refers to.

```bash
curl -k -H "Authorization: Bearer <access_token>" -F "file=@avatar.png" https://localhost:7225/api/v1/files
curl -k -H "Authorization: Bearer <access_token>" -o avatar.png https://localhost:7225/api/v1/files/<id>/content
```

The Bruno collection has both under **Files** in each gateway's folder.

### Tokens & login hardening

- **Short-lived access tokens** (default 15 min) + **rotating refresh tokens** (default 30 days,
  absolute — rotation does not extend the session). Presenting an already-rotated refresh token is
  treated as a compromise and **revokes all of that user's sessions**.
- **Account lockout** after repeated failed logins (default 5 attempts → 15-minute lockout), and
  `/connect` is **rate-limited** at the gateway (10 req/min per IP) to blunt brute force.
- All tunable via the `Auth` section (`AccessTokenMinutes`, `RefreshTokenDays`, `MaxFailedAccessAttempts`,
  `LockoutMinutes`) in [`appsettings.json`](GM.Identity.Sample.API/appsettings.json).

> **Note on credentials:** `appsettings.json` ships **placeholder** OAuth client IDs/secrets and a
> dev seed password so the sample is self-explanatory. Replace them (user secrets / environment
> variables) and never reuse them in a real deployment.

## Testing

```bash
dotnet test
```

Domain guard tests run anywhere. The end-to-end tests (GM.Testing `GmWebApplicationFactory`) cover
multi-role RBAC authorization and the auth flows — password login, refresh-token rotation with reuse
detection, and account lockout. They need PostgreSQL + Redis up (`docker compose up -d`) and otherwise
no-op.

Many tests seed roles, users and sessions straight into Redis with no database row. The scheduled
cache reconciliation jobs (`permission-cache-reconcile`, `scope-cache-reconcile`,
`session-cache-reconcile`) would prune those entries as orphans, so the test assembly turns them off
for every test host by setting `Authorization:CacheReconciliation:Enabled` to `false` (see
`tests/GM.Identity.Sample.Tests/TestEnvironment.cs`). Tests that exercise the jobs turn the switch
back on with `WithConfig(CacheReconciliation.EnabledKey, "true")`.

The switch is ordinary configuration (default `true`), so it can also turn reconciliation off in any
environment, for example while investigating cache drift:

```json
{ "Authorization": { "CacheReconciliation": { "Enabled": false } } }
```

## License

MIT — see [LICENSE](LICENSE).
