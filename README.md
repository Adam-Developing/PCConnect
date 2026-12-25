# PCConnect

Change your computer's state from your phone, and set reminders you will actually see — because
they appear on the screen you are sitting in front of.

Screenshots: <https://pcconnect.adamdeveloping.co.uk/screenshots> ·
Downloads: <https://pcconnect.adamdeveloping.co.uk/download>

---

## Version 2

PCConnect v2 is a rebuild of the whole system: one API, one database, one realtime channel, and
clients that no longer poll. The architecture, the reasoning and every decision that changed
along the way are in [`docs/architecture/`](docs/architecture/README.md); this file is how to run
it.

What is materially different from v1:

- **Passwords are Argon2id**, not client-side SHA-256 with no salt. Legacy hashes are upgraded on
  the owner's next successful sign-in, so nobody has to be told to reset anything.
- **Passkeys** (WebAuthn) as a first-class credential, not a second factor bolted on.
- **A PC joins an account when you sign in on that PC.** Its local agent receives a dedicated
  device credential; there is no code to copy into the phone.
- **Commands expire.** Every command carries a TTL, an audit trail and a real outcome, so "the
  shutdown I sent this morning" cannot fire tonight and "Success" cannot mean "a row was written".
- **Shutting down, restarting, signing out and hibernating need a fresh confirmation** — a
  password or a passkey, seconds old, single use.
- **Reminders are encrypted with a key that is not the API key**, envelope-wrapped with AES-256-GCM
  under a key encryption key that is not in the database.
- **Push, not polling.** SignalR carries commands; polling is the fallback when the socket is
  unhealthy, and a client that reconnects re-reads what it missed.
- **The installed v1 clients keep working** while all of that is true, through a compatibility
  shim that speaks the old wire format and counts every request so the shutoff is a measurement
  rather than a date.

---

## Layout

```
src/     PCConnect.Api          ASP.NET Core 10 — HTTP API and the SignalR hub
         PCConnect.Worker       command expiry, reminder materialisation and delivery
         PCConnect.Core         domain types and contracts, no dependencies
         PCConnect.Infrastructure   database, crypto, realtime, jobs
         PCConnect.Client       the .NET client both Windows apps use
         PCConnect.DbMigrator   `pcconnect-migrate` — schema, verification gates, KEK rewrap
         PCConnect.LegacyMigrator  `pcconnect-import` — the v1 MySQL → v2 PostgreSQL import
clients/ windows/PCConnect.Agent      the Windows service that receives commands
         windows/PCConnect.Companion  the WPF app that signs in, registers the PC and shows reminders
         mobile/                      Kotlin Multiplatform + Compose Multiplatform (Android & iOS)
                                      `app/` (shared UI + logic) and `iosApp/` (thin Xcode host)
db/      migrations/ verification/ legacy/
deploy/  docker-compose.yml and everything the VPS needs
docs/    architecture/ and runbook.md
tools/   generate-openapi.sh, restore-rehearsal.sh
```

The retired v1 source trees (`PCClient/`, `App/` and `api/`) have been removed. The v2 API keeps
the temporary compatibility routes described in the migration plan
([07](docs/architecture/07-migration-plan.md)) for already-installed v1 clients.

---

## Running it locally

You need .NET 10 and Docker.

On Windows, run `.\make-and-run-backend.cmd`. PostgreSQL uses local port
15432; override it with `-PostgresPort 15433` if needed. Windows can reserve ports
in the old 55432 range, preventing Docker from binding them. The script moves a
stopped development PostgreSQL container to the chosen port, reuses its data volume,
and keeps the original container as `pcconnect-dev-pg-before-port-change-*` for rollback.
Keep that backup stopped while its replacement uses the same database volume.
Use `-DependenciesOnly` to start and check PostgreSQL and Valkey without launching the backend.

