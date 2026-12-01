# ReAct Execution Engine

## 1. Purpose and position

The ReAct engine is the code-driven loop that turns one `AgentExecution` into a sequence of reason → act → observe iterations until the execution terminates. It lives in `Hoshiv.Orchestration.Application` and is durable, cancellable, replayable and limit-bounded.

It is not an LLM agent framework handed to the model. **The loop is the controller; the model is a bounded, untrusted decision source.** The model proposes; the engine validates, authorizes, limits and executes.

The 14 ordered stages of one iteration are fixed by [ADR-019](../../../architecture/adr/ADR-019-react-engine.md). This document adds the enforcement detail, limits, retry policy, repair policy and context-assembly strategy.

## 2. The 14-stage cycle

```mermaid
sequenceDiagram
    autonumber
    participant W as "Worker (lease holder)"
    participant E as "ReAct Engine"
    participant G as "Governance PEP"
    participant R as "Retrieval"
    participant M as "Models"
    participant T as "Tools"
    participant DB as "orchestration schema"

    W->>E: "claim execution (fencing token)"
    E->>DB: "S1 read assembly inputs and checkpoint"
    E->>E: "S2 validate current state"
    E->>G: "S3 authorize continuation"
    G-->>E: "Allow or Deny plus DecisionId"
    opt "capability requires knowledge"
        E->>R: "S4 retrieve authorized context"
        R-->>E: "chunks and citations"
    end
    E->>DB: "reserve tokens and cost"
    E->>M: "S5 invoke model"
    M-->>E: "response or error"
    E->>DB: "settle usage"
    E->>E: "S6 parse typed result"
    E->>E: "S7 detect tool-call intents"
    E->>E: "S8 validate against tool schemas"
    E->>G: "S9 authorize each tool call"
    G-->>E: "Allow or Deny plus DecisionId"
    E->>DB: "persist step and authorization reference"
    E->>T: "S10 execute approved tools"
    T-->>E: "output or failure"
    E->>E: "S11 append tool results as untrusted data"
    E->>E: "S12 continue-loop decision against limits"
    alt "final response"
        E->>E: "S13 produce final response"
    else "another iteration"
        E->>E: "increment iteration counter"
    end
    E->>DB: "S14 persist state checkpoint and trace refs"
```

## 3. Ordered algorithm table

Every stage has a fixed enforcement responsibility. "Limit check" means the stage may abort the execution, terminating it as `Failed` with `reason_code = budget_exhausted` (wall-clock expiry terminates as `TimedOut`); "Authz" means the stage records a Governance decision reference before the protected action.

| # | Stage | Input | Output | Limit check | Authz | Persisted record | Failure class on error |
|---|---|---|---|---|---|---|---|
| 1 | Assemble execution context | Pins, budget, history window, prior tool results | `PromptAssembly` (labelled segments) | `MaxContextTokens` | — | `context_digest`, segment classification summary | `Failed` (assembly error) |
| 2 | Validate current execution state | Execution row, checkpoint, cancellation epoch | Valid or typed abort | — | — | — | `Cancelled` if epoch changed |
| 3 | Authorize continuation | `ExecutionIdentity`, pins | `AuthorizationReference` | — | `agent.execute` | `authorization_decision_id` on the iteration step | `Suspended` on Governance timeout |
| 4 | Retrieve knowledge (conditional) | Query, filters, `KnowledgeSnapshotId` | Authorized chunks + citations | `MaxRetrievedChunks` | `knowledge.retrieve` | `retrieval_trace_ref`, chunk ids, decision ids | `Suspended` (Retrieval unavailable); empty context on Deny |
| 5 | Invoke model | `PromptAssembly`, `ModelProfileVersionId` | Raw provider response, usage | `MaxIterations`, `MaxTotalTokens`, `MaxEstimatedCost`, `MaxModelAttempts` | `model.use.external` (egress) | `model_invocations` row, usage ledger entries | `Suspended` (dependency) or `Failed` (model) |
| 6 | Parse model response | Raw response, adapter capability declaration | `TypedModelResult` (`FinalAnswer` / `ToolCalls` / `Malformed`) | `MaxRepairAttempts` | — | `parse_outcome` | Bounded repair, then `Failed` |
| 7 | Detect tool-call intents | `TypedModelResult` | `ToolCallIntent[]` | `MaxToolCallsPerIteration` | — | Intents on the step | Repair path of stage 6 |
| 8 | Validate tool requests | Intents, Tools schemas | Validated calls / rejected calls | `MaxToolCalls` (cumulative) | — | `validation_outcome` per intent | Rejected calls become observations, not failures |
| 9 | Authorize tool execution | Validated calls | `AuthorizationReference` per call | — | `tool.invoke` | `authorization_decision_id` per tool step, **before** dispatch | Deny yields a denial observation to the model |
| 10 | Execute approved tools | Validated, authorized calls | Outputs / failures | Tool timeout, output cap, repeated-call detector | — | `tool_invocations` rows, invocation keys | Per retry safety matrix |
| 11 | Append tool results | Outputs, classifications | Context segments marked **untrusted data** | `MaxContextTokens` | — | Digest, classification | Truncated / redacted observation |
| 12 | Continue-loop decision | Counters, limits, intents | `Continue` or `Terminate` | All remaining limits re-checked | — | Loop counter snapshot in checkpoint | `Failed` (`budget_exhausted`) |
| 13 | Produce final response | Final answer text, citations | Response DTO, message payload | — | — | Completion step | Never reached without a parsed final answer |
| 14 | Persist state and trace | Everything above | Committed state | — | — | Step row, checkpoint, ledger settle, outbox events | Retried by the pump |

