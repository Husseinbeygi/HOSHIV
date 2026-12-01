# Execution Tracing

## 1. Purpose and scope

This document specifies what an execution records, where each record is stored, who may read it, and how the record relates to standard operational telemetry.

It implements [ADR-024](../../../architecture/adr/ADR-024-execution-trace-storage.md): two distinct stores with an explicit contract between them. Orchestration owns the secure execution record; Observability owns the OpenTelemetry pipeline. Neither is a substitute for the other.

Scope:

- The complete trace field catalogue.
- Security rules for trace storage and access (no raw secrets, redaction, classification-based suppression, Governance-protected access).
- The separation of operational telemetry from secure execution records.
- The relationships among executions, steps, application logs, distributed traces and metrics.
- Span naming conventions, metric names and cardinality rules.
- Alignment with OpenTelemetry GenAI semantic conventions, marked **Proposed**.

Out of scope: the loop's stage definitions ([react-engine.md](react-engine.md)), lease and checkpoint mechanics ([recovery-and-checkpointing.md](recovery-and-checkpointing.md)), approval state transitions ([human-approval.md](human-approval.md)), and the audit projection's record format (Observability's responsibility).

## 2. Two stores, one contract

### 2.1 The split

| | Operational telemetry | Secure execution records |
|---|---|---|
| Owner | Observability (OTel pipeline, OTLP export) | Orchestration (`orchestration` schema) |
| Contains | Span, metric and log envelopes describing *that* work happened: identifiers, sizes, durations, outcomes, counts | The authoritative record of *what* an execution did: steps, model invocations, tool invocations, decision references, retrieval references, redacted previews |
| Payload content | **None.** No prompt text, no tool arguments, no tool output, no retrieved content | Redacted payloads, encrypted where classification requires it |
| Cardinality policy | Bounded labels only | Free-form rows keyed by id |
| Access | Operator telemetry access (deployment-configured) | Governance-authorized trace access (CP-14) |
| Retention | The OTLP backend's policy | Baseline: executions and steps 90 days, trace index 30 days, audit events 1 year |
| Authority | Non-authoritative | Authoritative for what happened and what was authorized |

### 2.2 The contract between them

1. Every secure record carries `correlation_id` and `trace_id`.
2. Every OTel span carries `execution_id` (and `step_sequence` where a span maps to a step) as span attributes — **attributes, never metric labels**.
3. `orchestration.execution_trace_index` maps `execution_id` to the `trace_id`(s) emitted for it, so an operator holding an execution id can navigate to the distributed trace, and a reviewer holding a trace id can locate the secure record.
4. No payload is ever copied from the secure store into telemetry. Trace payload access always requires a Governance authorization for `orchestration.trace.read` at CP-14.
5. Losing the telemetry backend loses diagnostics, not evidence; losing PostgreSQL loses evidence and stops execution. Therefore backup restore order is PostgreSQL first, telemetry second ([ADR-024](../../../architecture/adr/ADR-024-execution-trace-storage.md)).

```mermaid
flowchart LR
    A["Orchestration pump"] --> B["Secure execution records in orchestration schema"]
    A --> C["OpenTelemetry instrumentation"]
    C --> D["OTLP exporter"]
    D --> E["Traces backend"]
    D --> F["Metrics backend"]
    D --> G["Logs backend"]
    B -. "execution_trace_index maps execution to trace" .-> C
    H["Reviewer"] -- "CP-14 orchestration.trace.read" --> B
    I["Operator"] -- "telemetry access" --> D
```

## 3. Field catalogue

Every field below is a column or a member of a documented JSON document. "Store" is `S` for secure records (PostgreSQL) and `T` for telemetry (OTel attributes).

### 3.1 Correlation and identity

| Field | Store | Type | Source | Rule |
|---|---|---|---|---|
| `correlation_id` | S, T | text (W3C-style 16–32 hex or UUID) | API gateway / initiating request; generated if absent | Present on every record; never a metric label. |
| `trace_id` | S, T | W3C trace id (32 hex) | OTel context | Present on every span and every secure record written within a span. |
| `span_id` | T | W3C span id (16 hex) | OTel | Attribution only. |
| `execution_id` | S, T | uuid | Orchestration | Primary key; span attribute only. |
| `root_execution_id` | S, T | uuid | Orchestration | Delegation tree root; see [multi-agent-coordination.md](multi-agent-coordination.md). |
| `parent_execution_id`, `delegation_id`, `delegation_depth` | S, T | uuid, uuid, int | Orchestration | Depth on spans as an attribute; never a metric label. |
| `session_id` | S, T | uuid | Conversations | Correlation only. |
| `organization_id` | S | uuid | Server-resolved | **Never** a span attribute or metric label in multi-organization deployments (a small enumeration still leaks topology); record it only in the secure row. |
| `initiator_user_id` (effective) | S | uuid | `ExecutionIdentity.EffectiveUserId` | Redacted in telemetry; recorded as a **hash** (`user_ref`) when support correlation is needed. |
| `membership_id` | S | uuid | `ExecutionIdentity.EffectiveMembershipId` | Same rule as above. |
| `initiator_kind` | S, T | enum `InteractiveUser`/`ScheduledAutomation` | Execution identity | Bounded enumeration; safe as a label. |

### 3.2 Agent, version and model profile

| Field | Store | Type | Rule |
|---|---|---|---|
| `agent_id`, `agent_version_id`, `agent_version_number`, `agent_content_hash` | S, T | uuid, uuid, int, sha256 | Reproducibility; the content hash proves which exact version ran. Attributes only. |
| `model_profile_id`, `model_profile_version_id` | S, T | uuid | Pin, not "current profile". |
| `model_provider_route`, `model_adapter_id`, `model_name`, `model_quantization` | S, T | text | Bounded for a deployment; attribute only, never a label. |
| `model_capabilities` | S, T | JSON (tool calling, streaming, context window) | Recorded to explain a fallback. |

### 3.3 Model invocations

| Field | Store | Type | Rule |
|---|---|---|---|
| `step_sequence`, `attempt` | S | int | Unique key with execution id. |
| `input_tokens`, `output_tokens`, `cached_input_tokens`, `reasoning_tokens` | S, T | int | Usage as reported by the adapter; `-1`/absent when unknown, never fabricated. |
| `estimated_cost`, `cost_currency`, `pricing_version` | S | numeric, text, text | Cost derived from usage × the pinned price table version; the table version is recorded so a later price change does not rewrite history. Telemetry carries the cost **aggregated** (metric), never per-request as a label. |
| `latency_ms`, `time_to_first_token_ms` | S, T | int | Measured by the adapter, not estimated. |
| `finish_reason`, `outcome`, `error_category`, `error_reason_code` | S, T | enum / text | Closed sets; safe as labels. |
| `request_payload_hash`, `prompt_segment_refs` | S | sha256, JSON | Hash plus references to classification-labelled segments; the raw prompt is **not** stored by default. |
| `decision_id` | S | uuid | CP-09 (and CP-12 when egress) decision reference. |
| `redacted_request_preview`, `redacted_response_preview` | S | text (capped) | Written only when classification ≤ Internal and payload capture is enabled for the organization; encrypted at rest otherwise. |
| `payload_encrypted` | S | bytea NULL | Full payload, envelope-encrypted, only when explicitly enabled; access requires CP-14 **and** an elevated permission. |

### 3.4 Tool invocations

| Field | Store | Type | Rule |
|---|---|---|---|
| `tool_id`, `tool_version` | S, T | uuid, text | The pinned version. |
| `tool_name`, `tool_side_effect_class` | S, T | text, enum | `ReadOnly`/`IdempotentWrite`/`NonIdempotentWrite`. |
| `invocation_key` | S | sha256 | Per [ADR-021](../../../architecture/adr/ADR-021-tool-invocation-and-idempotency.md); the deduplication and crash-recovery anchor. |
| `argument_hash`, `output_hash` | S | sha256 | Integrity; cheap to compare. |
| `argument_preview`, `output_preview` | S | text (capped) | Redacted, classification-suppressed; the only way arguments appear. |
| `destination_host`, `destination_scheme` | S, T | text | Host only, never full URL. Attribute, not label. |
| `request_bytes`, `response_bytes`, `truncated` | S, T | int, bool | Size accounting and truncation evidence. |
| `duration_ms`, `outcome`, `failure_category`, `failure_reason_code` | S, T | int, enum, enum, text | Closed sets. |
| `decision_id` | S | uuid | CP-11 (plus CP-12 when egress). |
| `classification_in`, `classification_out` | S | enum | Egress evidence. |

### 3.5 Authorization decision references

| Field | Store | Rule |
|---|---|---|
| `decision_id` | S | Governance `DecisionId`; the only handle needed for correlation. |
| `outcome` | S | `Allow`/`Deny`/`Indeterminate` as returned (Indeterminate recorded as received, treated as Deny). |
| `reason_code` | S | Governance stable reason code; never internal policy expression text. |
| `policy_set_version` | S, T | The policy set in force at evaluation; proves what rules applied. |
| `evaluated_at` | S | Timestamp of evaluation. |
| `checkpoint` | S, T | CP identifier from the [register](../security/authorization-checkpoints.md), for example CP-11. |
| `evaluated_for_user_ref` | S | Effective user id — recorded in the secure store only, never in telemetry. |

Orchestration persists **references**, never the decision object or the policy text ([Governance domain model](../../governance/domain-model.md): decisions are ephemeral, evidence is persisted). A decision is never re-evaluated to "explain" a historical trace: it is read back as recorded, because policy changes must not rewrite history.

### 3.6 Retrieval references

| Field | Store | Rule |
|---|---|---|
| `knowledge_snapshot_id` | S | The session's recorded knowledge visibility reference; not a permission cache. |
| `query_id`, `query_preview` | S | The query that produced candidates; preview redacted. |
| `candidate_count`, `authorized_count`, `denied_count` | S, T | Proof that filtering happened **before** context construction; safe as numeric attributes. |
| `chunk_refs` | S | Array of `{document_id, chunk_id, source_id, score, rank, citation_ref}` for the chunks actually included. |
| `denied_candidates` | S | Counts and reason codes only — never the denied chunk content, because storing it defeats the filtering it proves. |
| `decision_ids` | S | CP-10 decisions per candidate group. |

### 3.7 Timing, retries, errors, cancellation, approvals

| Field | Store | Rule |
|---|---|---|
| `started_at`, `completed_at`, `duration_ms` per step | S, T | Durable timestamps in the secure store; durations in both. |
| `attempt`, `retry_count`, `next_attempt_at` | S, T | Attempt number is an attribute; retries are counted in telemetry. |
| `error_category` | S, T | Closed set: `Authorization`, `Validation`, `Budget`, `Timeout`, `Dependency`, `Internal`, `Cancellation`, `Policy`. |
| `error_reason_code` | S, T | Stable code (e.g. `sub_budget_exhausted`), never a raw exception message. |
| `error_detail` | S | Exception type and a **sanitised** message; never a stack trace containing arguments. |
| `cancel_requested_at`, `cancel_reason`, `cancellation_epoch` | S, T | Epoch recorded so a trace shows which cancellation generation stopped the work. |
| `approval_request_id`, `approval_status`, `approver_user_ref`, `approval_resolution_decision_id`, `approval_waited_ms` | S | Approval evidence, redacted; see [human-approval.md](human-approval.md). |

### 3.8 Derived: the execution trace index

`orchestration.execution_trace_index` stores one row per emitted trace segment: `execution_id`, `root_execution_id`, `delegation_depth`, `trace_id`, `span_root_id`, `emitted_at`, `sampled`, `retention_expires_at` (30 days). It exists so a reviewer can join a secure record to a distributed trace without scanning the telemetry backend, and it is explicitly **not** authoritative for anything except that mapping.

## 4. Security rules

### 4.1 No raw secrets, ever

| Category | Rule |
|---|---|
| Provider credentials, API keys, bearer tokens | Never written to either store. Referenced by secret handle only. A secret value reaching the trace writer is a defect; the redaction engine masks it **and** increments `orchestration.redaction.secret_hits` so the defect is visible. |
| Tool input secrets | Fields marked secret in the tool schema are replaced with `[secret]` before any preview is produced. |
| URLs with credentials or query tokens | Only scheme and host are stored. |
| System instruction text | Stored as a **hash plus version reference** to the Agent Version; never copied into the trace (the version is immutable and retrievable under CP-02). |
| Retrieved content, document bodies | Never stored in the trace; only chunk references and scores. |
| Model output | Not stored raw by default; a redacted preview only under the conditions in section 4.3. |

### 4.2 Redaction at write time

Redaction runs in Orchestration **before persistence**, not at read time ([ADR-024](../../../architecture/adr/ADR-024-execution-trace-storage.md) alternative 3). The redaction engine is deterministic and has two inputs:

1. **Patterns** — secret-shaped values (long random tokens, `Authorization` headers, private key blocks, connection strings, credential-bearing URLs, payment-card and national-id shapes).
2. **Classification labels** — every prompt segment, tool argument field group and retrieval payload carries a classification; the engine applies the field policy for the destination classification.

Determinism matters: the same input must produce the same stored record on retry, otherwise a resumed step would write a different trace than the crashed attempt. The engine version is recorded on each record (`redaction_policy_version`) so an auditor can tell which rules produced a record.

### 4.3 Classification-based payload suppression

| Destination classification | Preview stored | Full payload |
|---|---|---|
| `Public` | Yes, capped | Never by default |
| `Internal` | Yes, capped | Only when the organization enables payload capture |
| `Confidential` | **No**; metadata only | Only when payload capture is enabled **and** the row is envelope-encrypted |
| `Restricted` | **No** | Never stored; metadata only, always |

Rules:

- Payload capture is an **organization opt-in** defaulting to off, configurable downward only by policy, and audited on change.
- Encrypted payload columns use application-level envelope encryption with a deployment-managed key; the key is never in the database ([security-architecture.md](../../../security/security-architecture.md): secret storage).
- Suppression is recorded as an explicit marker (`payload_suppressed = true`, `suppression_reason = classification`) so absence of a payload is distinguishable from a capture bug.
- Telemetry never receives even the preview: classification suppression applies to the secure store, and telemetry receives no payload at all.

### 4.4 Governance-protected trace access

| Operation | Checkpoint | Permission (proposed) | Notes |
|---|---|---|---|
| Read execution metadata and step list | CP-05 | `orchestration.execution.read` | No payload. |
| Read trace payloads and secure records | CP-14 | `orchestration.trace.read` | Resource `Execution` (trace). Deny/Indeterminate ⇒ 403/404; nothing decrypted, nothing returned. |
| Read an encrypted payload | CP-14 plus the elevated payload permission | `orchestration.trace.payload.read` (proposed) | Additional, separately grantable; every access audited with execution id, reviewer, purpose and byte count. |
| Read a delegation subtree | CP-14 | same | The subtree is read as a unit; a partial subtree is never returned when part of it is denied. |

Accesses to trace payloads are audited (security-architecture.md section 9: "Sensitive exports and trace payload access"). The audit record contains who, when, which execution, which permission and the decision id — not the payload.

### 4.5 Threat-model alignment

| Threat (from [threat-model.md](../../../security/threat-model.md)) | Control |
|---|---|
| Sensitive trace exposure | Metadata-first tracing; payload capture off by default; classification suppression; CP-14; encryption; 90-day retention. |
| Credential leakage | Pattern redaction at write; secret handles; no credentials in either store. |
| Cross-organization data access | Organization boundary in every trace query; organization id is a query predicate, never a label. |
| Trace as exfiltration path | Trace payload reads are audited and permissioned like an export; a trace cannot be queried across organizations. |

## 5. Relationship between the five artifacts

### 5.1 The model

| Artifact | Owns | Granularity | Primary key | Retention |
|---|---|---|---|---|
| Execution record | Orchestration | One row per execution | `execution_id` | 90 days |
| Steps and their invocation records | Orchestration | One row per step / per model or tool attempt | `(execution_id, step_sequence)` | 90 days |
| Application logs | Observability | Structured log events with ids | — | Per backend policy |
| Distributed traces | Observability | Spans organized in a trace tree | `trace_id` | Per backend policy |
| Metrics | Observability | Aggregated measurements | metric name + bounded labels | Per backend policy |

The secure execution record is the **source of truth**: a log line or a span describes an event, and the step row is the event. Correlating is one hop in either direction because every span carries `execution_id` and `step_sequence`.

### 5.2 Navigation

```text
execution_id ──> orchestration.agent_executions (authoritative)
     │                └── execution_steps ──> model_invocations / tool_invocations / checkpoints
     ├──> execution_trace_index.trace_id ──> telemetry trace tree (spans)
     └──> correlation_id ──> application logs (structured, redacted)
```

### 5.3 What belongs where

| Question | Answer from |
|---|---|
| "Did this execution succeed, and what were the steps?" | Secure record |
| "Which authorization decision allowed this tool call?" | Secure record (decision reference) |
| "Why was this request slow, and where did it spend time?" | Distributed trace + metrics |
| "How many executions failed today, by category?" | Metrics |
| "What happened at 14:03:22 in this process?" | Application logs |
| "What exactly was sent to the model?" | Secure record **only if** capture was enabled and the caller holds CP-14; otherwise the answer is "not recorded" |

The last row is deliberate: **the platform must be able to answer "not recorded" honestly**, rather than assembling a plausible prompt from a log line.

## 6. Span naming and attributes

### 6.1 Naming conventions

```text
{component}.{operation}                -- span name, lowercase, dot-separated, stable
orchestration.execution.run
orchestration.step.model_invoke
orchestration.step.tool_invoke
orchestration.step.retrieval
orchestration.step.delegation
orchestration.step.aggregation
orchestration.step.approval_wait
orchestration.checkpoint.write
orchestration.lease.claim
orchestration.lease.heartbeat
orchestration.cancel.propagate
agents.version.resolve
models.chat.complete
models.embedding.create
tools.invoke
knowledge.retrieve
retrieval.search
```

Rules:

- **Static names.** A span name never interpolates an id, a tool name, a model name, a file path or user input. Dynamic dimensions become attributes.
- One span per step; child spans for the external call it makes.
- The execution root span wraps the whole execution, including waits. A resumed segment starts a **new root span** linked to the previous one (`links`) rather than extending a span across a restart, because a span must not outlive its process.
- Delegation spans are parented across executions using **span links plus attribute** `delegation_id`; a child execution's root span is not a child span of the parent (it may run on another process long after the parent released its lease), so the tree is reconstructed from attributes and the `execution_trace_index`.

### 6.2 Required attributes on every span

| Attribute | Value |
|---|---|
| `execution.id` | uuid |
| `execution.root_id` | uuid |
| `delegation.depth` | int |
| `correlation.id` | text |
| `organization.ref` | **proposed**: a stable non-reversible deployment-local reference, or omitted; see P-2 |
| `agent.id`, `agent.version_id` | uuid |
| `step.sequence`, `step.kind` | int, enum |
| `service.name`, `service.version` | resource attributes |

### 6.3 GenAI semantic conventions — **Proposed**

The platform aligns with the OpenTelemetry GenAI semantic conventions for model spans, and marks the mapping **Proposed** throughout because those conventions are themselves still stabilising and several are explicitly in development.

| Hoshiv concept | GenAI semantic convention attribute (**Proposed**) | Note |
|---|---|---|
| Provider route | `gen_ai.system` | Bounded per deployment. |
| Model name | `gen_ai.request.model` | **Proposed** model-name policy: omit unless the deployment enables it, because a model name can reveal vendor/hardware of an air-gapped site. See Q-1. |
| Operation | `gen_ai.operation.name` (`chat`) | — |
| Input tokens | `gen_ai.usage.input_tokens` | As reported; absent if unknown. |
| Output tokens | `gen_ai.usage.output_tokens` | As reported. |
| Request settings | `gen_ai.request.temperature`, `gen_ai.request.max_tokens` | Numeric; no prompt content. |
| Finish reason | `gen_ai.response.finish_reasons` | Array of bounded strings. |
| Prompt and completion content | `gen_ai.input.messages`, `gen_ai.output.messages` | **Deliberately not emitted.** These carry payload and are prohibited by ADR-024. The secure record is the only place payload may live. |
| Tool calls in a model response | `gen_ai.tool.name`, `gen_ai.tool.call.id` | Name only; arguments never. |

Agents and tool spans have **no stable upstream convention** yet; the names in section 6.1 are Hoshiv conventions. When upstream stabilises an agent-tool convention, Hoshiv adds the upstream attributes alongside the Hoshiv ones rather than renaming, to keep dashboards stable.

## 7. Metric names and cardinality rules

### 7.1 Metric catalogue

| Metric | Type | Unit | Labels (bounded) |
|---|---|---|---|
| `orchestration.execution.start` | counter | — | `initiator_kind`, `status` |
| `orchestration.execution.complete` | counter | — | `terminal_status`, `failure_category` |
| `orchestration.execution.duration` | histogram | ms | `initiator_kind`, `terminal_status` |
| `orchestration.execution.active` | up-down counter | — | — |
| `orchestration.execution.queued` | gauge | — | — |
| `orchestration.iteration.count` | histogram | count | — |
| `orchestration.step.duration` | histogram | ms | `step_kind`, `outcome` |
| `orchestration.model.invocation` | counter | — | `outcome`, `provider_route` |
| `orchestration.model.tokens` | counter | tokens | `direction` (input/output), `provider_route` |
| `orchestration.model.cost` | counter | currency units | `provider_route` |
| `orchestration.tool.invocation` | counter | — | `tool_name` (cardinality-capped list), `outcome`, `failure_category` |
| `orchestration.authorization.decision` | counter | — | `checkpoint`, `outcome` |
| `orchestration.authorization.evaluate.duration` | histogram | ms | `checkpoint` |
| `orchestration.retrieval.candidates` | histogram | count | `outcome` |
| `orchestration.delegation.created` | counter | — | `modality` |
| `orchestration.delegation.rejected` | counter | — | `reason_code` |
| `orchestration.approval.pending` | gauge | — | `obligation_code` |
| `orchestration.approval.wait` | histogram | ms | `resolution` |
| `orchestration.approval.expired` | counter | — | `obligation_code` |
| `orchestration.execution.cancelled` | counter | — | `cancel_reason` |
| `orchestration.execution.leased`, `orchestration.execution.lease_lost` | counter | — | — |
| `orchestration.execution.recovered` | counter | — | `interrupted_stage` |
| `orchestration.execution.deadlettered` | counter | — | `failure_category`, `reason_code` |
| `orchestration.deadletter.unresolved` | gauge | — | — |
| `orchestration.redaction.secret_hits` | counter | — | — |

### 7.2 Cardinality rules

1. **No raw user data in labels.** No user id, membership id, email, prompt text, tool argument, document name, URL path or query string may ever be a label value.
2. **No unbounded identifiers in labels.** `execution_id`, `session_id`, `trace_id`, `correlation_id` and `delegation_id` are **span attributes only**; a metric labelled with an execution id creates one time series per execution and will destroy the backend.
3. **Enumerations must be closed and versioned.** Every label value comes from a code-owned enum; unknown values map to `other` rather than being passed through.
4. **Tool names are capped.** `orchestration.tool.invocation` uses a deployment-configured allowlist of at most 50 tool names; anything else is aggregated under `other`. An unbounded tool-name label is the most likely accidental cardinality explosion in this module.
5. **Fields that could identify a user are hashed.** Where support correlation is genuinely needed, `user_ref = SHA-256(deployment_salt || user_id)` truncated, and only as a span attribute, never a label.
6. **Cardinality budget.** Each metric has a documented maximum time-series count; the test suite asserts the configured maxima and fails the build if a new label multiplies them.

## 8. Logs

- Logs are **structured** (JSON) with `correlation_id`, `execution_id` and `trace_id` fields so they join to both stores.
- Logs carry the same redaction as traces: they are produced from the same sanitised event objects, so a logging call cannot bypass redaction by formatting an object that was never sanitised.
- Log **level** by event: `Information` for lifecycle transitions (execution created, step completed, approval raised), `Warning` for retries, suspensions and clamp warnings, `Error` for dead letters and unrecoverable states, `Debug` for stage detail — and nothing at `Debug` may contain payload.
- A prompt, tool argument set, tool output, document body or secret is a **log defect** if it appears at any level; the redaction test suite scans captured log output for canary secrets.

## 9. Retention and deletion

| Artifact | Retention (baseline) | Deletion behavior |
|---|---|---|
| Executions, steps, invocations | 90 days (configurable) | Soft delete then async purge |
| Trace index | 30 days | Purge by `retention_expires_at` |
| Dead letters | Until resolved | Excluded from the purge |
| Audit events | 1 year | Retained |
| Encrypted payloads | With the execution | Purge deletes the key reference, then the blob |
| Telemetry | Backend policy | Backend policy |

Deletion rules:

1. Purging an execution never deletes the Agent Version rows it referenced (enforced in application code, not FK — baseline section 8).
2. A purge of payload columns leaves the step and metadata rows until their own retention expires, so evidence of *what happened* outlives evidence of *what was said*.
3. Organization deletion (a deferred capability) will require a purge-by-organization procedure; the schema supports it because every row carries `organization_id`.

## 10. Testing

Mandatory scenarios:

1. **Canary secrecy** — a run with canary secrets in prompts, tool arguments, headers and tool output produces zero occurrences in secure previews, logs, spans and metrics.
2. **Write-time redaction** — the persisted row contains `[secret]`, not the value, proving redaction happened before persistence (inspect the table directly, not the API).
3. **Classification suppression** — a Confidential payload produces a record with `payload_suppressed = true` and no preview; Restricted produces metadata only.
4. **CP-14 access** — a reviewer without `orchestration.trace.read` receives 403/404 and the response contains no payload; the attempt is audited.
5. **Encrypted payload access** — reading an encrypted payload requires the elevated permission; a denied read decrypts nothing (verified by a spy on the crypto service).
6. **No payload in telemetry** — a trace exported through a test OTLP collector never contains prompt text, tool arguments or tool output; assert on the exported protobuf.
7. **Metric cardinality** — running 10 000 distinct executions produces time-series counts within each metric's documented maximum.
8. **No identifier labels** — a lint test enumerates every metric definition and fails on any label that is an identifier.
9. **Span naming stability** — span names across a full feature run match the documented list exactly (a snapshot test), including no interpolated ids.
10. **Trace correlation** — every secure record written inside a span carries the same `trace_id`; the index row maps `execution_id` to it.
11. **Restart segmentation** — after a crash, a resumed execution emits a new root span linked to the previous one, and the tree reconstructs from attributes.
12. **Delegation tree** — a depth-3 tree reconstructs from span attributes and `delegation_id`; child spans are not mis-parented across processes.
13. **Decision reference integrity** — a stored decision reference matches the Governance response exactly and is not re-evaluated when the trace is read after a policy change.
14. **Redaction determinism** — the same input redacted twice produces byte-identical output (required for idempotent step writes).
15. **Retention purge** — purge removes rows and payloads on schedule, leaves dead letters, and leaves referenced Agent Versions intact.

## 11. Proposed decisions and open questions

**Proposed**

- P-1: adoption of the OpenTelemetry GenAI semantic conventions as the attribute vocabulary for model spans, with `gen_ai.input.messages` and `gen_ai.output.messages` **explicitly never emitted**. Rationale: content attributes conflict with [ADR-024](../../../architecture/adr/ADR-024-execution-trace-storage.md).
- P-2: `organization.ref` as a deployment-local non-reversible reference (or omitted entirely) rather than the organization uuid in span attributes. Rationale: trace backends are often operated by a different team with broader access than the business data.
- P-3: the execution root span is re-created per resumed segment and linked, never extended across a restart. Rationale: spans must not outlive their process.
- P-4: delegation trees are reconstructed from attributes and the trace index, not from span parentage. Rationale: child executions may legitimately outlive their parent's process.
- P-5: `orchestration.trace.payload.read` as a distinct, separately grantable permission. Rationale: reading metadata and reading payload are different risk levels; bundling them forces over-granting.
- P-6: tool-name labels are allowlisted to at most 50 values with `other` aggregation. Rationale: prevents the single most likely cardinality explosion.
- P-7: Hoshiv tool/agent span names are added to by upstream conventions rather than renamed. Rationale: dashboard and alert stability.

**Open questions**

- Q-1: whether `gen_ai.request.model` should be emitted. A model name can reveal the vendor and possibly the hardware of an air-gapped deployment; a model name is also genuinely useful for latency attribution. Current default: emit only when `Telemetry:ExposeModelNames` is enabled.
- Q-2: whether per-request cost should ever be a histogram rather than a counter. Cardinality is acceptable for a histogram, but cost attribution per execution lives in the secure store; a histogram would duplicate it.
- Q-3: the exact split of the audit projection between Orchestration's events and Observability's audit store. ADR-024 assigns the projection to Observability; Orchestration owns the emission.
- Q-4: sampling policy for execution root spans. Tail-based sampling on error status is desirable; whether the deployment's collector supports it is a deployment decision, not an architectural one. Head sampling must never be allowed to drop the secure record, which is unsampled.

## 12. Related documents

- [Orchestration README](../README.md)
- [ReAct engine](react-engine.md) — the stages that emit spans
- [Multi-agent coordination](multi-agent-coordination.md) — the execution tree in traces
- [Human approval](human-approval.md) — approval evidence fields
- [Recovery and checkpointing](recovery-and-checkpointing.md) — leases, retries and dead letters in metrics
- [Tool invocation](tool-invocation.md) — invocation records and hashes
- [Authorization checkpoints](../security/authorization-checkpoints.md) — CP-05, CP-14 and the decision-reference fields
- [Orchestration domain model](domain-model.md) — the aggregate behind the secure records
- [Orchestration schema](../persistence/orchestration-schema.md) — the tables that hold the field catalogue
- [Execution identity](../security/execution-identity.md)
- [Module boundaries](../../../architecture/module-boundaries.md) — Observability ownership
- [Module contracts](../integration/module-contracts.md) — the contracts Orchestration consumes and the events Observability projects
- [Governance contracts](../../governance/contracts.md) — `AuthorizationDecision` fields recorded as references
- [Security architecture](../../../security/security-architecture.md), [Threat model](../../../security/threat-model.md)
- [ADR-020](../../../architecture/adr/ADR-020-durable-execution-leasing-and-checkpointing.md), [ADR-021](../../../architecture/adr/ADR-021-tool-invocation-and-idempotency.md), [ADR-024](../../../architecture/adr/ADR-024-execution-trace-storage.md)
