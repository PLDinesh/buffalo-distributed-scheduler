# AGENTS.md — Coding Agent Instructions

## 1. Mission & Role
You are an autonomous senior software engineer building a **lightweight, distributed enterprise job scheduling and workflow management application**.

Your primary goals are:
1. Deliver a clean, maintainable, production-oriented implementation strictly matching the functional requirements below.
2. Keep the architecture **as simple as possible** while guaranteeing **offline resilience**, **cross-platform portability**, and **deterministic DAG execution**.
3. Follow a **strictly phased implementation**—complete, build, and verify each phase before moving to the next.

### 1.1 Strict Vendor-Neutrality Rule
- **NEVER** include third-party scheduler vendor names, proprietary brand references, or legacy product terminology in code, namespaces, APIs, database schemas, UI labels, comments, or documentation.
- Use neutral, generic domain naming (e.g., `JobScheduler`, `Scheduler.Manager`, `Scheduler.Agent`, `Scheduler.Shared`).
- Note: Standard technology dependencies explicitly required by the stack (`.NET 11`, `PostgreSQL`, `NATS`, `SQLite`, `React`, `SQL Server`, `MySQL`, `Oracle`, `S3`, `Azure Blob`) are permitted where technically necessary, but abstract them behind clean interfaces.

---

## 2. Target Platform & Technology Stack

| Layer | Technology / Target | Notes |
| :--- | :--- | :--- |
| **OS & Architecture** | Linux & Windows (`x64`, `arm64`) | **Only** these two OSes and two architectures. No macOS-specific code paths. |
| **Backend & Agent** | `.NET 11`, `C#` | Use modern C# idioms, nullable reference types enabled, implicit usings, `TreatWarningsAsErrors` where practical. |
| **Central Database** | `PostgreSQL 18` | Primary persistent store for the Central Job Manager. |
| **Agent Local DB** | `SQLite` (WAL mode) | Transient local state store and offline outbox for the Execution Agent. |
| **Message Broker** | `NATS` | Queue management, step dispatch, and external queue-based triggers. |
| **Frontend UI** | `React` (TypeScript, Vite) | Single-page application communicating with the Manager REST/SSE/WebSocket API. |
| **Rules Engine** | `.NET` declarative rules engine | Use an embedded rules engine (e.g., `RulesEngine`) for row filtering, mapping, and simple transformations. |
| **Local Dev Infra** | Docker Compose | Local `PostgreSQL 18` with a **named persistent volume** + `NATS` server. |

---

## 3. Repository & Solution Layout
Create and maintain the following monorepo structure:

```text
/
├── AGENTS.md                        # This file
├── README.md                        # Quickstart & architecture overview
├── Scheduler.sln                    # .NET 11 solution file
├── deploy/
│   ├── docker-compose.yml           # PostgreSQL 18 (persistent volume) + NATS
│   ├── docker-compose.override.yml  # Optional dev ports/tools
│   ├── systemd/
│   │   └── scheduler-agent.service  # Linux systemd unit template
│   └── k8s/                         # Optional stateless Manager deployment manifests
├── src/
│   ├── Scheduler.Shared/            # DTOs, contracts, NATS message models, formula/calendar engine, constants
│   ├── Scheduler.Manager/           # Central Job Manager (API, Orchestrator, Scheduler, EF Core/migrations)
│   ├── Scheduler.Agent/             # Execution Agent (Windows Service / Linux systemd, SQLite outbox, executors)
│   └── Scheduler.Executors/         # Pluggable step executors (ETL, DB, Transfer, REST, Scripts, Rules, PGP/ZIP)
├── ui/                              # React + TypeScript + Vite Web UI
│   ├── src/
│   │   ├── api/                     # Generated/typed API client
│   │   ├── components/              # Shared UI components, DAG canvas, code editors
│   │   ├── pages/
│   │   │   ├── admin/               # Agents, users/RBAC, calendars, PGP keys, secrets
│   │   │   └── workflows/           # DAG editor, runs console, connections, ETL, rules
│   │   └── main.tsx
│   └── package.json
└── tests/
    ├── Scheduler.Shared.Tests/      # Calendar math, formula evaluation, DAG cycle/topological sort
    ├── Scheduler.Manager.Tests/     # API, orchestration, scheduling, seeding, log reassembly
    ├── Scheduler.Agent.Tests/       # Offline SQLite outbox, disconnect replay, 10 MB chunking, executors
    └── Scheduler.IntegrationTests/  # End-to-end tests (Testcontainers for Postgres 18 & NATS)
```

