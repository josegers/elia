---
description: Project architecture, Belgian Elia Offtake Nomination domain invariants, commands, and .NET 10 / Blazor / EF Core engineering rules for the Elia Nomination Service.
---

# GEMINI.md — Elia Belgium Offtake Nomination Service

This repository implements a **.NET 10** service and **Blazor Interactive Server** workbench that automates Day-Ahead and Intraday electricity **Offtake Nominations** (physical consumption schedules) to **Elia** (Belgium TSO) over its B2B CIM XML / mTLS interface, backed by **SQL Server (MSSQL)** and deployed on **Azure AKS**.

---

## 1. Build, Test & Run Commands

```powershell
# Build entire solution (must remain 0 warnings, 0 errors)
dotnet build EliaNomination.sln

# Run all unit + end-to-end integration tests (enforces DI ValidateScopes & ValidateOnBuild)
dotnet test EliaNomination.sln

# Run locally in Development mode (http://localhost:5095, SQLite + in-process Mock Elia B2B)
# Dev UI login: operator / Elia2026! | Dev REST X-Api-Key: elia-dev-api-key-2026
dotnet run --project src/EliaNomination.Web

# Run full container stack (http://localhost:8080, MSSQL 2022 + standalone MockEliaServer on :5185)
docker compose -f deploy/docker-compose.yml up --build
```

---

## 2. Solution Layout

- `src/EliaNomination.Domain/` — Pure domain entities, lifecycle state machine (`OfftakeSchedule`), value objects (`EicCode`, `Ean18`), `DeliveryDayCalendar` (CET/CEST & DST math), and `PowerCurveNormalizer` (`0.1 MW` rounding). Zero infrastructure dependencies.
- `src/EliaNomination.Application/` — DTO contracts, `EliaB2BOptions`, and service abstractions (`INominationOrchestrator`, `IEliaXmlService`, `IEliaB2BClient`, `IScheduleFileParser`, `IDistributedLeaseManager`, `IAlertBroadcaster`).
- `src/EliaNomination.Infrastructure/` — EF Core 10 (`EliaDbContext`, `DatabaseInitializer`, `SqlDistributedLeaseManager`), ENTSO-E CIM XML serializer + XSD validator (`EliaXmlService`), mTLS `HttpClient` (`EliaB2BHttpClient`), `MockEliaB2BProcessor`, CSV/XLSX/XML `ScheduleFileParser`, `NominationOrchestrator`, and `GateClosureWatchdogWorker`.
- `src/EliaNomination.Web/` — ASP.NET Core `.NET 10` host: Blazor Interactive Server UI (`Components/Pages/*`), SignalR hub (`/hubs/alerts` + `RealtimeAlertBroadcaster`), inbound `X-Api-Key` REST API (`/api/v1/*`), B2C fallback downloads (`/downloads/*`), cookie auth (`/auth/*`), and AKS health probes (`/health/live`, `/health/ready`).
- `src/EliaNomination.MockEliaServer/` — Standalone simulator of Elia's B2B scheduling endpoint for Docker Compose and staging environments.
- `schemas/elia/` — Official/baseline ENTSO-E IEC 62325-451-2 (`Schedule_MarketDocument`) and 451-1 (`Acknowledgement_MarketDocument`) `.xsd` files copied to output directories.
- `deploy/` — `docker-compose.yml` and Azure AKS manifests (`deploy/k8s/`).
- `tests/` — `EliaNomination.UnitTests` and `EliaNomination.IntegrationTests`.

---

## 3. Non-Negotiable Elia Domain Invariants

1. **Schedule Scope:** Physical **Offtake Nominations** (`businessType = A04`, active power `8716867000016`, unit `MAW`, control area `10YBE----------2`, receiver `10X1001A1001A094`).
2. **Brussels Time & DST (`92` / `96` / `100` Quarters):**
   - Delivery days are `00:00–24:00` in `Europe/Brussels` (`CET`/`CEST`) and serialized as **UTC** ISO-8601 intervals (`yyyy-MM-ddTHH:mmZ/...`) in XML.
   - Always use `DeliveryDayCalendar` and injected `System.TimeProvider` (never `DateTime.Now`). All code paths must support **96** (`PT15M`) intervals on normal days, **92** on Spring DST transition, and **100** on Autumn DST transition (`02:00A` / `02:00B`).
