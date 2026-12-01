# Tool Invocation

## 1. Purpose and boundary

This document defines the contract boundary between **Orchestration** (which decides that a tool should be called and under what limits) and **Tools** (which owns tool definitions, schemas, adapters and invocation mechanics), and the full decision path that precedes any side effect.

The one rule that organises everything below:

> **A model-proposed tool call is a request. Orchestration validates it, Governance authorizes it, and only then does Tools execute it. No tool side effect occurs without a persisted Governance decision with `Outcome = Allow`.**

Module ownership is fixed by [module-boundaries.md](../../../architecture/module-boundaries.md):

| Concern | Owner | Never owned by Orchestration |
|---|---|---|
| Tool definition, version, JSON Schema, adapter implementation, security metadata | Tools | ✗ Orchestration never defines a schema |
| Which tools are permitted for an agent version | Agents (declarations) | ✗ |
| Whether this invocation is permitted now, for this principal | Governance (PDP) | ✗ Orchestration is a PEP only |
| Deciding that a call should happen and enforcing limits | Orchestration | — |
| Destination network policy, SSRF protection, credential selection | Tools infrastructure | ✗ |

Governance itself does not decide tool semantics; it decides **authorization**. Treating an agent capability declaration as a permission would be a design error: capability declarations narrow what an agent *may attempt*, they never grant what a user *may do*.

## 2. Boundaries and contracts

### 2.1 Idea: Orchestration does not invoke tools directly

Orchestration never performs network I/O, reads a tool secret, or parses a destination URL. It calls a single Tools contract and receives a typed outcome.

```csharp
// Tools module public contract (illustrative; owned by Tools, not by Orchestration).
public interface IToolCatalog
{
    Task<ToolDescriptor?> GetAsync(Guid toolVersionId, CancellationToken ct);
    Task<IReadOnlyList<ToolDescriptor>> ResolveForAgentVersionAsync(
        Guid agentVersionId, Guid organizationId, CancellationToken ct);
}

public interface IToolInvoker
{
    Task<ToolInvocationResult> InvokeAsync(ToolInvocationRequest request, CancellationToken ct);
}

public sealed record ToolInvocationRequest(
    Guid ToolVersionId,
    string OperationId,          // canonical operation within the definition
    string ArgumentsJson,        // already schema-validated by Orchestration
    string InvocationKey,        // deterministic idempotency key (§ 9)
    Guid ExecutionId,
    Guid StepId,
    Guid AuthorizationDecisionId, // proof of a prior Allow; Tools re-verifies existence and outcome
    TimeSpan Timeout,
    long MaxResponseBytes,
    ClassificationLevel MaxAcceptedClassification,
    Guid OrganizationId);

public sealed record ToolDescriptor(
    Guid ToolDefinitionId,
    Guid ToolVersionId,
    string Name,
    string Description,
    string InputSchemaJson,
    string? OutputSchemaJson,
    ToolSideEffectClass SideEffectClass,
    string TransportKind,          // e.g. "rest"
    bool SupportsCancellation,
    long MaxResponseBytes,
    ClassificationLevel MaxSealedClassification);

public enum ToolSideEffectClass { ReadOnly, IdempotentWrite, NonIdempotentWrite }
```

**Verification, not trust.** `AuthorizationDecisionId` is not a capability token that Orchestration can mint. Tools verifies with Governance that the referenced decision exists, belongs to this execution, is `Allow`, and has not been superseded by a revocation for the organization. A forged id fails at that verification. This closes the classic "PEP passed a bool" bypass.

**Contract constraints** (fixed by [tool-invocation ADR scope and module-boundaries.md](../../../architecture/module-boundaries.md) § 2):

- Contracts carry DTOs, never EF entities, never `IQueryable`, never provider SDK types.
- All methods are asynchronous and accept a `CancellationToken`.
- Errors are typed results, not exceptions across the boundary. An exception is a contract violation and is mapped to `AdapterFault`.
- Orchestration persists **its own** invocation record (`orchestration.tool_invocations`) keyed by the `InvocationKey`. Tools owns its own record; the two are reconciled by key, not by a foreign key.

### 2.2 Sequence of a single invocation

