# ADR-024: Execution Trace Storage — Secure Execution Records versus Operational Telemetry

- Status: Proposed
- Related: [ADR-020](ADR-020-durable-execution-leasing-and-checkpointing.md), [execution-tracing](../../modules/agents-orchestration/orchestration/execution-tracing.md), [security architecture](../../security/security-architecture.md)

## Context

Two different consumers need two different things:

- **Operators** need low-cost, high-volume telemetry in OpenTelemetry (traces, metrics, logs) to debug latency, error rates and capacity.
- **Auditors and authorized reviewers** need a tamper-evident, access-controlled record of what an execution actually did, who authorized it, what was sent to a model or tool and what came back.

Storing secure records in a telemetry backend exposes prompt and tool payloads to every operator with telemetry access and to third-party observability backends. Storing telemetry in PostgreSQL is wasteful and duplicates the OTel pipeline.

## Decision

Two distinct stores with an explicit contract between them:

1. **Operational telemetry** — OpenTelemetry spans, metrics and logs. Metadata only. No prompt text, no tool arguments, no tool outputs, no retrieved content. High cardinality data (user ids, execution ids) is never used as a metric label. Span attributes carry ids and sizes, not payloads.
2. **Secure execution records** — Orchestration tables (`agent_executions`, `execution_steps`, `model_invocations`, `tool_invocations`, `execution_trace_index`). These hold the authoritative record, with classification-aware redaction, encryption of sensitive payloads, and access through the Governance-protected trace endpoint.
3. **Correlation** — every secure record carries `correlation_id` and `trace_id`, and every OTel span carries `execution_id`; the `execution_trace_index` maps `execution_id` to the trace ids emitted. Payload retrieval always requires a Governance authorization for `orchestration.trace.read`.
4. **Redaction is applied at write time**, not at read time, so a compromise of the database does not reveal unredacted secrets. A redaction policy engine (deterministic, pattern plus classification based) runs in Orchestration before persistence.
5. **Retention differs**: secure records follow execution retention (default 90 days); telemetry follows the operator's OTLP backend policy; trace index is short-lived (30 days).

## Alternatives

1. **Everything in OpenTelemetry.** Rejected: payload PII exposure, unbounded cardinality, no reliable retention control, no authorization boundary over trace payloads.
2. **Everything in PostgreSQL.** Rejected: no standard trace visualization, expensive indexing, poor fit for metrics.
3. **Read-time redaction.** Rejected: leaves unredacted data at rest.

## Consequences

Positive:
- Least-privilege access is enforceable; operators see metadata, reviewers see authorized payloads.
- Standard tooling for operational debugging.

Negative:
- Two stores to keep consistent; correlation requires discipline and tests.
- Redaction rules need ongoing maintenance.

## Security implications
- Trace payload access is a checkpointed operation (CP-14).
- No raw secrets in either store; secrets are referenced by handle only.
- Redaction tests are mandatory and run as part of CI.

## Operational implications
- Backups cover both stores; restore order is PostgreSQL first, telemetry backend second (telemetry is non-authoritative).
- Alerting is built on metrics with bounded cardinality.