3. **`0.1 MW` Precision & Non-Negative Offtake:**
   - Every nominated quarter-hour point must be `>= 0.0 MW` with at most **1 decimal place** (`0.1 MW`), enforced both in `PowerCurveNormalizer` and `<xs:fractionDigits value="1" />` in XSD.
   - Preserve support for both `CumulativeEnergyPreserving` and `MidpointAwayFromZero` rounding strategies.
4. **Identifier Checksums:**
   - Validate all 16-character EIC codes with `EicCode` (ENTSO-E modulo-37 check character) and all 18-digit Access Point codes with `Ean18` (GS1 modulo-10 check digit, CIM `codingScheme="A10"`).
5. **Gate Closures, Revisions & Intraday Locking:**
   - Day-Ahead gate closure defaults to **`14:30` Brussels local time on `D-1`**.
   - `RevisionNumber` must strictly increase (`1, 2, 3...`) per `(DeliveryDate, AccessPointId)`.
   - Intraday revisions (`v2+`) must never alter quarters whose intraday freeze window has passed; locked quarters must carry forward values from `LastAcceptedRevision`.
6. **Auditability & B2C Fallback:**
   - Pre-validate every outbound and inbound XML payload against `schemas/elia/*.xsd` and persist an immutable `B2BMessageAudit` row (raw XML + SHA-256 hash).
   - Maintain the 1-click **B2C Fallback CSV / CIM XML export** so operators always have an emergency manual upload path for `nominations.elia.be/B2C/`.

---

## 4. Engineering Conventions & Pitfalls to Avoid

- **DI Lifetimes (`ValidateScopes` / `ValidateOnBuild`):**
  - `GateClosureWatchdogWorker` (`IHostedService`) and `SqlDistributedLeaseManager` (`IDistributedLeaseManager`) are **Singletons**. Never inject scoped services (`EliaDbContext`, `INominationOrchestrator`) directly into singletons—always create a scope via `IServiceScopeFactory`.
  - Resolve `IConfiguration` lazily inside DI callbacks (e.g., `AddDbContext((sp, opts) => ...)` and `.BindConfiguration(...)`) so `WebApplicationFactory` and container environment overrides take effect properly.
- **Distributed Locks:**
  - Any per-schedule submission lease acquired via `IDistributedLeaseManager.TryAcquireOrRenewAsync` **must** be released in a `finally` block (`ReleaseAsync`) to prevent blocking subsequent revisions, and multi-pod background tasks must run under a distributed SQL lease.
- **Blazor Interactive Server Patterns:**
  - Inside Razor components, resolve `EliaDbContext` per unit of work via `IServiceScopeFactory` rather than holding a long-lived scoped `DbContext` across SignalR events or timer ticks.
  - Cookie authentication sign-in/sign-out must execute via standard HTTP endpoints (`/auth/login`, `/auth/logout`), never inside an interactive SignalR circuit handler.
  - Unsubscribe from `RealtimeAlertBroadcaster` events and dispose `PeriodicTimer`/`CancellationTokenSource` in `IDisposable.Dispose()`.
- **EF Core Dual-Provider Compatibility (`SqlServer` + `Sqlite`):**
  - Production/Docker/AKS uses **SQL Server (`SqlServer`)**; local `Development` and `IntegrationTests` use **SQLite (`Sqlite`)**.
  - Keep `.ValueGeneratedNever()` on client-generated `Guid` primary keys and preserve the SQLite `DateTimeOffsetToBinaryConverter` loop in `EliaDbContext.OnModelCreating` so `ORDER BY` and comparisons on `DateTimeOffset` work identically on both providers.
- **Azure AKS Requirements:**
  - Preserve cookie session affinity & WebSocket timeouts in `deploy/k8s/04-ingress-signalr.yaml` (required for Blazor Server / SignalR across replicas), Key Vault CSI `.pfx` mTLS certificate mounting, and Azure NAT Gateway static egress IP guidance (`docs/elia-b2b-onboarding.md`).