```mermaid
sequenceDiagram
    autonumber
    participant E as "ReAct Engine"
    participant LG as "Limits and detector"
    participant CAT as "ToolCatalog (Tools)"
    participant VAL as "Schema validator"
    participant PEP as "Governance PEP"
    participant DB as "orchestration.tool_invocations"
    participant INV as "IToolInvoker (Tools)"

    E->>LG: "candidate call from stage 7"
    LG->>LG: "tool-call limit, allowlist, repeated-call detector"
    LG-->>E: "admit or reject with observation"
    E->>CAT: "resolve descriptor for pinned version"
    CAT-->>E: "ToolDescriptor or not found"
    E->>VAL: "validate ArgumentsJson against InputSchema"
    VAL-->>E: "valid or validation error with pointer"
    E->>PEP: "tool.invoke on behalf of effective user"
    PEP-->>E: "AuthorizationDecision"
    alt "Deny or Indeterminate"
        E->>DB: "record Deny reference, no dispatch"
        E-->>E: "append tool_denied observation"
    else "Allow"
        E->>DB: "persist step with decision ref and InvocationKey"
        E->>INV: "InvokeAsync(request, cancellation token)"
        INV-->>E: "ToolInvocationResult"
        E->>E: "verify output schema, cap size, classify"
        E->>DB: "close invocation record, truncation and classification flags"
    end
```

## 3. The tool invocation decision path

```mermaid
flowchart TD
    A["Tool call intent from model"] --> B{"Tool name in pinned allowlist?"}
    B -- "No" --> B1["Reject: tool_not_permitted<br/>observation to model"]
    B -- "Yes" --> C{"Cumulative MaxToolCalls reached?"}
    C -- "Yes" --> C1["Failed budget_exhausted tool_calls"]
    C -- "No" --> D{"Per-iteration call cap reached?"}
    D -- "Yes" --> D1["Reject: iteration_cap<br/>observation to model"]
    D -- "No" --> E{"Same IntentSignature count threshold?"}
    E -- "Suppress" --> E1["Reject: repeated_call_suppressed<br/>observation to model"]
    E -- "Terminate" --> E2["Failed<br/>repeated_tool_call_no_progress"]
    E -- "Admit" --> F["Resolve ToolDescriptor"]
    F --> G{"Descriptor found and version pinned?"}
    G -- "No" --> G1["Reject: tool_version_unavailable"]
    G -- "Yes" --> H{"Arguments valid against JSON Schema?"}
    H -- "No" --> H1["Reject: validation error with JSON pointer path"]
    H -- "Yes" --> I["Governance tool.invoke evaluation"]
    I --> J{"Outcome"}
    J -- "Deny" --> J1["Record decision ref<br/>observation: tool_denied"]
    J -- "Indeterminate or PDP failure" --> J2["Fail closed to Deny<br/>execution Suspended"]
    J -- "Allow" --> K{"Requires human approval?"}
    K -- "Yes" --> K1["Create ApprovalRequest<br/>status WaitingForApproval"]
    K -- "No" --> L["Persist step, decision ref, InvocationKey"]
    L --> M{"Side-effect class"}
    M -- "ReadOnly" --> N["Invoke with timeout and cancellation"]
    M -- "IdempotentWrite" --> O["Invoke with InvocationKey and Idempotency-Key header"]
    M -- "NonIdempotentWrite" --> P["Invoke once, no automatic retry"]
    N --> Q{"Result"}
    O --> Q
    P --> Q
    Q -- "Success" --> R{"Output schema valid?"}
    R -- "Yes" --> S["Cap size, classify, redact, append observation"]
    R -- "No" --> S1["Discard output<br/>observation: tool_output_invalid"]
    Q -- "Timeout, read-only" --> T["Retry per matrix"]
    Q -- "Timeout, write" --> U["OutcomeUnknown<br/>execution Suspended"]
    Q -- "Transient error" --> T
    Q -- "Deterministic error" --> V["Observation or Failed"]
```

## 4. Discovery

Discovery is **bounded by the pinned agent version and the effective permissions of the caller**. Orchestration never lets the model enumerate the catalog.

1. **At execution start** (before the first iteration), Orchestration resolves the candidate tools: the intersection of
   - the pinned `AgentVersionId`'s tool bindings (Agents contract), and
   - the Tools definitions that are `Active` and belong to the organization (or are platform-provided and approved for it).
2. **The allowlist is frozen for the execution.** A tool published mid-execution is not added. This preserves reproducibility against the pinned agent version ([ADR-016](../../../architecture/adr/ADR-016-immutable-agent-versioning.md)).
3. **Only allowlisted tool schemas enter the prompt** (segment 3 of [react-engine.md](react-engine.md) § 7.1). The model never sees the full catalog, and never sees a tool it cannot be authorized to use. Rationale: exposing denied tools leaks the existence of capabilities and invites the model to request them.
4. **Capability narrowing is not authorization.** A tool in the allowlist is still subject to a Governance check on every single invocation, because the effective permissions of the user can change between iterations.

| Discovery output | Owner | Persisted |
|---|---|---|
| Frozen allowlist for the execution | Orchestration | `allowlisted_tool_version_ids` on the execution (digest + ids) |
| `ToolDescriptor` per allowlisted tool | Tools | Not persisted by Orchestration beyond a schema digest |
| Schema digest per tool version | Orchestration | `tool_schemas_digest` on the execution |