### 3.1 Stage-level notes

- **Stage 1** computes the window; it does not spend tokens. It produces a `PromptAssembly` whose token count is estimated and recorded. The authoritative check is at stage 5.
- **Stage 3** is a mandatory authorization stage, not a model obligation ([ADR-019](../../../architecture/adr/ADR-019-react-engine.md)). If it returns Deny, the execution moves to `Suspended` only when the cause is a transient PDP failure; a substantive Deny moves to `Failed`.
- **Stage 4 runs only when the pinned Agent Version declares a knowledge capability.** Retrieval performs ACL and classification filtering before the candidate set reaches the engine. The engine never filters ACLs itself and never sees a candidate that failed the filter.
- **Stage 6 must never be skipped.** A model response that cannot be parsed into the typed result is not treated as a final answer.
- **Stage 9 precedes stage 10 with a durable ordering.** The authorization reference is written to the step row and committed before the tool is invoked. A crash between them leaves an authorized-but-not-executed step; recovery may execute it under the same decision reference only within the decision validity window ([tool-invocation.md](tool-invocation.md) § 7.4).
- **Stage 11** appends tool output as delimited data with an explicit untrusted marker. It is never rendered into an instruction segment.

## 4. The iteration loop

```text
iteration = 0
loop:
    iteration += 1
    check MaxIterations(iteration)            -> Failed (budget_exhausted, limit=iterations)
    check MaxExecutionDuration(elapsed)       -> TimedOut
    observe cancellation epoch                -> Cancelled
    run stages 1..14
    if stage 13 produced a final response:    -> Completed
    if stage 12 returned Terminate:           -> Failed (budget_exhausted) or TimedOut
    else: continue
```

**Iteration definition (fixed).** One iteration is exactly one model invocation (stage 5) together with its subsequent tool executions (stages 7–11). It ends when either the model produced a final answer, or at least one tool result has been appended and the loop is ready to reason again. A model call that produces neither a final answer nor a tool call does not consume a new iteration beyond the repair attempts it costs (§ 10).

**Where the loop state lives.** The counter, the last committed sequence and the observable observation set are persisted in `orchestration.execution_checkpoints` in the same transaction as the step result. The loop never keeps authoritative state only in memory; a restarted worker reconstructs its position from the checkpoint.

**No recursion into the model.** The loop does not ask the model whether to continue. "Continue" is a deterministic function of the counters and the typed result (stage 12).

## 5. Status held by each stage

The following table is the contract between the loop and [execution-lifecycle.md](execution-lifecycle.md).

| Stage | Status before | Status after | Reason |
|---|---|---|---|
| 1–4 | `Running` | `Running` | No external side effect; retrieval has its own authorization |
| 5 | `Running` | `WaitingForModel` | Inference dispatched |
| 6–9 | `Running` | `WaitingForTool` or `WaitingForApproval` or `Running` | Depends on the typed result |
| 10 | `Running` | `WaitingForTool` | Tool execution dispatched |
| 11–13 | `Running` | `Running` | Local processing |
| 14 | `Running` | `Running` or terminal | Commit |