```bash
# A database and a cache to develop against.
docker run -d --name pcconnect-dev-pg -e POSTGRES_PASSWORD=postgres \
  -p 127.0.0.1:15432:5432 postgres:18-alpine
docker run -d --name pcconnect-dev-valkey -p 56379:6379 valkey/valkey:8-alpine

# Schema.
PCCONNECT_DATABASE__CONNECTIONSTRING="Host=localhost;Port=15432;Database=pcconnect;Username=postgres;Password=postgres" \
  dotnet run --project src/PCConnect.DbMigrator -- up

# The API. In Development it generates a signing key and a KEK in memory and says
# so — nothing encrypted survives a restart, which is the point.
dotnet run --project src/PCConnect.Api --urls http://localhost:5080
```

Then `http://localhost:5080/v2/meta/discovery` answers, and `/openapi/v1.json` is the contract.

### The agent

```bash
PCCONNECT_AGENT_AGENT__BASEADDRESS=http://localhost:5080 \
  dotnet run --project clients/windows/PCConnect.Agent
```

Open the PCConnect companion and sign in. That PC is added to the account automatically and
appears in the phone app alongside every other PC on the same account. The device secret goes
into Windows Credential Manager; it crosses the wire exactly once.

### The mobile app (Android & iOS)

Android and iOS share one **Kotlin Multiplatform + Compose Multiplatform** codebase under
`clients/mobile/`.

```bash
cd clients/mobile && ./gradlew assembleDebug
adb install -r app/build/outputs/apk/debug/app-debug.apk
```

The debug build points at `http://127.0.0.1:5080` when launched with `-Local`. `make mobile`
defaults to a connected physical Android device (via USB or wireless debugging) when available,
falling back to an emulator, and runs `adb reverse` so that address reaches the API on the
development workstation. The debug application has its own `.debug` package and cannot inherit a
saved production API URL.

For iOS (macOS + Xcode 15/16+): open `clients/mobile/iosApp/iosApp.xcodeproj`, select an iPhone or
iPad simulator (iOS 16+), and press Run. See [`clients/mobile/README.md`](clients/mobile/README.md)
for details.

---

## Tests

```bash
dotnet test tests/PCConnect.UnitTests/PCConnect.UnitTests.csproj
dotnet test tests/PCConnect.IntegrationTests/PCConnect.IntegrationTests.csproj
cd clients/mobile && ./gradlew :app:testDebugUnitTest
```

The integration tests start real PostgreSQL 18 and MySQL 8.4 containers through Testcontainers —
no in-memory database stands in for the thing being tested. They cover the authorisation matrix,
the command lifecycle, refresh-token reuse detection, the legacy shim's wire format, the v1
import, and KEK rotation.

---

## Deploying

```bash
cd deploy
cp .env.example .env && ./env/generate-secrets.sh   # fills in what it can
docker compose run --rm migrate
docker compose up -d
```

Caddy terminates TLS and gets its own certificates. PostgreSQL and Valkey are on an
`internal: true` network and publish no ports at all.

Everything operational — deploying, rolling back, restoring, rotating keys, and what to do when
something is wrong — is in **[docs/runbook.md](docs/runbook.md)**.

---

## Migrating from v1

The v1 data lives in MySQL. The import is idempotent and resumable, and reads the legacy database
with read-only credentials:

```bash
dotnet run --project src/PCConnect.LegacyMigrator -- dry-run   # reads everything, writes nothing
dotnet run --project src/PCConnect.LegacyMigrator -- import
dotnet run --project src/PCConnect.LegacyMigrator -- verify
```

`verify` runs the gates in [`db/verification/checks.sql`](db/verification/checks.sql). Every one
must return zero before the next stage. The phased plan — and the point at which each old
component is switched off — is [07](docs/architecture/07-migration-plan.md).

---

## Where the decisions are

- [Architecture index](docs/architecture/README.md) — start here
- [ADRs](docs/architecture/adr/) — including the four decisions that changed during
  implementation and why
- [Implementation notes](docs/architecture/09-implementation-notes.md) — every place the built
  system and the written architecture disagreed, what was changed, and what is deliberately not
  built yet
- [Runbook](docs/runbook.md)

---

## Licence

GPL-3.0. See [`gpl-3.0.rtf`](gpl-3.0.rtf).