A descriptor that changes for the same `ToolVersionId` is a Tools integrity violation; Orchestration compares the digest at each resolution and fails closed on mismatch.

## 5. Schema validation

### 5.1 Dialect

Tool input and output schemas are JSON Schema **draft 2020-12**. This is a **Proposed** decision: draft 2020-12 is the current stable dialect, is the default of the mainstream .NET validator libraries, and supports `$defs`, `prefixItems` and `unevaluatedProperties` needed for precise closed-object validation. Open question: whether to allow draft-07 for third-party imported definitions; proposal is no, and to convert at import time.

### 5.2 Validation profile (the enforced subset)

Only the following keywords are accepted. A definition using anything else is **rejected at tool publish time** by Tools, not at invocation time.

- **Structure:** `type`, `properties`, `required`, `additionalProperties: false`, `$defs`, `$ref` (local only), `allOf`, `anyOf` (bounded), `oneOf` (bounded).
- **Scalars:** `enum`, `const`, `minimum`, `maximum`, `minLength`, `maxLength`, `pattern` (RE2-compatible, no backtracking constructs), `format` (a fixed allowlist: `date-time`, `date`, `uuid`, `uri`, `email`).
- **Collections:** `items`, `minItems`, `maxItems`, `uniqueItems`.

**Forbidden keywords and constructs** (rejected at publish):

- `$dynamicRef`, `$dynamicAnchor`, remote `$ref`, `$schema` other than 2020-12.
- `patternProperties`, `propertyNames`, `if/then/else`, `dependentSchemas` — unbounded evaluation cost and poor error attribution.
- Regex with nested quantifiers or lookbehind (ReDoS surface).
- `default` values that are applied by the validator. Defaults are **never applied by the platform**; a missing required field is a validation error. Rationale: implicit defaults make an invocation differ from what the model requested, which breaks auditability of side effects.

### 5.3 Schema size limits

| Limit | Default | Enforcement point |
|---|---|---|
| Maximum schema document size | 64 KiB | Tools publish time |
| Maximum nesting depth | 12 | Publisher |
| Maximum total properties across the schema | 512 | Publisher |
| Maximum `enum` size | 256 values | Publisher |
| Maximum combined schema bytes sent to the model for one execution | 48 KiB | Orchestration, stage 1 |
| Maximum validation time per invocation | 50 ms | Orchestration, at validation (measured, not merely configured) |

If the combined allowlisted schema bytes exceed 48 KiB, Orchestration **does not** silently drop tools. It fails the execution at stage 1 with `tool_schema_budget_exceeded`. Rationale: silently removing a tool changes the agent's behaviour without an audit trail.

### 5.4 Validation semantics

- Validation happens **before** authorization. A malformed request never reaches the PDP, so a Deny is never conflated with a validation error.
- The validator runs in a **bounded** mode: no external references, no network, a hard timeout, and a maximum node-visit budget. Exceeding the budget is a `ValidationFailed` with reason `validator_budget_exceeded`.
- The error returned to the model is deterministic and structural: a list of `(json_pointer, keyword, expected, actual_type)`. It never contains the schema source text or any internal path.

## 6. Input validation beyond the schema

Schema validity is necessary but not sufficient. After the schema passes, Orchestration applies the following.

| Check | Rule | On violation |
|---|---|---|
| Payload size | Serialized arguments ≤ `MaxToolInputBytes` (default 64 KiB) | `ValidationFailed: input_too_large` |
| Encoding | UTF-8, no NUL bytes, no unpaired surrogates | `ValidationFailed: invalid_encoding` |
| Destination binding | Any URL-shaped field must be either defined by the tool definition as a fixed destination, or matched against the destination allowlist resolved by Tools | `ValidationFailed: destination_not_allowed` |
| Secret material | Arguments must not contain values matching the configured secret-detection patterns (API keys, bearer tokens, PEM blocks) | `ValidationFailed: suspected_secret_in_arguments`, and a security event is recorded with the offending field path only |
| Classification | The aggregate classification of the arguments must not exceed the tool definition's `MaxSealedClassification` | Denied as an authorization failure, not a validation failure: the data is not permitted to leave |
| Numeric sanity | Values within the JSON number range representable as IEEE-754 doubles without precision loss | `ValidationFailed: precision_loss` |
| Idempotency key presence | Required for `IdempotentWrite` and `NonIdempotentWrite` | `ValidationFailed: missing_idempotency_key` |

**SSRF and private-address rules are Tools infrastructure's responsibility** (destination resolution, IP-range denial, DNS rebinding protection). Orchestration enforces only that the destination *was declared*, never that the destination is *reachable*. Splitting the responsibility this way keeps network policy in one module.

## 7. Governance authorization before execution

### 7.1 Request construction

Orchestration constructs the canonical Governance request. It never invents an authorization shape.