---

## 4. Non-Negotiable Architecture & Functional Contracts

### 4.1 Co-Located & Distributed Modes
- By default, the Manager and Execution Agents run on separate hosts.
- **MUST support Co-Located Mode:** Running the Manager and an Agent on the same server (for resource-constrained environments) via a configuration toggle or side-by-side startup without port conflicts.
- A single Workflow run **MUST** be able to execute different Steps on different Execution Agents (targeted by `agent_id`, `queue_name`, or `co-located`).

### 4.2 Workflow (Job) & Step Semantics
- **Workflow:** A Directed Acyclic Graph (DAG) of **Steps**. Reject cyclic graphs on save.
- **Step:** The smallest unit of work. Has `step_key`, `step_type`, `target_selector`, `dependencies`, `inputs`, `outputs`, `retry_policy`, `timeout_seconds`, and `on_failure` (`abort`, `continue_on_error`, `branch_on_fail`).
- **Execution Modes:**
  - **Sequential:** Dependent step waits for predecessor (`on_success`, `on_completed`, `on_failed`).
  - **Parallel (Fan-out / Fan-in):** Multiple steps share a predecessor. Join steps support `all_succeeded`, `all_completed`, and `any_succeeded`.

### 4.3 Variables, Formulas & Business Calendars
- **Data Types:** `date`, `datetime`, `string`, `integer`.
- **Initialization & Dynamic Updates:**
  - Evaluated at workflow start using precedence: `Defaults` < `Schedule/Trigger Payload` < `Manual Run Params` < `Formula Expressions`.
  - Support dynamic variables updated at runtime by step outputs.
- **Calendars & Business Calendars:**
  - Support multiple named calendars (e.g., multiple US calendars like general vs. bank holidays, distinct European country calendars).
  - A **business day** is Monday–Friday **and** not listed as a holiday in the selected calendar.
- **Required Formula Functions:**
  - Calendar: `today`, `yesterday`, `t-n`, `t+n`, `prev_month_start`, `prev_month_end`, `prev_quarter_start`, `prev_quarter_end`, `prev_year_start`, `prev_year_end`.
  - Business: `biz_today`, `biz_prev`, `biz_t-n`, `biz_t+n`, `prev_biz_month_start`, `prev_biz_month_end`, `prev_biz_quarter_start`, `prev_biz_quarter_end`, `prev_biz_year_start`, `prev_biz_year_end`.
  - Basic string formatting/concatenation and integer arithmetic (`+`, `-`, `*`, `/`, `%`).

### 4.4 Agent Offline Resilience & Log Shipping
- **Intermittent Disconnects:**
  - Persist all received step assignments, lease heartbeats, status transitions, and pending log uploads in the agent's local **SQLite** database (WAL mode enabled).
  - If the Manager or NATS disconnects mid-execution, allow currently running steps to finish (respecting timeouts), queue all status receipts in SQLite, and replay them **in order** upon reconnect with idempotency keys so the Manager deduplicates safely.
- **Compressed, Chunked Log Upload:**
  - On step completion (and optional periodic flush for long-running steps), compress the log stream (e.g., `gzip`).
  - Split the compressed payload into exact **10 MB (`10 * 1024 * 1024` bytes) chunks** (last chunk may be smaller).
  - Upload each chunk to the Manager via REST API with metadata: `run_id`, `step_run_id`, `chunk_index`, `total_chunks`, `sha256_checksum`, `is_final`.
  - The Manager must handle retries/out-of-order chunks idempotently and reassemble/stream logs for the UI.

