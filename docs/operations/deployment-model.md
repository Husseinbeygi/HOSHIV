# Deployment Model

## 1. Deployment modes

### Mode A — All-in-One (initial)
One `ProjectName.Host` process:
- Blazor UI.
- REST API.
- Application use cases.
- Module infrastructure.
- Background job workers.
- SignalR streaming/progress.

External dependencies:
- PostgreSQL.
- Local object storage (filesystem for development; S3-compatible storage such as MinIO as an option).
- Model runtime adapter process/service, selected after benchmark.

### Mode B — Split Host + Worker (later)
- `ProjectName.Host`: UI, REST API, synchronous use cases.
- `ProjectName.Worker`: background ingestion, indexing, maintenance, and long-running jobs.
- Both are built from the same Solution and use the same module implementations.
- PostgreSQL-backed durable job queue or an established queue abstraction.
- No business API is exposed by the Worker.

## 2. Job processing requirements

- Atomic job claiming.
- Lease expiry and recovery after worker crash.
- Idempotency keys for externally visible work.
- Bounded retries with exponential backoff and jitter.
- Dead-letter/failed state with operator visibility.
- Cancellation and per-job timeout.
- Concurrency limits and per-organization quotas.
- Outbox for reliable integration events.
- Never hold a database transaction open while calling an LLM or external service.

## 3. Offline capability

Offline means the platform's declared core workflows continue after provisioning, with public internet blocked. It does not mean installation can discover and download missing assets without a network.

Provision and document:
- Container images.
- NuGet packages and SDK.
- Front-end assets.
- Model weights and tokenizer/configuration files.
- OCR/parser dependencies.
- Certificates and trust roots.
- Any optional runtime binaries.

The platform must expose an inventory of required assets and versions. Runtime behavior must not silently attempt telemetry, update checks, or cloud fallback when offline mode is enabled.

## 4. Configuration domains

Separate:
- Application configuration.
- Organization-level settings.
- Agent/model profile configuration.
- Secret material.
- Deployment-level security controls.

Validate configuration at startup. Fail clearly when required secrets or model capabilities are missing. Do not silently downgrade from local to cloud.

## 5. Health and observability

Provide:
- Liveness endpoint.
- Readiness endpoint checking critical dependencies.
- Dependency health without leaking credentials or connection strings.
- OpenTelemetry traces, metrics, and structured logs.
- Operational dashboards and documented alert thresholds in a later phase.

## 6. Backup and restore

Document and test:
- PostgreSQL backup and restore.
- Object storage backup and restore.
- Encryption key backup and recovery.
- Model artifact inventory and reproducibility.
- Restore order and consistency checks.

A backup is not considered valid until a restore test succeeds.