| `AuthorizationRequest` field | Value | Source |
|---|---|---|
| `UserId` | `ExecutionIdentity.EffectiveUserId` | [ADR-018](../../../architecture/adr/ADR-018-execution-identity-and-on-behalf-of-authorization.md) |
| `OrganizationId` | `ExecutionIdentity.OrganizationId` | Server-resolved |
| `MembershipId` | `ExecutionIdentity.EffectiveMembershipId` | Validated membership |
| `PermissionCode` | `tool.invoke` (**Proposed**, per baseline § 7) | Fixed |
| `Resource.ResourceType` | `"ToolVersion"` | Fixed |
| `Resource.ResourceId` | `ToolVersionId` | Pinned |
| `Resource.OrganizationId` | Organization | Fixed |
| `Resource.ResourceVersion` | Tool version number | Pinned |
| `Environment.Purpose` | `"tool.invoke"` | Fixed |
| `Environment.ExecutionMode` | `"Interactive"` or `"Background"` | Pins |
| `Environment.RequestedAt` | Now (UTC) | Server clock |
| `Environment.CorrelationId` | `ExecutionId`-derived trace id | Fixed |

The **agent and execution** are carried as additional scope attributes in the environment's correlation, not as the subject. The agent is a resource; the user is the subject.

### 7.2 Decision handling

| Governance outcome | Action | Execution status effect |
|---|---|---|
| `Allow` | Persist `AuthorizationReference` on the step; dispatch | None |
| `Deny` | Do not dispatch. Persist the reference on the step; append `tool_denied` (public reason code only) as an observation | None — the loop continues so the model can try a permitted alternative |
| `Indeterminate` | Treated as Deny (Deny-Overrides; [ADR-010](../../../architecture/adr/ADR-010-deny-overrides.md)) | None |
| PDP unreachable / timeout > 2 s | Fail closed | `Suspended` |

### 7.3 What Orchestration persists

Only a reference: `DecisionId`, `Outcome`, `ReasonCode`, `PolicySetVersion`, `EvaluatedAt`. It never persists a policy expression, and it never exposes internal policy detail to the model or to the client.

### 7.4 Decision freshness

A decision authorizes **one** invocation attempt, not a window of retries.

- **Ordering.** The decision reference is committed to the step row *before* dispatch. A crash after commit but before dispatch leaves an authorized-but-unexecuted step.
- **Validity window (Ruling — Lead, accepted).** A persisted Allow may be reused after a crash only if **all** of the following hold; otherwise authorization is re-evaluated:
  1. the step had not been dispatched;
  2. the decision is younger than `DecisionMaxAge = 60 s`;
  3. no Governance revocation epoch change has been observed for the organization since `EvaluatedAt` (baseline § 7);
  4. the operation fingerprint is identical to the one that was authorized.
- **Never across a revocation epoch change.** A persisted Allow is **never** reused once the organization's revocation epoch has advanced past the decision's `EvaluatedAt`, regardless of elapsed time. The same predicate rejects a decision whose `PolicySetVersion` is no longer the active published set. There is no exception to this rule.
- **Never for a different operation fingerprint.** A persisted Allow is scoped to exactly one `(tool_version_id, operation_id, IntentSignature)` triple. It is never reused for a different tool, a different operation, or the same tool with different arguments. A decision is evidence about one specific request, not a grant over a resource.
- **Retries (Ruling — Lead, accepted).** Each retry of a dispatched invocation re-evaluates authorization. Rationale: a retry occurs seconds to minutes later and the user's permissions may have changed; re-evaluating is cheap relative to a wrong side effect. The re-evaluation reuses the *InvocationKey* (so the destination de-duplicates) but never reuses the *decision*. The open question on same-second retry caching is settled as "no"; the only bounded exception is a retry of a connection-establishment failure that provably never reached the destination, which re-evaluates and, if it returns Allow, proceeds.
- **Approval.** A call requiring human approval is authorized twice: once by Governance at the moment of the request (to check the user may request this tool), and again after approval is granted (to check the approver's authority and that the user's permission still holds). See [human-approval.md](human-approval.md).

### 7.5 Why this is not agent capabilities

The baseline states that an agent's capabilities are explicit and bounded, and never grants permissions beyond the invoking principal. The two checks are **both** required and are not interchangeable:

- **Capability** (Agents module, computed by Orchestration into the frozen allowlist) answers: *may this agent version ever attempt this tool?*
- **Authorization** (Governance PDP) answers: *may this human, in this organization, right now, invoke this tool version?*

A capability declaration without a PDP evaluation is a permission bypass. A PDP evaluation without a capability declaration lets a user drive an agent outside its declared scope.

## 8. Timeout

Timeout is enforced at **two levels**, and both are required.