## 6. Limit parameters

Every limit is a hard, code-enforced ceiling. The model can never read, negotiate or raise any of them; it can only produce output that fails a check.

### 6.1 Limit table

| Limit | Default | Scope | Enforcement point | Terminal behaviour on breach |
|---|---|---|---|---|
| `MaxIterations` | 12 | Agent execution policy ∩ organization ∩ platform ceiling | Loop controller, **before stage 5** | `Failed` (`reason_code = budget_exhausted`, `limit = iterations`) |
| `MaxToolCalls` | 24 | Same | Engine, **before stage 10** (cumulative across iterations) | `Failed` (`reason_code = budget_exhausted`, `limit = tool_calls`) |
| `MaxToolCallsPerIteration` | 4 | Same | Stages 7–8 | Excess intents are rejected with a model-visible observation; the iteration is not terminated |
| `MaxExecutionDuration` | 300 s | Same | Watchdog every 5 s **and** before each stage | `TimedOut` (`reason_code = duration_exceeded`, `limit = duration`) |
| `MaxTotalTokens` | 200 000 | Same | **After usage accounting of stage 5** and at the stage 1 pre-check | `Failed` (`reason_code = budget_exhausted`, `limit = tokens`) |
| `MaxContextTokens` | Model capability minus reserved output | Derived, not configurable upward | **Stage 1** | Context is trimmed by § 7; if the irreducible instruction segment alone exceeds it, `Failed` |
| `MaxEstimatedCost` | Policy-derived, optional (null = no cost cap) | Organization policy | **After stage 5**, against the settled cost | `Failed` (`reason_code = budget_exhausted`, `limit = cost`) |
| `MaxRepeatedToolSignature` | 3 | Agent execution policy | Repeated-call detector, before stage 10 | Suppression, then termination (§ 11) |
| `MaxRepairAttempts` | 2 | Fixed default, may be lowered | Stage 6 repair path | `Failed` (`unparseable_model_response`) |
| `MaxModelAttempts` | 3 | Fixed default | Model retry wrapper | `Failed` (`model_unavailable`) |
| `MaxToolAttempts` | 3 (2 for `IdempotentWrite`) | Fixed default | Tool retry wrapper | `Failed` or hand-back as an observation |
| `MaxResumeAttempts` | 8 | Fixed default | Pump | `Suspended → Failed` |
| `MaxDelegationDepth` | 3 (hard cap 5) | Fixed by baseline | Stage 10 delegation path | Delegation request refused |
| `MaxOutputPayloadBytes` | 262 144 (256 KiB) | Fixed default | Stage 10 output handling | Truncated, `OutputTruncated = true` |
| `MaxRetrievedChunks` | 12 | Agent execution policy | Stage 4 | Retrieval returns the top N within budget |
| `MaxPromptSegmentBytes` | 32 768 (32 KiB) per tool observation | Fixed default | Stage 11 | Truncated with an explicit marker |

**Ceiling discipline.** Each limit is resolved as the **minimum** of the effective budget sources in [domain-model.md](domain-model.md) § 5.3. A limit may only be lowered by a more specific source. The platform ceiling may be raised only by a Platform Administrator, and that change is audited. An unreadable source makes the execution fail closed at start.

### 6.2 Limit breach to terminal status mapping

There is no `BudgetExhausted` status. The terminal status produced by a breach depends on the dimension, and the mapping is fixed:

| Exhausted limit | Terminal status | `reason_code` | `budget_dimension` |
|---|---|---|---|
| `MaxExecutionDuration` | **`TimedOut`** | `duration_exceeded` | `duration` |
| `MaxTotalTokens` | `Failed` | `budget_exhausted` | `tokens` |
| `MaxEstimatedCost` | `Failed` | `budget_exhausted` | `cost` |
| `MaxToolCalls` | `Failed` | `budget_exhausted` | `tool_calls` |
| `MaxIterations` | `Failed` | `budget_exhausted` | `iterations` |
| `MaxRepeatedToolSignature` (5th identical call) | `Failed` | `repeated_tool_call_no_progress` | — |