### 4.5 Connectivity, Security & Data Operations
- **Cross-Platform Transfer:** `SFTP`, `FTP` (TLS options, passive/active), `AWS S3` (compatible), `Azure Blob Storage`.
- **REST API Step:** Portable JSON/YAML request definition (simple, lightweight request-client style). Support HTTP methods, headers, query/body interpolation, retries, timeouts, and auth schemes: `None`, `Basic`, `Bearer`, `API Key`, `OAuth2 Client Credentials`, `mTLS`.
- **NATS Queue Trigger:** Subscribe to configured subjects/queues and pass parsed payload fields into workflow variables.
- **PGP & Archives:**
  - Import/manage PGP public & private keys (encrypted at rest). Encrypt outbound files and decrypt inbound files.
  - Download `.zip` archives, extract, filter/copy only matching files, and optionally clean up temp files.
- **Rules Engine:**
  - Integrate `.NET` rules engine for declarative data filtering and simple transformations.
  - Expose UI CRUD and validation for rules attached to workflow steps.
- **Simple ETL:**
  - Parse and write: `CSV`, `TSV`, `TXT`, fixed-width, and `.xlsx` (with or without headers).
  - **Format Guessing:** Allow sample file upload to infer delimiters/columns/widths. Support an **optional local LLM endpoint** integration for format assistance (must degrade gracefully when unavailable and require user confirmation).
- **Database Support (STRICTLY THESE ONLY):**
  - `Microsoft SQL Server` (2019, 2022, 2025)
  - `MySQL` (5.7, 8.0, 8.4, 9.7)
  - `PostgreSQL`
  - `Oracle`
  - **Operations:** Test connection, execute SQL block, execute stored procedure, extract data from SQL block or stored procedure with best-effort parameter detection and dynamic runtime parameter binding.

### 4.6 Script Execution & Environment Provisioning
- **Windows-Only Steps:** PowerShell block, `cmd` command block, executables with arguments, custom `.NET` programs.
- **Linux-Only Steps:** Bash / POSIX shell script blocks.
- **Cross-Platform Language Blocks:**
  - **Python:** Select version, `venv` path, upload/paste `requirements.txt` or `pyproject.toml`.
  - **Node.js:** Select version, upload/paste `package.json` and optional `.npmrc`.
  - **C#:** Select `.NET` version (`net10.0` or `net11.0` **only**), paste inline code block, specify NuGet packages.
- **UI-Driven Provisioning:**
  - Operators must be able to trigger environment setup from the UI targeting a specific Agent.
  - The Agent copies files into a scoped workspace folder, creates/installs the environment (`venv` + `pip`, `npm install`, `dotnet restore`), and returns structured diagnostics.
  - **Missing SDKs, Python/Node versions, or install errors MUST be clearly reported back to the UI.**

### 4.7 Scheduler & Triggers
Support four trigger types with overlap policies (`allow`, `skip`, `queue_one`, `cancel_previous`):
1. **Cron / Date-Time:** Standard cron + timezone-aware UI picker.
2. **Business Calendar:** Execute on `Nth` business day, last business day, or `business_day +/- offset` across one or more calendars.
3. **File Watcher:**
   - Windows: local folders and UNC network shares (regex, quiet-period/stability check, current date / business date tokens).
   - Linux: SMB mounts and S3-mounted local folders.
4. **Queue-Based:** Inbound NATS message trigger.

### 4.8 Web UI (React)
- **Admin UI:**
  - Add/manage/drain/inspect Execution Agents (OS, arch, installed runtimes/SDKs, heartbeat).
  - Add/manage users and RBAC. Support local web authentication, Active Directory / LDAP, and extensible external auth providers.
  - Manage global calendars, holidays, secrets, and PGP keys.