| Level | Default | Owner | Behaviour |
|---|---|---|---|
| Invocation timeout (`Timeout` in the request) | 30 s | Orchestration sets, Tools enforces | Tools must return or cancel by this deadline |
| Transport-level per-attempt timeout | 15 s | Tools infrastructure | Shorter, so a slow attempt surfaces as a retryable attempt rather than the whole invocation |
| Cancellation grace after timeout | 5 s | Tools infrastructure | Best-effort cancellation, then the call is abandoned and its outcome recorded as unknown |
| Maximum invocation timeout | 120 s | Fixed ceiling | An agent version cannot request more |
| Remaining execution duration | `MaxExecutionDuration` (300 s) | Orchestration | A tool timeout is clamped to the remaining execution budget |

**Clamping rule.** `effectiveTimeout = min(requestedTimeout, maxInvocationTimeout, remainingExecutionDuration)`. If the result is below 1 s, the invocation is not dispatched and is rejected with `insufficient_execution_budget`.

**Timeout and unknown outcome.** A timeout does **not** mean "no side effect". For `ReadOnly` no side effect is possible; for `IdempotentWrite` a retry is safe; for `NonIdempotentWrite` the outcome is unknown and the invocation is closed as `OutcomeUnknown` (see § 10.3).

## 9. Cancellation

1. **Propagation.** The `CancellationToken` passed to `InvokeAsync` is linked to the execution's cancellation token and to the timeout token. One link, one place.
2. **Cooperative contract.** `ToolDescriptor.SupportsCancellation` declares whether the adapter can cancel an in-flight request. An adapter that declares `false` must still return within the timeout; the token only tells it to stop early.
3. **Guarantee level.** Cancellation is **best effort** and never a correctness guarantee. The platform must assume any dispatched write tool either completed, partially completed or did not start.
4. **Recorded state.** A cancelled invocation is closed with one of `CancelledBeforeDispatch`, `CancelledUnknownOutcome`, `CompletedBeforeCancellation`. The execution can only move to `Cancelled` after every in-flight invocation has one of these terminal records.
5. **Idempotent reconciliation.** For `IdempotentWrite`, the unknown-outcome case can be reconciled by re-invoking with the same `InvocationKey`. For `NonIdempotentWrite` it requires an operator decision ([execution-lifecycle.md](execution-lifecycle.md) T-29).

## 10. Idempotency keys

### 10.1 InvocationKey derivation

```text
InvocationKey = base32( SHA-256(
      execution_id                      // 16 bytes
   || step_sequence                     // 4 bytes, big-endian
   || invocation_index_within_step      // 2 bytes, for multi-call steps
   || "\u001f" || tool_definition_id
   || "\u001f" || IntentSignature       // canonical argument fingerprint from react-engine § 11.1
) )
```

**Properties.**

| Property | Why it holds |
|---|---|
| **Deterministic** | The same logical call in the same step position always derives the same key, including after a crash and restart |
| **Unique per logical call** | `step_sequence` + `invocation_index` distinguish parallel calls of the same tool with different arguments |
| **Stable across retries** | A retry of the same logical call reuses the key, so a destination that honours `Idempotency-Key` de-duplicates |
| **Different for a genuine model repeat** | A repeated model request lands at a new `step_sequence`, producing a different key. Rationale: the model asked twice; the destination is entitled to see two requests, subject to the repeated-call detector |

The key is at most 52 characters (base32 of 32 bytes) and contains only RFC 4648 base32 characters, so it is safe as an HTTP header value.

### 10.2 Transmission

The key is sent to the destination as the `Idempotency-Key` header **without modification** for `IdempotentWrite` and `NonIdempotentWrite`. For `ReadOnly` it is recorded locally and may be sent as a cache hint. The destination's idempotency support is declared in the tool definition; a destination that does not support the header must be classified `NonIdempotentWrite` (a definition claiming `IdempotentWrite` without a destination idempotency contract is rejected at publish).

### 10.3 Local de-duplication

`orchestration.tool_invocations` has a unique index on `(execution_id, invocation_key)`. A second insert of the same key returns the existing record and does not re-execute — this is the crash-recovery path, not a retry path.

## 11. Retry safety matrix by side-effect class

The side-effect class is a property of the **tool definition**, set when the tool is published and reviewed as part of the tool's security metadata.

| Class | Definition | Automatic retry | On timeout / unknown outcome | On 429 / 5xx | Max attempts |
|---|---|---|---|---|---|
| **`ReadOnly`** | No state change at the destination. Safe to repeat arbitrarily. | **Yes**, any transport or timeout failure | Retry; no reconciliation needed | Retry with backoff, honouring `Retry-After` | 3 |
| **`IdempotentWrite`** | Creates or updates state such that repeating with the same `InvocationKey` is equivalent to one application. Destination honours idempotency semantics. | **Yes**, reusing the same `InvocationKey` | Retry with the same key; if the destination reports a conflict, read back and treat as success | Retry with backoff | 2 |
| **`NonIdempotentWrite`** | Appends, sends, charges, deletes or otherwise cannot be safely repeated. | **No.** A dispatched call is never automatically retried | `OutcomeUnknown`; execution `Suspended`; reconciliation or operator decision required | **Not retried** if the request reached the destination; retried once only if the connection was never established | 1 |