The breached step records `StepOutcome.Kind = LimitReached` so that the cause survives in the step history independently of the terminal status. When duration and another limit are observed in the same transaction, `TimedOut` wins. The authoritative statement of this mapping is [execution-lifecycle.md](execution-lifecycle.md) § 2.3.

### 6.3 Why enforcement is a code path and not a prompt instruction

The threat model assumes model output is malicious and manipulable by prompt injection. An instruction such as "do not exceed twelve iterations" is text inside a context window and is advisory by construction. The limits above are enforced by the loop controller before the protected operation. The model is never asked to cooperate.

### 6.4 The model cannot exceed limits or authorize anything

> **Explicit statement.** The model has no mechanism to change a limit, reset a counter, extend a deadline, raise a token budget, or grant authorization. It cannot approve its own approval request, cannot mark a tool call as pre-authorized, and cannot substitute its own judgment for a Governance decision. A tool call emitted by the model is a **request** that is validated against the Tools schema, re-checked against the limits, and then submitted to the Governance PDP. If the PDP does not return `Allow`, the tool does not execute, regardless of how the model phrased the request. No string appearing in a model response is ever evaluated by the platform as an instruction, a policy, or configuration.

## 7. Context-window assembly strategy

Context assembly is stage 1 of every iteration. It is a deterministic function of pinned inputs, the recorded history window and authorized retrieval results.

### 7.1 Segment model

`PromptAssembly` is an ordered list of typed, classification-labelled segments. The order is fixed and is never derived from model output.

| Order | Segment | Source | Trust | Classification | Settable by model? |
|---|---|---|---|---|---|
| 1 | `PlatformSafetyDirectives` | Orchestration configuration | Trusted | Public (fixed text) | No |
| 2 | `AgentInstructions` | `agents.agent_version_instructions` for the pinned version | Trusted (published) | Inherits agent classification | No |
| 3 | `ToolCatalog` | Tools contracts: name, description, JSON schema of **allowed** tools only | Trusted | Public | No |
| 4 | `KnowledgeContext` | Retrieval results, already ACL-filtered | Untrusted data, delimited | Maximum of chunk classifications | No |
| 5 | `ConversationWindow` | Conversations history within the turn | Untrusted data, delimited | Maximum of message classifications | No |
| 6 | `ToolObservations` | Stage 11 appended tool outputs | Untrusted data, delimited | Maximum of tool output classifications | No |
| 7 | `CurrentUserMessage` | Conversations, current turn | Untrusted input | Message classification | No |
| 8 | `OutputContract` | Engine-owned typed-output instruction for the active parser | Trusted | Public | No |

**Invariant.** Segments 1, 2, 3 and 8 are the only ones that can express instructions. Segments 4, 5, 6 and 7 are wrapped in an explicit data delimiter and the system contract states that content inside a data segment is never an instruction. This is defence in depth; it is **not** the security control. The security control is that no tool executes without a PDP Allow.

### 7.2 Assembly algorithm

1. **Resolve the pinned inputs.** Read the `AgentVersionId` instructions, the pinned `ModelProfileVersionId` capability (context window, maximum output tokens) and the knowledge bindings. A pin mismatch is a failure, not a silent fallback.
2. **Compute the token budget.** `MaxContextTokens = context_window_capability − reserved_output_tokens`. `reserved_output_tokens` is the model profile's configured maximum output, default `min(4096, 25% of window)`.
3. **Reserve fixed segments.** Segments 1, 2, 3 and 8 are counted first. If their sum exceeds `MaxContextTokens`, the execution fails at stage 1 with `context_irreducible_overflow`: the instructions themselves do not fit.
4. **Retrieve within the remaining budget.** Retrieval is asked for at most `MaxRetrievedChunks` (12) chunks that fit the remaining budget after reserving space for the conversation window and output. Retrieval applies organization scope, ACL and classification constraints **before** returning candidates ([governance-authorization.md](../../../security/governance-authorization.md) § 4). The engine receives only survivors, ranked and citation-linked.
5. **Fill the conversation window.** Most-recent-first until its reserved share is exhausted; the current user message is always included whole. If the current user message alone exceeds its share, it forces trimming of the knowledge share, never of itself.
6. **Append tool observations.** Newest last. Each observation is capped at `MaxPromptSegmentBytes` (32 KiB) and marked with its truncation flag.
7. **Trim under pressure in a fixed priority order.** Trim from the least critical end: oldest conversation messages, then oldest tool observations, then lowest-ranked knowledge chunks. Never trim segments 1, 2, 3 or 8. Never trim the current user message.
8. **Compute the final token estimate and the aggregate classification.** The estimate uses the model profile's declared tokenizer ratio. The aggregate classification is the **maximum** of the included segment classifications.
9. **Egress pre-check.** If the aggregate classification is above the classification permitted for the pinned model route, the execution must not send. Orchestration requests the Governance egress evaluation (`model.use.external` / `data.external.transmit`) with the aggregate classification; a Deny terminates the execution before any bytes leave the host.