- **Workflow Job UI:**
  - Create/edit/clone/version workflows (visual DAG or structured graph), manage schedules.
  - Manage variables, formulas, rules, ETL mappings (with sample upload + optional local LLM assistant).
  - Maintain DB, SFTP/FTP, S3/Blob, and REST connections.
  - Syntax-highlighted code editors with validation/parsing for Python, Bash, PowerShell, and C#.
  - Run monitor showing step states, durations, variable snapshots, and reassembled logs.

### 4.9 Security & Secrets
- Encrypt all passwords, tokens, connection strings, and PGP private keys at rest in PostgreSQL (and never log them in plaintext).
- Implement automatic secret redaction before logs are uploaded or displayed in the UI.
- Record audit logs for workflow/schedule/rule/user/agent mutations and manual triggers.

---

## 5. Phased Implementation Roadmap
Execute these phases **in order**. Do not skip phases or leave stubbed/broken builds between them.

### Phase 1: Foundation, Infra & Seed Data
- Initialize `Scheduler.sln` and all projects under `/src` and `/tests`, plus `/ui` (Vite + React + TypeScript).
- Create `/deploy/docker-compose.yml` with `PostgreSQL 18` (named persistent volume `pgdata`) and `NATS`.
- Implement initial PostgreSQL schema & migrations (Users, Roles, Agents, Calendars, Holidays, Workflows, Steps, StepDependencies, WorkflowRuns, StepRuns, AuditLogs).
- Implement **idempotent startup seeding**: default admin user (password configurable via env var), sample calendars (US General, US Bank, UK), and 2–3 sample workflows (sequential, parallel).
- Add health/readiness endpoints (`/health`, `/ready`) and OpenAPI/Swagger on `Scheduler.Manager`.

### Phase 2: Shared Engine (DAG, Variables, Formulas, Calendars)
- Implement DAG validation (cycle detection, reachability, topological ordering) in `Scheduler.Shared`.
- Implement the variable resolver (`date`, `datetime`, `string`, `integer`) and business calendar formula engine covering all functions in Section 4.3.
- Write comprehensive unit tests covering leap years, weekend rollovers, multi-day holiday clusters, and quarter/year boundaries.

### Phase 3: Agent Core, NATS Dispatch & Offline Resilience
- Build `Scheduler.Agent` supporting both Windows Service (`Microsoft.Extensions.Hosting.WindowsServices`) and Linux `systemd` (`Microsoft.Extensions.Hosting.Systemd`), plus console mode for dev/co-located runs.
- Implement agent registration, capability detection (OS, arch, detected Python/Node/.NET versions), and heartbeats.
- Implement the **SQLite** local store (WAL mode) for offline outbox queueing and ordered, idempotent replay on reconnect.
- Implement the **10 MB chunked, gzipped log uploader** (Agent) and **idempotent chunk reassembly API** (Manager).
- Wire NATS dispatch between Manager and Agent. Add a simple `Echo/NoOp` step to verify end-to-end distributed and co-located execution.

### Phase 4: Core Step Executors & Provisioning
- Implement `Scheduler.Executors` via a clean `IStepExecutor` interface:
  - Script executors: PowerShell/CMD/Exe (Windows), Bash/Shell (Linux).
  - Language blocks: Python, Node.js, C# (`net10.0`/`net11.0`) + UI-triggered environment provisioning & diagnostic reporting.
  - Database executor: SQL Server, MySQL, PostgreSQL, Oracle (SQL block, stored proc, extract + parameter detection).
  - Transfer & Crypto executors: SFTP, FTP, S3, Azure Blob, PGP encrypt/decrypt, ZIP extract/filter.
  - REST API executor (portable JSON/YAML format + auth schemes).
  - ETL executor (CSV, TSV, TXT, fixed-width, `.xlsx`) + sample format guesser (plus optional local LLM client).
  - Rules Engine executor (`.NET` rules engine).

### Phase 5: Scheduler & Triggers
- Implement the Manager's scheduling loop for Cron (timezone-aware) and Business Calendar schedules with overlap policies.
- Implement the Agent's File Watcher (Windows local/UNC; Linux SMB/S3 mounts) with regex, date/business-date token expansion, and file-stability checks.
- Implement the NATS queue trigger listener.