### 11.1 How the class is determined

The class is **declared** and **verified**:

- Declared in the tool definition at publish time.
- Reviewed as security metadata; a `ReadOnly` declaration for a tool that visibly performs writes is a definition defect.
- Enforced by Orchestration from the `ToolDescriptor` it resolved. The model cannot influence the class, and the request does not carry it.

**Conservative default.** A tool whose class is undeclared or whose declaration cannot be parsed is treated as `NonIdempotentWrite`. Rationale: the cost of a wrong retry of an append or send is far higher than the cost of an unexecuted read.

### 11.2 The "never established" exception

The only automatic retry permitted for `NonIdempotentWrite` is when the transport proves the request never left the host: DNS resolution failure, connection refused, or TLS handshake failure **before any request byte was written**. These are classified `NotDispatched` rather than `Timeout`. An HTTP status of any kind, or a timeout after the request was written, means the request may have been applied.

### 11.3 Retry budget interaction

Every attempt consumes the same `ToolCall` budget unit as the first attempt only once; attempts of the same logical invocation do not each consume a call. Rationale: `MaxToolCalls` bounds model-driven breadth, not transport resilience. A separate `MaxToolAttemptsTotal = 3 × MaxToolCalls` bounds the pathological case.

## 12. Output handling: size limits and truncation

### 12.1 Limits

| Limit | Default | Enforcement point | Behaviour on breach |
|---|---|---|---|
| `MaxResponseBytes` (per invocation) | 262 144 (256 KiB) | Tools (hard stream cut) **and** Orchestration (independent re-check) | Truncated at the byte boundary with `truncated = true` |
| `MaxResponseBytes` ceiling | 1 MiB | Fixed ceiling at publish time | Definition rejected at publish if it requests more |
| `MaxResponseItems` | 1000 | Orchestration, after JSON parse | Array truncated; `truncated = true`, `truncation_reason = item_limit` |
| `MaxOutputDepth` | 32 | Orchestration, after parse | Documents that fail are rejected as `OutputSchemaInvalid` |
| `MaxPromptSegmentBytes` | 32 KiB | Orchestration, before appending | Truncated for the prompt; the full record remains in `tool_invocations` |
| Response parse time | 100 ms | Orchestration | `OutputParseTimeout`; output discarded |

### 12.2 Truncation rules

- **Byte-level truncation must preserve validity.** The transport cut happens at the byte limit; Orchestration then attempts a JSON parse. If the truncated payload is not parseable it is **discarded**, not passed on as a partial blob, and the model receives `tool_output_invalid` with `reason = truncated_unparseable`.
- **Structure-aware truncation.** When the parsed output exceeds `MaxResponseItems` or `MaxPromptSegmentBytes`, Orchestration truncates the *largest arrays* first, preserving object keys and scalar fields. The truncation is recorded with a marker object: `{"_truncated": true, "omitted_items": n, "reason": "..."}`. The model must see that it is looking at an incomplete projection.
- **No silent truncation.** Every truncated observation carries an explicit flag into the context and into the trace.
- **Truncated output is never treated as a valid business result** for a field that the output schema marks required, unless the schema explicitly permits absence. A required field lost to truncation makes the output `OutputSchemaInvalid`.
- **Full output retention.** The untruncated output is retained in `orchestration.tool_invocations` subject to the retention and encryption rules of § 13, so that an incident can be investigated even when the model saw only a projection.

## 13. Sensitive output handling and classification propagation

### 13.1 Classification of tool output

A tool invocation has two classification inputs and one output:

| Element | Source | Rule |
|---|---|---|
| **Input classification** | Maximum classification across the argument segments | Determines egress eligibility (§ 13.4) |
| **Declared output classification** | Tool definition's `MaxSealedClassification` | The highest classification this tool is permitted to return |
| **Effective output classification** | `max(declared_output, input_classification)` unless the tool declares an explicit *lowering* contract | Conservative inheritance: output can never be less restricted than what was sent, absent an authorized declassification |

**Conservative inheritance is the default.** The security architecture states that classification is inherited conservatively and a chunk must not become less restricted than its source. The same rule applies to tool output: a tool that reads Confidential content does not return Public content.

**Declassification.** A tool may declare an output classification lower than the input classification only if a Governance declassification policy authorizes it for that tool version and organization. Orchestration then records a decision reference for the lowering. Without one, the lowering is ignored.