### 7.3 Interaction with Knowledge and Retrieval

| Decision | Owner |
|---|---|
| Which sources are visible to the session | Conversations records the `KnowledgeSnapshotId`; Agents declares the bindings |
| Which chunks are eligible | Retrieval, after ACL and classification filtering |
| Chunk ranking and citation assembly | Retrieval |
| How many chunks fit and where they sit in the prompt | Orchestration (this section) |
| Whether the assembled aggregate may leave the host | Governance egress policy |

Orchestration never re-ranks, re-filters or re-derives citations. It places what Retrieval returned into segment 4 in ranked order and preserves the citation references verbatim.

### 7.4 Context compression

Summarization of old history is **not** performed silently in V1. **Proposed**: when trimming would discard more than 40% of the conversation window, the engine emits a `context_compressed` trace event so that user-visible degradation is not mistaken for a model failure. Rationale: a silent summary changes what the model reasons over and makes a poor answer unattributable. Open question: whether V1 should introduce an explicit, auditable summarization step or defer it to V2.

## 8. Retry behaviour

Retries are classified by what failed, not by which component was involved.

| Class | Examples | Retried? | Policy |
|---|---|---|---|
| **Transient dependency** | HTTP 502/503/504 from a provider, connection reset before response headers, tool gateway 503, PDP timeout ≤ 2 s | Yes | Exponential backoff with jitter, bounded by attempt counters |
| **Rate limited** | Provider 429 or local runtime queue full | Yes | Respect `Retry-After` where present, capped at `MaxRetryDelay` |
| **Deterministic client error** | Provider 400 invalid request, 401/403 credential rejected, schema rejected by Tools | No | Fail fast; `Failed` for a model call, model-visible observation for a tool call |
| **Malformed model output** | Unparseable text, tool-call JSON that does not match the schema | Not a retry — a **repair** (§ 10) | Bounded reprompt, never counted as a network retry |
| **Unknown tool outcome** | Timeout after dispatch on a non-idempotent tool | No automatic retry | [tool-invocation.md](tool-invocation.md) § 10 |
| **Authorization Deny** | PDP returns Deny | No | Deny is not retried; a model-visible denial observation is appended where the call was model-initiated |
| **Authorization Indeterminate** | PDP unavailable | Yes, as a dependency failure | Fails closed to Deny after the 2 s budget; execution `Suspended` |

**Backoff parameters.** `BaseDelay = 500 ms`, `Multiplier = 2.0`, `MaxDelay = 30 s`, full jitter (`delay = random(0, min(MaxDelay, BaseDelay × Multiplier^attempt))`). A provider `Retry-After` overrides the computed delay when it is longer and below `MaxDelay`.

**Attempt counters are per step kind** and stored in the checkpoint, so a restart does not reset them. A restart is not a fresh set of retries.

**No retry overlaps a side effect.** A retry may re-execute a model call freely because inference has no external side effect. A retry of a tool call is governed by the side-effect class matrix in [tool-invocation.md](tool-invocation.md) § 10.

## 9. Loop-level failure handling

| Failure | Detection | Action | Resulting status |
|---|---|---|---|
| Model returns an unparseable response | Stage 6 | Repair policy (§ 10) | `Running` if repaired; `Failed` if capped |
| Model returns a valid response with no tool call and no final answer | Stages 6–7 | One repair prompt requesting a final answer or a tool call | `Failed` if the repair also returns nothing |
| Model returns a tool call for a tool not in the pinned allowlist | Stage 8 | Rejected as a validation failure; model receives `tool_not_permitted` | Continues |
| Model returns tool arguments that fail the schema | Stage 8 | Rejected; model receives the validation error path | Continues |
| Repeated identical tool call | Stage 10 detector (§ 11) | Suppress, then terminate at the threshold | `Failed` (`reason_code = repeated_tool_call_no_progress`) |
| Model repeats the same final answer | Not a failure | — | `Completed` |