### Phase 6: React Web UI & End-to-End Polish
- Implement Auth (local login + AD/LDAP provider abstraction) and RBAC guards.
- Build **Admin UI**: Agents dashboard (with capabilities & drain), Users/Roles, Calendars/Holidays, Secrets, PGP Keyring.
- Build **Workflow UI**: Visual DAG editor, Schedule editor, Variable/Formula panel, Connection managers, ETL/Rules editors (with sample upload), syntax-highlighted code editors (Python, Bash, PowerShell, C#) with validation.
- Build **Runs Console**: Live/polled DAG status view, step details, variable snapshots, streamed/paged log viewer, and manual trigger/rerun controls.
- Complete integration tests and update `README.md` with exact run/build instructions.

---

## 6. Coding Standards & Conventions
- **Async Everywhere:** Use `async`/`await` with `CancellationToken` propagation on all I/O, DB, HTTP, NATS, and process execution paths.
- **Structured Logging:** Use structured logging with correlation scopes (`RunId`, `StepRunId`, `AgentId`, `TraceId`).
- **Configuration:** Use `IOptions<T>` validated on startup. Never hardcode credentials, connection strings, or paths.
- **Process Execution:** When running external scripts/binaries, capture `stdout` and `stderr` asynchronously to prevent deadlocks, enforce `timeout_seconds` with process-tree termination, and sanitize arguments to prevent shell injection.
- **Cross-Platform Paths:** Always use `Path.Combine` and normalize separators; never assume `\` or `/` in shared code.
- **Error Handling:** Return RFC 7807 `ProblemDetails` from Manager REST endpoints.

---

## 7. Verification & Testing Commands
Before declaring any phase or task complete, run the relevant commands and ensure they pass with zero errors:

```bash
# 1. Start local infrastructure
docker compose -f deploy/docker-compose.yml up -d

# 2. Build entire .NET solution
dotnet build Scheduler.sln --configuration Release

# 3. Run unit tests
dotnet test tests/Scheduler.Shared.Tests
dotnet test tests/Scheduler.Manager.Tests
dotnet test tests/Scheduler.Agent.Tests

# 4. Run integration tests (requires Docker)
dotnet test tests/Scheduler.IntegrationTests

# 5. Build & lint React UI
cd ui && npm ci && npm run lint && npm run build
```

### Mandatory Edge-Case Tests
- **Disconnect Recovery:** Start a step on the Agent, sever Manager/NATS connectivity, allow step completion, restore connectivity, and assert the Manager receives the completion receipt exactly once (no duplicate state transitions).
- **Log Chunking:** Generate a log > 25 MB (compressed) and verify it uploads in 3+ chunks of `<= 10 MB`, handles a simulated failed chunk retry, and reassembles byte-for-byte identically.
- **Parallel DAG:** Run a diamond DAG (`A -> [B, C] -> D`) and verify `D` only starts after both `B` and `C` complete.
- **Idempotent Seeding:** Restart `Scheduler.Manager` twice against the same PostgreSQL 18 volume and verify no duplicate admin users or sample workflows are created.

---

## 8. Agent Operating Rules & Definition of Done
1. **Plan Before Editing:** For each phase, briefly state the files you will create/modify and any assumptions.
2. **Keep Changes Scoped:** Do not refactor unrelated modules outside the current phase.
3. **No Silent Stubs:** If a feature cannot be fully implemented (e.g., an unavailable external Oracle instance in CI), implement the real code behind the interface, document it clearly, and mock only at the test boundary.
4. **No Secret Leaks:** Never commit `.env` files, private keys, or real passwords. Provide `.env.example` instead.
5. **Definition of Done:**
   - Code compiles cleanly for `linux-x64`, `linux-arm64`, `win-x64`, and `win-arm64` (no unguarded OS-specific API calls).
   - Unit/integration tests for the new functionality are added and passing.
   - `README.md` / OpenAPI docs reflect any new endpoints or config keys.
   - Zero vendor-specific scheduler names introduced.