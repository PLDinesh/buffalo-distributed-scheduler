# Distributed Job Scheduler

A lightweight, cross-platform (`linux-x64`, `linux-arm64`, `win-x64`, `win-arm64`) enterprise job scheduling and workflow management platform built with **.NET 11**, **PostgreSQL 18**, **NATS**, **SQLite (WAL)**, and **React (TypeScript + Vite)**.

## Architecture Overview

- **`src/Scheduler.Shared`** — Domain enums, DAG validator & execution planner, business calendar engine, formula evaluator, variable resolver, NATS message contracts, secret redactor, and 10 MB gzipped log chunker/reassembler.
- **`src/Scheduler.Manager`** — Central Job Manager API (ASP.NET Core + EF Core + PostgreSQL 18), idempotent startup seeding, AES-256-GCM encryption at rest, JWT auth (`Local` & `Ldap` providers), DAG orchestrator, Cron & Business Calendar scheduler, NATS queue trigger listener, and chunked log reassembly API.
- **`src/Scheduler.Executors`** — Pluggable `IStepExecutor` implementations:
  - Echo / NoOp
  - Windows (`powershell`, `cmd`, `executable`, `dotnet_exe`) & Linux (`bash`, `shell`) scripts
  - Cross-platform language blocks (`python`, `nodejs`, `csharp` strictly `net10.0` / `net11.0`) + UI-driven `EnvironmentProvisioner`
  - Databases (strictly `SqlServer`, `MySql`, `PostgreSql`, `Oracle`) with best-effort parameter detection
  - Transfer & Crypto (`sftp`, `ftp`, `s3`, `azure_blob`, `pgp_encrypt`, `pgp_decrypt`, `zip_extract`)
  - Portable JSON/YAML REST API client (`None`, `Basic`, `Bearer`, `ApiKey`, `OAuth2ClientCredentials`, `mTLS`)
  - ETL (`csv`, `tsv`, `txt`, `fixed_width`, `xlsx`) + heuristic `FormatGuesser` + optional local LLM assistant
  - Declarative `.NET` `RulesEngine`
- **`src/Scheduler.Agent`** — Cross-platform Execution Agent supporting Windows Service, Linux `systemd`, and console/co-located modes, with capability detection, SQLite WAL offline outbox, FIFO receipt replay, 10 MB gzipped chunk uploader, and cross-platform `FileWatcherService`.
- **`ui/`** — React + TypeScript + Vite SPA with visual SVG DAG canvas, syntax-checking code editor, Workflows, Runs Console, Connections, ETL & Rules, Agents & Provisioning, Calendars, Users/RBAC, and Secrets/PGP admin pages.

## Quickstart

### 1. Local Infrastructure (PostgreSQL 18 + NATS)
```bash
cp .env.example .env
docker compose -f deploy/docker-compose.yml up -d
```

Optional pgAdmin UI (profile `tools`, port `5050`):
```bash
docker compose -f deploy/docker-compose.yml -f deploy/docker-compose.override.yml --profile tools up -d
```

### 1.1 Debugging & Local Development Scripts
Both **PowerShell** (Windows) and **Bash** (Linux/WSL) scripts are provided under `scripts/` to bootstrap `.env`, start `scheduler-postgres` (PostgreSQL 18) and `scheduler-nats`, wait for PostgreSQL health, and launch `Scheduler.Manager`, `Scheduler.Agent`, and the React UI:

**PowerShell (Windows):**
```powershell
# Start infra + Manager + Agent + Web UI
.\scripts\start-debug.ps1

# Start only PostgreSQL 18 + NATS (for IDE F5 debugging)
.\scripts\start-debug.ps1 -InfraOnly

# Optional flags: -NoUi, -NoAgent
.\scripts\stop-debug.ps1                 # preserves pgdata volume
.\scripts\stop-debug.ps1 -CleanVolumes   # deletes pgdata volume
```

**Bash (Linux / WSL):**
```bash
chmod +x scripts/*.sh

# Start infra + Manager + Agent + Web UI (Ctrl+C stops app processes)
./scripts/start-debug.sh

# Start only PostgreSQL 18 + NATS (for IDE debugging)
./scripts/start-debug.sh --infra-only

# Optional flags: --no-ui, --no-agent
./scripts/stop-debug.sh                  # preserves pgdata volume
./scripts/stop-debug.sh --clean-volumes  # deletes pgdata volume
```