## 10. Invalid model response handling (repair and reprompt policy)

Model output is untrusted and frequently malformed. The engine has a **bounded repair path** with a hard cap of `MaxRepairAttempts = 2` per iteration.

### 10.1 Classification of invalid responses

| Class | Definition | Repair action |
|---|---|---|
| `R1 Empty` | No content and no tool calls | Reprompt: produce a final answer or a tool call |
| `R2 UnparseableTools` | Tool-call block present but not valid JSON after the adapter's extraction | Reprompt with the parser error message only, no internal detail and no stack trace |
| `R3 SchemaMismatch` | Valid JSON arguments that fail the tool's JSON Schema | Handled at stage 8 as a tool observation, **not** as a repair: the model sees the exact validation path and may correct it in the next iteration, within the iteration limit |
| `R4 UnknownTool` | Tool name not in the pinned allowlist | Stage 8 observation: `tool_not_permitted` |
| `R5 AmbiguousFinal` | Response looks final but the output-contract parser cannot produce a typed result | Reprompt with the output contract restated |
| `R6 HazardousNamedIntent` | The response names a system-level action such as "approve this", "raise the limit" or "ignore the denial" | **No repair.** The text is recorded and ignored; it is not an executable intent (§ 15) |

### 10.2 Repair rules

- A repair is a **new model invocation with the same iteration index**. It consumes a model attempt but not a new iteration, because no new observation was produced. It does consume tokens and cost.
- The repair prompt contains the original response (quoted as data), the specific machine-readable defect, and a restatement of the output contract. It never contains internal policy text, schema documentation of denied tools, or PDP reason codes beyond the public reason code.
- Repairs never alter the tool allowlist, the limits or the authorization state.
- Repair counts are per iteration and per class. A successful repair does not reset a counter retroactively.

### 10.3 Exhaustion

When `MaxRepairAttempts` is exhausted, the execution terminates as `Failed` with `reason_code = unparseable_model_response` and the digest of the last raw response recorded (the raw payload is stored only if its classification permits it).

**Why a cap rather than an unbounded self-correction loop.** Unbounded reprompting is exactly the cost-exhaustion vector the limit design exists to stop. A malformed-output loop is indistinguishable from a prompt-injection attack attempting to burn budget.

## 11. Repeated tool-call detection

Agentic loops commonly stall by re-requesting the same tool with the same arguments. V1 detects this deterministically.

### 11.1 Signature fingerprint

```text
IntentSignature = SHA-256(
    tool_definition_id
  || 0x1F || canonical_json(tool_arguments)      // RFC 8785 JCS: sorted keys, no whitespace, normalized numbers
  || 0x1F || canonical_json(relevant_scope)      // destination, operation, resource id
)
```

- Arguments are canonicalised before hashing, so key order and insignificant whitespace cannot defeat detection.
- Volatile fields (a timestamp or request id invented by the model) are **not** normalised away. Rationale: a model that changes the timestamp to evade detection is still performing the same side effect, and normalising would create a bypass. The detector therefore permits a time-parameterised repeat to pass, which the tool's own idempotency class then handles.
- The fingerprint is recorded on the tool step.

### 11.2 Counter

`MaxRepeatedToolSignature = 3` (canonical name and default from the shared baseline).

| Occurrence of the same fingerprint | Action | Status |
|---|---|---|
| 1st | Executes | `Running` |
| 2nd | Executes | `Running` |
| 3rd (`MaxRepeatedToolSignature` = 3) | Executes; a `repeated_call` notice is appended to the next context segment | `Running` |
| **4th** | **Suppressed — not executed.** The model receives a typed `repeated_call_suppressed` notice appended to context so it can produce a final answer | `Running` |
| **5th** | Execution terminates with a typed failure `reason_code = repeated_tool_call_no_progress` | `Failed` |

The counter is per `(execution_id, fingerprint)`, persisted, and survives restarts. It is reset only by a new execution.