**Exceeding the declared maximum.** If the tool returns content that the security metadata marks above `MaxSealedClassification` — for example an adapter that detects credential-like content — the output is **quarantined**: not appended to the context, the invocation closed as `OutputQuarantined`, and a security event recorded. The model proceeds without that observation.

### 13.2 Propagation into the execution

1. The observation's classification is recorded on the tool step and on the `ToolObservations` prompt segment.
2. The aggregate classification of the next prompt (maximum across segments) rises accordingly.
3. The egress evaluation for the next model call uses that aggregate. A tool that returns Confidential content can therefore block a remote-model route that was previously allowed.
4. The final assistant message inherits the maximum classification of the context that produced it.

### 13.2.1 Access to the stored invocation record

Tool arguments and tool output are protected payloads. Reading them is a **separate authorization** from reading the execution:

| Access | Checkpoint | Permission code (**Proposed**) | Discloses |
|---|---|---|---|
| Execution metadata, status, step list | CP-05 | `orchestration.execution.read` | No payload; digests and classifications only |
| Tool arguments, response payload, error body | CP-14 | `orchestration.trace.read` | Protected payloads |

CP-14 is always preceded by a CP-05 evaluation for the same execution; a Deny at CP-05 short-circuits CP-14 and both decisions are recorded. The `response_payload` column of `orchestration.tool_invocations` is never returned by a CP-05 read.

### 13.3 Redaction

Before any tool output or error text is written to a trace, a log or the prompt:

- Apply the configured redaction patterns (bearer tokens, API keys, PEM blocks, connection strings, email/phone patterns where policy requires).
- Redaction is **pattern-based and structural**, applied to both successful output and error bodies. It is a mitigation, not a guarantee.
- Redaction is recorded as a fact (`redaction_applied = true`, count), never as the redacted content itself.
- **Encryption at rest.** Payload columns storing tool input or output with classification ≥ Internal are application-level envelope-encrypted, per the baseline.

### 13.4 Egress interaction

A tool call is an egress path. Before dispatch, if the input classification exceeds what the tool definition's destination is approved to receive, the call is **denied as an authorization failure** — not as a validation failure — and the decision reference records the reason. The destination approval and data-residency rules are Governance's; Orchestration supplies the classification and the destination identity.

## 14. Model-generated code never executes in the host process

> **Fixed rule.** No code generated or parameterised by a model — a script, an expression, a query language fragment, a shell command, a template, or a payload intended for an interpreter — is executed inside the Hoshiv host process, its worker process, or any process on the same trust boundary.

| Prohibited | Permitted alternative |
|---|---|
| "Call this URL with this script" | A published `ReadOnly` REST tool with a fixed operation id and schema-limited parameters |
| Model-authored SQL | A tool that exposes a parameterised, pre-approved query |
| Model-authored shell or Python passed to a sandbox | Not supported in V1 |
| Model-authored expressions evaluated by the platform | A typed, allowlisted condition set evaluated by deterministic code |
| Model-authored templates rendered with platform context | Fixed output contracts |
| Model-authored code sent to a remote code-execution service | Out of scope; would require its own egress, classification and security review |

**Boundary rules that make the prohibition enforceable:**

1. **Tools are the only action surface.** The only way any model-influenced input reaches an external system is through a published `ToolDescriptor` with a closed JSON Schema. The tool definition fixes the operation; the model supplies only validated parameter values.
2. **No dynamic code loading.** Orchestration and Tools contain no `eval`, no expression compiler, no dynamic assembly loading, and no plugin loading from untrusted paths.
3. **Out-of-process by design.** A tool adapter that genuinely needs to execute third-party code must run **outside** the host process, behind a narrow process or network boundary with its own resource limits, credential isolation and egress policy — and it would require a separate security review and ADR before being introduced. V1 has no such tool.
4. **The REST tool is declarative.** The MVP's single REST tool adapter maps a fixed operation to an HTTP request template whose variable slots are schema-validated scalars. The URL host is fixed by the definition, never by the model.

This rule is consistent with the security architecture's assumption that model output can be malicious and with the offline requirement that runtime behaviour must not depend on acquiring executable assets.

## 15. Invocation record

`orchestration.tool_invocations` holds one row per logical invocation:

| Column group | Columns | Notes |
|---|---|---|
| Identity | `id`, `execution_id`, `step_id`, `invocation_key`, `invocation_index` | Unique on `(execution_id, invocation_key)` |
| Target | `tool_definition_id`, `tool_version_id`, `side_effect_class`, `schema_digest` | Scalar UUIDs, no FK |
| Request | `arguments_digest`, `intent_signature`, `input_classification`, `destination_identity` | Digest only; raw arguments stored only when classification permits, encrypted |
| Authorization | `authorization_decision_id`, `authorization_outcome`, `authorization_reason_code`, `policy_set_version`, `authorized_at` | Reference only |
| Outcome | `result_kind`, `http_status_class`, `duration_ms`, `attempt_count`, `output_bytes`, `output_truncated`, `truncation_reason`, `output_classification`, `redaction_applied` | |
| Payload | `response_payload` (encrypted, nullable), `response_digest` | Payload may be dropped at retention |
| Audit | `created_at`, `completed_at`, `organization_id` | |

**Never stored:** tool secrets, authorization headers, raw credentials, or the destination's TLS material. Orchestration never sees a tool credential; credential selection is Tools' responsibility.

## 16. Failure summary

| Failure | Actor sees | Model sees | Execution status |
|---|---|---|---|
| Tool not in allowlist | `tool_not_permitted` in trace | `tool_not_permitted` observation | Unchanged |
| Schema validation failure | Validation pointer in trace | Structured validation error | Unchanged |
| Governance Deny | Decision reference | `tool_denied` with public reason code | Unchanged |
| Governance unavailable | `pdp_unavailable` | — | `Suspended` |
| Tool definition withdrawn mid-execution | `tool_version_unavailable` | `tool_not_permitted` | Unchanged |
| Timeout, `ReadOnly` | `tool_timeout` | `tool_timeout` after retries | Unchanged, or `Failed` |
| Timeout, `NonIdempotentWrite` | `outcome_unknown`, alert | `tool_outcome_unknown` | `Suspended` |
| Output schema invalid | `output_schema_invalid` | `tool_output_invalid` | Unchanged |
| Output quarantined (classification) | Security event | Nothing | Unchanged |
| Adapter fault | `adapter_fault` | `tool_adapter_fault` | Unchanged, or `Failed` |
| Idempotency conflict | `conflict`, reconciled | Success after read-back | Unchanged |

## 17. Testing

| Test | Type | Asserts |
|---|---|---|
| Unauthorized tool invocation is denied before network execution | integration (AC-08) | No request reaches the test destination; decision reference persisted |
| Model requests a tool outside the pinned allowlist | integration | `tool_not_permitted`; no PDP call is even made for the denied tool |
| Forged `AuthorizationDecisionId` | integration | Tools rejects it; no execution |
| Schema with a forbidden keyword | unit | Rejected at publish, not at invocation |
| Regex DoS payload | unit | Validation completes within the 50 ms budget or fails as `validator_budget_exceeded` |
| Default values are not applied | unit | Missing required field fails even if the schema has a `default` |
| Oversized response | integration | Byte cap enforced at 256 KiB; model sees `_truncated` marker |
| Truncated JSON is discarded, not passed on | unit | `truncated_unparseable` |
| `NonIdempotentWrite` timeout | integration | `OutcomeUnknown`; no second request observed at the destination |
| `NonIdempotentWrite` connection refused | integration | `NotDispatched`; one retry allowed |
| `IdempotentWrite` retry reuses the key | integration | Destination sees the same `Idempotency-Key` |
| InvocationKey determinism across restart | unit | Same execution and step position derive the same key |
| Classification propagation | integration | A Confidential tool output blocks a Public-only model route on the next iteration |
| Declassification without policy ignored | integration | Output classification is not lowered |
| CP-05 read does not disclose tool payload | authorization | A caller with only `orchestration.execution.read` receives digests, never `response_payload` or arguments |
| CP-14 read requires CP-05 first | authorization | A CP-14 request without CP-05 is denied; both decisions recorded |
| Cancellation mid-invocation | integration | Terminal record written; no retry; execution reaches `Cancelled` only after the record exists |
| No host code execution path | architecture test | Forbidden API scan (`Process.Start`, dynamic compilation, script engines) across Orchestration and Tools |

## 18. Related documents

- [react-engine.md](react-engine.md) — stages 7 to 11 that produce and consume tool calls.
- [execution-lifecycle.md](execution-lifecycle.md) — `WaitingForTool` transitions.
- [domain-model.md](domain-model.md) — invariants I-09 (no side effect without a persisted Allow).
- [tools-integration.md](../integration/tools-integration.md) — the Tools contract detail.
- [governance-integration.md](../integration/governance-integration.md) — PEP wiring and the decision reference format.
- [authorization-checkpoints.md](../security/authorization-checkpoints.md) — the complete checkpoint list.
- [prompt-injection-defense.md](../security/prompt-injection-defense.md) — the injection model behind § 6 and § 14.
- ADR-0007(../../../architecture/adr/0007-governance-enforcement.md), [ADR-010](../../../architecture/adr/ADR-010-deny-overrides.md), [ADR-018](../../../architecture/adr/ADR-018-execution-identity-and-on-behalf-of-authorization.md).