### 2. Environment Variables
| Variable | Purpose |
| :--- | :--- |
| `ConnectionStrings__SchedulerDb` | PostgreSQL 18 connection string |
| `SCHEDULER_ADMIN_PASSWORD` | Password for seeded `admin` user |
| `SCHEDULER_ENCRYPTION_KEY` | Base64-encoded 32-byte AES-256-GCM key |
| `SCHEDULER_JWT_SECRET` | HS256 signing secret (min 32 chars) |
| `Scheduler__Nats__Url` | NATS server URL (default `nats://localhost:4222`) |
| `Scheduler__AutoMigrateOnStartup` | Set `true` to run EF migrations & idempotent seeding on boot |
| `Scheduler__CoLocatedMode` | Set `true` to run Manager and Agent on the same host |

### 3. Build & Test
```bash
# Restore & build .NET solution
dotnet restore Scheduler.sln
dotnet build Scheduler.sln --configuration Release

# Run unit & integration test suites
dotnet test tests/Scheduler.Shared.Tests --configuration Release
dotnet test tests/Scheduler.Manager.Tests --configuration Release
dotnet test tests/Scheduler.Agent.Tests --configuration Release
dotnet test tests/Scheduler.IntegrationTests --configuration Release

# Build & lint React UI
cd ui && npm install && npm run lint && npm run build
```

### 4. Key Endpoints
- Health / Readiness: `GET /health`, `GET /ready`
- OpenAPI / Swagger UI (Development): `/openapi/v1.json`, `/swagger`
- Auth: `POST /api/auth/login`, `GET /api/auth/me`
- Workflows & Schedules: `/api/workflows`, `/api/workflows/{id}/schedules`, `/api/workflows/{id}/runs`
- Runs & Chunked Logs: `/api/runs`, `/api/runs/{id}`, `/api/runs/{runId}/steps/{stepRunId}/receipt`, `/api/runs/{runId}/steps/{stepRunId}/logs/chunks`, `/api/runs/{runId}/steps/{stepRunId}/logs`
- Agents & Provisioning: `/api/agents`, `/api/agents/register`, `/api/agents/{id}/heartbeat`, `/api/agents/{id}/drain`, `/api/agents/{id}/provision`
- Admin & Tools: `/api/calendars`, `/api/users`, `/api/roles`, `/api/secrets`, `/api/pgp-keys`, `/api/connections`, `/api/rulesets`, `/api/etl/guess-format`, `/api/formulas/preview`, `/api/audit-logs`

## Logging (NLog + OpenObserve)

All `.NET` services (`Scheduler.Manager`, `Scheduler.Agent`, `Scheduler.Executors`, `Scheduler.Shared`) use **NLog** with structured correlation scopes (`RunId`, `StepRunId`, `AgentId`, `TraceId`) writing to stdout, rolling log files under `logs/`, and directly to **OpenObserve** (`http://localhost:5080`, stream `scheduler-logs`) with automatic secret redaction.

Strict configurable retention limits default to **7 days** and **10 GB**:
- `LOG_RETENTION_DAYS` (default `7`) — enforced on OpenObserve (`ZO_COMPACT_DATA_RETENTION_DAYS`), NLog file archives (`maxArchiveDays`), and `LogRetentionEnforcer`.
- `LOG_MAX_SIZE_GB` (default `10`) — enforced on OpenObserve (`ZO_DISK_CACHE_MAX_SIZE`), NLog file archives (`100 × 100 MB`), and `LogRetentionEnforcer`.
- `OPENOBSERVE_ENABLED` (`true`/`false`), `OPENOBSERVE_URL`, `OPENOBSERVE_ORG`, `OPENOBSERVE_STREAM`, `OPENOBSERVE_USER`, `OPENOBSERVE_PASSWORD`.
- `src/Scheduler.Manager/nlog.config` → `logs/scheduler-manager-YYYY-MM-DD.log`
- `src/Scheduler.Agent/nlog.config` → `logs/scheduler-agent-YYYY-MM-DD.log`

## License

This project is licensed under the **Apache License, Version 2.0** — see [LICENSE](LICENSE) for details.