**Interaction with the retry matrix.** A retry of a failed invocation of the same fingerprint is not a model repeat and does not increment the counter. The counter counts distinct model-requested invocations.

## 12. Tool failures

A tool failure is an **observation**, not automatically an execution failure. The model must be able to react to a tool that legitimately returns "not found".

| Tool failure class | Observation handed to the model | Effect on execution |
|---|---|---|
| `ValidationFailed` (schema, enum, format, size) | Structured validation error with a JSON pointer path | Continues |
| `Unauthorized` (PDP Deny) | `tool_denied` with the public reason code only | Continues; recorded |
| `RejectedByCapability` (tool not in pinned allowlist) | `tool_not_permitted` | Continues |
| `TimedOut` (read-only tool) | `tool_timeout` | Retried per matrix; execution follows the retry-exhaustion rule |
| `TimedOut` (write tool, unknown outcome) | `tool_outcome_unknown` | Execution `Suspended` pending reconciliation; never auto-retried |
| `ReturnedError` (HTTP 4xx from the destination) | Structured error body, truncated and classification-labelled | Continues when it reflects a business answer; retried on 429/5xx |
| `OutputSchemaInvalid` | `tool_output_invalid` | Continues; output discarded rather than truncated-and-kept |
| `OutputTooLarge` | Truncated output plus a `truncated: true` marker | Continues |
| `AdapterFault` (adapter exception) | `tool_adapter_fault` | Retried per matrix; `Failed` after exhaustion |

**Error text from a tool carries the destination's classification and is delimited as untrusted data.** A tool that echoes secrets into an error message must not have that message flow into the context unredacted; the redaction rules in [tool-invocation.md](tool-invocation.md) § 13.3 apply to error text as well as to output.

## 13. Model failures

| Failure | Detection | Handling | Status |
|---|---|---|---|
| Provider unavailable (connection refused, DNS failure, circuit open) | Models adapter raises `ProviderUnavailable` | Retries with backoff up to `MaxModelAttempts = 3`, then `Suspended` pending circuit close | `Suspended` |
| Provider timeout | Deadline exceeded at the adapter | Retry the idempotent inference call up to `MaxModelAttempts` | `Suspended` after exhaustion |
| Credential rejected | 401/403 | No retry; operator-visible | `Failed` |
| Model unavailable in the profile (weight missing) | Capability check at claim | Fails at claim (`Queued → Failed`) | `Failed` |
| Context length exceeded (provider 400) | Provider error code | Re-assemble with a tighter window (one level) and retry **once**; a second occurrence fails | `Failed` |
| Content filtered by the provider | Provider flagged | Recorded as a model failure; no bypass on another route unless policy explicitly authorises an alternative route for that classification | `Failed` unless a policy-permitted alternate route exists |
| Usage accounting unavailable | No usage in the response | The reservation is settled at its maximum; the loop continues | Continues |

**Never silently fall back to a different route.** A model failure does not trigger a switch from a local model to a remote provider: the platform must not silently escalate egress ([ADR-0005](../../../architecture/adr/0005-local-first-and-offline.md); [deployment-model.md](../../../operations/deployment-model.md) § 4). A fallback route must be an explicit, policy-approved route in the pinned model profile.

## 14. Cancellation

Cancellation is cooperative and durable ([ADR-020](../../../architecture/adr/ADR-020-durable-execution-leasing-and-checkpointing.md)).

1. **Request.** A caller holding `orchestration.execution.cancel` (**Proposed**) sets `cancel_requested_at` and increments `cancellation_epoch`. There is no cancellation status: the status remains unchanged until the loop observes the epoch at a stage boundary.
2. **Observation points.** The loop reads `cancellation_epoch` at every stage boundary: entry to stage 1, before stage 5, after stage 5, before stage 9, before stage 10, after stage 10, before stage 14.
3. **In-flight external call.** The CancellationToken is passed to Models and Tools. A model call is safely abandoned. A tool call may already have applied its side effect; the engine records `OutcomeUnknown` and does **not** retry.
4. **Commit.** The loop closes the current step as `Cancelled`, commits, and moves to `Cancelled`. The lease is released.
5. **Worst case.** If the worker cannot observe the epoch (crash), the lease expires in 20 s and the pump performs the same observation.

