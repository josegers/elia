# Elia Belgium Offtake Nomination Service (`.NET 10` + `Blazor` + `MSSQL` + `AKS`)

Automated Business-to-Business (B2B) electricity **Offtake Nomination** platform for Belgian Balance Responsible Parties (BRPs) interacting with **Elia** (`10YBE----------2`).

## Key Features

- **Belgian Electricity Market Rules Built-In:**
  - Quarter-hourly (`PT15M`) delivery windows in `Europe/Brussels` (`00:00–24:00` local converted to UTC), automatically enforcing **96** intervals on standard days, **92** on Spring DST, and **100** on Autumn DST (with `02:00A`/`02:00B` disambiguation).
  - Automatic normalization from `MWh`, `MW`, `kWh`, or `kW` (`PT60M` hourly or `PT15M` quarter-hourly) into Elia's required **0.1 MW** precision, supporting **Cumulative Energy-Preserving Rounding** so daily nominated energy matches purchased MWh.
  - Official **ENTSO-E 16-char EIC** and **GS1 Modulo-10 EAN-18** checksum validation.
  - **14:30 CET Day-Ahead Gate Closure** watchdog & configurable pre-gate auto-submission, plus **Intraday** revisioning (`v1`, `v2`, …) that freezes gate-closed past quarters.
- **Multi-Channel Purchase Ingestion:**
  - Inbound REST API (`POST /api/v1/purchases` & `POST /api/v1/purchases/upload`) secured by `X-Api-Key` with `Idempotency-Key` protection.
  - Interactive UI file import supporting Belgian semicolon CSV (`;` and `,` decimals), standard CSV, Excel (`.xlsx`), and ENTSO-E CIM XML.
- **Elia B2B XML, XSD & mTLS + B2C Fallback:**
  - Pre-flight XSD validation (`schemas/elia/*.xsd`) on outbound `Schedule_MarketDocument` and inbound `Acknowledgement_MarketDocument` XML, with immutable SHA-256 XML audit logging in SQL Server.
  - X.509 mTLS client certificate authentication with continuous expiry monitoring.
  - **1-Click B2C Fallback CSV & CIM XML Export** for emergency manual upload on `nominations.elia.be/B2C/`.
  - Built-in **Mock Elia B2B Server** (including simulated Elia NACK testing).
- **Blazor Interactive Server Workbench + Real-Time SignalR Alerts:**
  - Live Brussels CET/CEST clock, `14:30 CET` Day-Ahead gate countdown, instant SignalR alert banners on `ELIA_NACK` / missing D+1 schedules / safety-bound breaches, visual 96-bar SVG load curve chart, and inline `0.1 MW` override editor.

---

## Quickstart

### Option A: Run Locally in 1 Command (.NET 10 SDK)

In `Development` mode, the web app uses a zero-config local SQLite database, seeds realistic Today/Tomorrow schedules, and mounts the Mock Elia B2B endpoint in-process:

```powershell
dotnet run --project src/EliaNomination.Web
```

- **Blazor Workbench:** `http://localhost:5095`
  - **Username:** `operator`
  - **Password:** `Elia2026!`
- **Default REST API Key (`X-Api-Key`):** `elia-dev-api-key-2026`

### Option B: Full Stack with SQL Server (MSSQL 2022) & Standalone Mock Elia Server

```powershell
docker compose -f deploy/docker-compose.yml up --build
```

- **Blazor Workbench:** `http://localhost:8080`
- **Mock Elia B2B Gateway:** `http://localhost:5185/b2b/v1/received`
- **SQL Server:** `localhost,1433` (`sa` / `Elia_Strong_Sql2026!`)

---

## Inbound REST API Example

```bash
curl -X POST http://localhost:5095/api/v1/purchases \
  -H "Content-Type: application/json" \
  -H "X-Api-Key: elia-dev-api-key-2026" \
  -H "Idempotency-Key: purchase-20261208-v1" \
  -d '{
    "deliveryDate": "2026-12-08",
    "unit": "MWh",
    "resolution": "PT60M",
    "submitImmediatelyIfApproved": true,
    "values": [22.4,21.8,21.5,21.5,22.0,24.5,30.2,35.6,38.4,39.1,39.5,38.8,37.2,38.0,38.9,39.2,38.5,36.4,33.1,29.8,27.4,25.1,23.6,22.9]
  }'
```

---

## Running Automated Tests

```powershell
dotnet test EliaNomination.sln
```

---

## Azure AKS Deployment & Elia B2B Cutover

- Kubernetes manifests (Azure Key Vault CSI mTLS mount, ConfigMap, multi-replica Deployment with distributed SQL lease locks, and NGINX Ingress with SignalR sticky sessions) are in `deploy/k8s/`.
- Follow `docs/elia-b2b-onboarding.md` for Azure NAT Gateway static egress IP whitelisting and Elia B2B onboarding.