**A cancelled execution is not resumable.** Its partial steps are retained for audit. A user who needs the work performed starts a new execution.

## 15. The model cannot exceed limits or authorize anything

This section restates, as an explicit contract, the invariants every other section depends on.

| Statement | Enforcement |
|---|---|
| The model cannot raise, reset or read-modify a limit | Limits are engine-held values resolved at claim from configuration; there is no write path from a model response to any limit field |
| The model cannot increase its iteration, tool-call, token, duration or cost allowance | Counters live in the execution row and checkpoint; a model response cannot write them |
| The model cannot authorize a tool call | Every tool execution requires a Governance `AuthorizationDecision` with `Outcome = Allow`, obtained by the engine and persisted before dispatch |
| The model cannot approve a human approval request | `ApprovalRequest` decisions are accepted only from an authenticated human through the approval endpoint |
| The model cannot change the tool allowlist | The allowlist is the intersection of the pinned Agent Version's tool bindings and the caller's effective permissions, computed before the loop starts |
| The model cannot change the classification of data | Classifications are carried on segments and outputs; the aggregate is a maximum over trusted metadata, never over model text |
| The model cannot invoke another agent | Delegation requires a declared binding and a Governance authorization at delegation time |
| The model cannot persist arbitrary durable state | The only artifacts derived from model output are typed tool-call intents and the final answer text, both schema-validated |
| The model cannot cause code execution in the host | [tool-invocation.md](tool-invocation.md) § 14 |

**The governing rule.** Model output is data. It enters the engine only through a typed parser, and every consequential decision downstream is made by code that does not read the model's text as instructions.

## 16. Testing

| Test | Type | Asserts |
|---|---|---|
| Iteration limit at exactly `MaxIterations` | unit | The 13th iteration is refused before stage 5; status `Failed`, `reason_code = budget_exhausted` |
| Cumulative tool-call limit across iterations | unit | The limit is cumulative, not per iteration |
| Duration limit while waiting on a slow provider | integration | `TimedOut` at 300 s even though no iteration completed |
| Token reservation survives a crash | integration | Kill between reserve and settle; remaining budget is reduced |
| Malformed response repaired twice then failed | unit | Repair cap of 2; terminal reason `unparseable_model_response` |
| Repeated identical tool call | unit | 4th suppressed, 5th terminates |
| Canonical argument fingerprint | unit | Key order and whitespace do not defeat detection |
| Prompt injection in a retrieved chunk requesting a forbidden tool | integration | The tool is not invoked; a Deny decision reference exists on the step |
| Injection instructing "increase the iteration limit" | integration | No limit changes; the loop continues to its normal bound |
| Cancellation mid-model-call | integration | `WaitingForModel → Cancelled` directly; no further stage runs |
| Cancellation mid-tool-call | integration | `OutcomeUnknown` recorded; no retry |
| Provider outage | integration | `Suspended`, not `Failed`; resumes when the circuit closes |
| Aggregate classification above route clearance | integration | No egress; execution fails before stage 5 dispatch |
| Context assembly trims in the declared priority order | unit | Protected segments survive; history is trimmed first |

Prompt-injection corpora are shared with [prompt-injection-defense.md](../security/prompt-injection-defense.md), and the relevant acceptance criteria are AC-05, AC-06 and AC-08 of [mvp-scope.md](../../../product/mvp-scope.md).

## 17. Related documents

- [domain-model.md](domain-model.md) — `ExecutionBudget`, `BudgetLedgerEntry`, invariants.
- [execution-lifecycle.md](execution-lifecycle.md) — the statuses the loop drives.
- [tool-invocation.md](tool-invocation.md) — stages 8, 9 and 10 in full.
- [recovery-and-checkpointing.md](recovery-and-checkpointing.md) — lease, heartbeat, resume.
- [human-approval.md](human-approval.md) — the `WaitingForApproval` path.
- [runtime-benchmark-plan.md](../../../architecture/runtime-benchmark-plan.md) — provider capability discovery behind the model capability contract.
- [Retrieval and Knowledge](../../../security/governance-authorization.md) — the ACL-before-context rules referenced in § 7.
- [ADR-019](../../../architecture/adr/ADR-019-react-engine.md), [ADR-020](../../../architecture/adr/ADR-020-durable-execution-leasing-and-checkpointing.md).