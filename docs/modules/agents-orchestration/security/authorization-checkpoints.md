# Authorization Checkpoints CP-01 .. CP-16

Status: normative for the Agents & Orchestration work package. The checkpoint identifiers are fixed by the shared [working baseline](../PACKAGE-CONVENTIONS.md) section 6 and are already referenced by [ADR-015](../../../architecture/adr/ADR-015-agent-ownership-and-visibility.md) (CP-02, CP-03), [ADR-024](../../../architecture/adr/ADR-024-execution-trace-storage.md) (CP-14) and [ADR-026](../../../architecture/adr/ADR-026-streaming-strategy.md) (CP-05, CP-06). Permission codes are **Proposed** until registered in the platform permission catalog.

**Numbering precedence.** The baseline fixes the *range* CP-01..CP-16, not the assignment. Individual codes are pinned by [ADR-015](../../../architecture/adr/ADR-015-agent-ownership-and-visibility.md) (CP-02, CP-03), [ADR-024](../../../architecture/adr/ADR-024-execution-trace-storage.md) (CP-14), [ADR-026](../../../architecture/adr/ADR-026-streaming-strategy.md) (CP-05, CP-06), [ADR-023](../../../architecture/adr/ADR-023-human-approval.md) (approval => CP-13) and by the baseline execution path (start, cancel, resume, model, retrieval, tool). Where a module document disagrees with an ADR, the ADR wins and the module document is corrected. This file is the single register of record; module documents reference it rather than restating it.

### Checkpoint register authority

This document is the **canonical assignment** of the CP-01..CP-16 identifiers for the Agents & Orchestration package. The range of sixteen identifiers is fixed by the shared working baseline; the specific number-to-operation assignment above, and every permission code attached to a checkpoint, is **Proposed** and becomes fixed only when this register is approved together with the package.

Any other document in this package — ADRs, module documents, API documents, test scenarios, integration notes — that references a CP code **must conform to this table**. Where a document disagrees, this register governs and the other document is corrected; a disagreement is never resolved by a module document's local preference. Reassigning an identifier, retiring one, or attaching a different permission code is a security change requiring review of this file, and every referencing document must be notified of the diff.

## 1. Purpose and principles

A checkpoint is a named Policy Enforcement Point (PEP). Every protected operation in Agents, Orchestration and Conversations passes at least one; some pass several in sequence. The set is closed: a new protected operation requires a new checkpoint, reviewed as a security change.

Governance owns the Policy Decision Point (PDP) and the decision algorithm; this document owns *where* and *when* the modules ask. The modules never implement authorization logic of their own.

### 1.1 Non-negotiable rules

1. **Default deny.** An operation not mapped to a checkpoint is not reachable through the REST API, the Blazor application layer or an internal use case.
2. **Fail closed.** PDP unavailability, timeout, malformed response, missing membership, or `Indeterminate` all produce Deny. There is no "allow on error" mode, no circuit-breaker bypass and no offline allow cache.
3. **Server-resolved attributes only.** `UserId`, `MembershipId` and `OrganizationId` come from the authenticated session and validated membership. Client-supplied values are never forwarded as trusted.
4. **Near the operation.** Checks run in the Application layer of the owning module, not only in middleware ([governance authorization](../../../security/governance-authorization.md) section 1).
5. **Per operation, not per session.** An execution does not inherit an Allow from its start request.
6. **Decision references are evidence, not capability.** A `DecisionId` is never replayed as proof for a later operation ([execution-identity.md](execution-identity.md) invariant I-6).
7. **Deny responses are non-enumerating.** Resource existence is not disclosed to unauthorized principals; a cross-organization probe returns the same shape as a non-existent resource (HTTP 404 or 403 per section 4 policy).

## 2. Checkpoint catalogue

Legend for "Evaluation timing": **C** = configuration time (authoring), **P** = publishing time, **X** = execution time.

| CP | Stage (C/P/X) | Module | Operation guarded | PEP location (application layer) | Resource type | Permission code (Proposed) | Decision handling | Fail-closed behaviour |
|---|---|---|---|---|---|---|---|---|
| CP-01 | C | Agents | Create agent, clone an agent | `CreateAgentHandler`, `CloneAgentHandler` | `Organization` (agent scope) | `agent.create` | Deny → 403 `permission_denied`; no row created | Deny on PDP error; nothing persisted |
| CP-02 | C/P | Agents | Read agent, list agents, read version history | `GetAgentHandler`, `ListAgentsHandler`, `GetVersionHistoryHandler` | `Agent` | `agent.read` | Deny → 403/404; `Visibility` is a PDP input, never a module-side filter | Deny on PDP error; no body returned; list returns an empty page, never a partial one |
| CP-03 | C | Agents | Update draft, change visibility, share/revoke share, archive | `UpdateDraftHandler`, `ChangeVisibilityHandler`, `ShareAgentHandler`, `ArchiveAgentHandler` | `Agent` | `agent.update`, `agent.share`, `agent.delete` | Deny → 403; draft untouched | Deny on PDP error; no draft row written |
| CP-04 | X | Orchestration | Start an execution | `StartExecutionHandler` | `AgentVersion` | `agent.execute` | Deny → 403; execution not created | Deny on PDP error; no execution row |
| CP-05 | X | Orchestration | Read execution, status, steps, approvals list | `GetExecutionHandler`, `GetExecutionStatusHandler` | `Execution` | `orchestration.execution.read` | Deny → 403/404 | Deny on PDP error; no projection returned |
| CP-06 | X | Orchestration | Open/attach the SSE stream | `StreamExecutionEventsHandler` (authorize once per connection *and* at each reconnect) | `Execution` | `orchestration.execution.read` | Deny → 403 before the first frame | Deny on PDP error; stream never opened |
| CP-07 | X | Orchestration | Cancel an execution | `CancelExecutionHandler` | `Execution` | `orchestration.execution.cancel` | Deny → 403; execution continues | Deny on PDP error; no cancellation flag written |
| CP-08 | X | Orchestration | Resume an execution (retry of a recoverable state) | `ResumeExecutionHandler` | `Execution` | `orchestration.execution.resume` | Deny → 403; state unchanged | Deny on PDP error; no lease claim |
| CP-09 | X | Orchestration | Model invocation on a selected model profile | `ModelInvocationStepHandler` (before stage 5) | `ModelProfile` (version) | `orchestration.model.invoke` | Deny → step fails per the execution failure taxonomy | Deny on PDP error; no request leaves the process |
| CP-10 | X | Orchestration | Knowledge retrieval into context | `RetrievalStepHandler` (before stage 4 result is used) | `KnowledgeSource` (per candidate) | `knowledge.retrieve` | Deny → candidate removed; all denied => no context | Deny on PDP error; candidates dropped, not included |
| CP-11 | X | Orchestration | Tool invocation | `ToolInvocationStepHandler` (before stage 10) | `Tool` (version) | `tool.invoke` | Deny → step fails, no execution | Deny on PDP error; tool adapter not reached |
| CP-12 | X | Orchestration | External data transmission / egress obligation | `EgressGuardHandler` (inside CP-09/CP-11 path) | `ModelProfile` or `Tool` | `data.external.transmit` | Deny → operation blocked; obligation redact applies first | Deny on PDP error; no outbound request |
| CP-13 | X | Orchestration | Approve or reject a pending approval request | `DecideApprovalHandler` | `Execution` (+ approval resource) | `orchestration.approval.decide` | Deny → 403; approval stays `Pending` | Deny on PDP error; no state transition |
| CP-14 | X | Orchestration | Read trace payloads / secure execution records | `GetTraceHandler`, `GetTracePayloadHandler` | `Execution` (trace) | `orchestration.trace.read` | Deny → 403/404; metadata-only response withheld | Deny on PDP error; no payload decrypted or returned |
| CP-15 | P | Agents | Publish, deprecate, retire, rollback version | `PublishVersionHandler`, `DeprecateVersionHandler`, `RetireVersionHandler`, `RollbackVersionHandler` | `AgentVersion` | `agent.publish` | Deny → 403; version state unchanged | Deny on PDP error; no version row/state change |
| CP-16 | X | Conversations | Create session, send message, continue session, read history | `CreateSessionHandler`, `SendMessageHandler`, `GetHistoryHandler` | `Conversation` (session) | `conversation.create` / `conversation.read` / `conversation.history.read` | Deny → 403/404; no message accepted | Deny on PDP error; message not persisted, no execution started |

### 2.1 Notes on checkpoint boundaries

- **CP-09 and CP-12 are distinct.** CP-09 authorizes *using a model profile*; CP-12 authorizes *transmitting data classified above the local-only threshold to an external destination*. A local model passes CP-09 and skips CP-12; a remote model passes both.
- **CP-10 is per candidate, not per query.** Retrieval filtering happens before context assembly and may evaluate many candidates; the aggregated result is what enters the context. Filtering after generation is not acceptable ([governance authorization](../../../security/governance-authorization.md) section 4).
- **CP-11 covers every tool call, including repeats.** `MaxRepeatedToolSignature` limits repetition but does not replace authorization.
- **CP-02 and CP-03 cover visibility.** Read of a `Private` agent by a non-owner is a PDP Deny, not a 404 produced by filtering in the module. `Visibility` is an authorization *input* the owning module supplies to Governance; it is never an authorization decision made by Agents ([ADR-015](../../../architecture/adr/ADR-015-agent-ownership-and-visibility.md)).
- **CP-03 is the single write checkpoint for agent metadata-level changes.** Draft content edits, visibility changes, sharing and archival differ only in the permission code and the resource attributes supplied; a share additionally creates a Governance `ResourceGrant`, and the Agents record is an intent that references the grant id.
- **CP-15 is a publish-time checkpoint, not a configuration-time one.** It guards the immutable transition (draft to published version) and the terminal lifecycle transitions. Rollback is a publish of a prior version, not an edit, so it uses the same permission.
- **CP-16 covers message send and continuation separately from execution start.** Sending a message is authorized before it is persisted, and the resulting execution is authorized again at CP-04.

## 3. Permission code register

All codes are **Proposed** and are platform-owned catalog entries ([ADR-014](../../../architecture/adr/ADR-014-permission-catalog.md)); organizations compose roles from them and cannot invent them.

| Permission code | Resource type code | Action code | Used by | Notes |
|---|---|---|---|---|
| `agent.create` | `Agent` | `create` | CP-01 | Organization-scope only in V1 |
| `agent.read` | `Agent` | `read` | CP-02 | Visibility-aware |
| `agent.update` | `Agent` | `update` | CP-03 | Draft editing, clone, visibility change |
| `agent.publish` | `AgentVersion` | `publish` | CP-15 | Deprecate/retire/rollback use the same code; rollback is a publish of a prior version |
| `agent.delete` | `Agent` | `delete` | Archive path (CP-03) | Archive only; purge requires a platform permission |
| `agent.execute` | `AgentVersion` | `execute` | CP-04 | Also entered by scheduled automation |
| `agent.share` | `Agent` | `share` | Share path (CP-03) | Creates a Governance `ResourceGrant`; Agents records intent |
| `agent.delegate` | `AgentVersion` | `delegate` | Delegation ([ADR-022](../../../architecture/adr/ADR-022-multi-agent-delegation-with-attenuation.md)) | Evaluated per delegation |
| `orchestration.execution.read` | `Execution` | `read` | CP-05, CP-06 | Metadata and steps |
| `orchestration.execution.cancel` | `Execution` | `cancel` | CP-07 | |
| `orchestration.execution.resume` | `Execution` | `resume` | CP-08 | Administrative recovery |
| `orchestration.model.invoke` | `ModelProfile` | `invoke` | CP-09 | |
| `orchestration.trace.read` | `Execution` | `read_trace` | CP-14 | Fixed by [ADR-024](../../../architecture/adr/ADR-024-execution-trace-storage.md) |
| `orchestration.approval.decide` | `Execution` | `approve` | CP-13 | Fixed by [ADR-023](../../../architecture/adr/ADR-023-human-approval.md) |
| `knowledge.retrieve` | `KnowledgeSource` | `retrieve` | CP-10 | Governance-owned evaluation; Knowledge supplies metadata |
| `tool.invoke` | `Tool` | `invoke` | CP-11 | Authorizes invoking *a specific tool*; distinct from the `tool.invoke` capability, see section 3.1 |
| `model.use.external` | `ModelProfile` | `use_external` | CP-09 | Authorizes routing to a non-local model profile |
| `data.external.transmit` | `ModelProfile` / `Tool` | `transmit` | CP-12 | Egress; distinct from the `data.external.transmit` capability, see section 3.1 |
| `conversation.create` | `Conversation` | `create` | CP-16 | |
| `conversation.read` | `Conversation` | `read` | CP-16 | Session metadata |
| `conversation.history.read` | `Conversation` | `read_history` | CP-16 | Message history; also a capability code ([ADR-027](../../../architecture/adr/ADR-027-agent-capability-model.md)) |

**Proposed**, rationale: these names follow the existing `<resource>.<action>` convention set by `agent.execute`, `orchestration.trace.read` and `orchestration.approval.decide` in proposed ADRs. **Open question:** whether `orchestration.execution.resume` should be a platform-only permission given its operational impact.

### 3.1 Capability codes versus permission codes

[ADR-027](../../../architecture/adr/ADR-027-agent-capability-model.md) requires that capability codes "do not collide with" the permission catalog, yet its illustrative list reuses spellings that are also natural permission names (`tool.invoke`, `knowledge.retrieve`, `data.external.transmit`, `agent.delegate`, `conversation.history.read`). The two vocabularies carry **different semantics** and must never be substitutable:

| | Capability code | Permission code |
|---|---|---|
| Question answered | "Is this agent version *configured* to attempt X?" | "May this human, in this organization, do X to this resource now?" |
| Owner | Agents (platform-owned catalogue) | Governance (platform-owned catalogue) |
| Evaluated | Publish time for consistency; execution time as a narrowing gate | Execution time, by the PDP |
| Can produce Allow | **Never** | Yes, only Governance |
| Persistence | `agents.agent_version_capabilities` | `governance.permission_definitions` |

**Namespace rule (fixed by package ruling).** Capability codes are stored and exchanged in the **prefixed** form `cap:<namespace>.<action>` — for example `cap:tool.invoke`, `cap:knowledge.retrieve`, `cap:data.external.transmit`, `cap:agent.delegate`, `cap:conversation.history.read`. Permission codes are always **bare** — `tool.invoke`, `knowledge.retrieve`, `data.external.transmit`, `agent.delegate`, `conversation.history.read`.

| Rule | Statement |
|---|---|
| N-1 | The `cap:` prefix is part of the canonical stored value, not a display convention. It is stored prefixed in `agents.agent_version_capabilities`, in API payloads, in events and in policy expressions. |
| N-2 | A capability code is never a valid `PermissionCode`, because it does not match the bare `<resource>.<action>` shape of the permission catalog. |
| N-3 | A string that matches neither the permutation shape nor the capability shape is rejected at validation, in every boundary that accepts either. |
| N-4 | [ADR-027](../../../architecture/adr/ADR-027-agent-capability-model.md) spells capability names bare for readability (`tool.invoke`); that spelling is a *reference* in prose, and its canonical catalogue code is the `cap:`-prefixed form. There is one vocabulary with one canonical spelling, not two vocabularies. |
| N-5 | Capabilities are never passed to `IAuthorizationService.EvaluateAsync` as `PermissionCode`, and capability codes are never seeded into `governance.permission_definitions`. |

**The prefix is not the control.** The namespace rule prevents an accidental cross-namespace substitution; it does not make the two namespaces safe to interchange by intent. The actual control is that **a capability never satisfies a permission gate and a permission never satisfies a capability gate**, even when the strings look similar, because they are evaluated by different components with different inputs: capabilities by Agents at publish time and as a narrowing pre-check in Orchestration, permissions by the Governance PDP against live subject state. A reader must not conclude that prefixing alone enforces separation.

**Open question (narrowed):** whether the exact ADR-027 bare spellings should be mechanically regenerated into their `cap:` forms by a catalog tool at release time, so a new capability cannot be added to one catalogue and forgotten in the other.

**Invariant C-1.** Capability coverage is checked *before* the PDP call as an additional gate that can only deny ([ADR-019](../../../architecture/adr/ADR-019-react-engine.md) stage 9 pre-check). A capability never causes an Allow and never bypasses a Deny.

## 4. Decision handling contract

Every checkpoint implements the same sequence. No PEP may reorder it.

```text
1. Authenticate (Host pipeline). Missing/invalid credential => 401, stop.
2. Resolve organization and membership from server context. Ambiguous or foreign => 403, stop.
3. Load the resource in the owning module's read model (or its stable identity + version).
4. Build AuthorizationRequest with the mapping in execution-identity.md section 4.1.
5. Call Governance IAuthorizationService.EvaluateAsync with a bounded timeout.
6. Map the outcome: Allow => proceed; Deny or Indeterminate => deny; error/timeout => deny.
7. Persist the decision reference where the operation is auditable (execution steps, agent lifecycle events).
8. Perform the operation. Never perform it before step 6 completes.
```

| Outcome | HTTP mapping (REST) | Audit | Observable fields |
|---|---|---|---|
| Allow | Proceed | Decision reference persisted when the operation is state-changing | — |
| Deny | 403 `permission_denied` (or 404 when hiding existence) | Deny recorded with `DecisionId` | `decisionId`, `reasonCode` in problem+json |
| Indeterminate | Treated as Deny | Recorded as indeterminate | `reasonCode = indeterminate` |
| PDP unavailable | 503 `governance_unavailable` for interactive reads; 403-equivalent deny for side effects | Operational telemetry only | No `decisionId` |
| Missing/expired credential | 401 `unauthenticated` | — | — |
| Membership invalid | 403 `membership_inactive` | — | — |

**Invariant CP-I-1.** A state-changing operation commits only after its checkpoint returns Allow.
**Invariant CP-I-2.** No checkpoint may be skipped because a preceding checkpoint returned Allow.
**Invariant CP-I-3.** Checkpoint evaluation happens outside the database transaction that persists the side effect, so a slow PDP never holds a write transaction.

## 5. Checkpoints across one full ReAct turn

The diagram shows a single interactive turn from message submission to final response, with every checkpoint that fires. Stages follow the 14 ordered ReAct stages in [ADR-019](../../../architecture/adr/ADR-019-react-engine.md).

```mermaid
sequenceDiagram
    autonumber
    participant U as "User or Blazor UI"
    participant C as "Conversations"
    participant O as "Orchestration"
    participant G as "Governance PDP"
    participant M as "Models"
    participant R as "Retrieval"
    participant T as "Tools"

    U->>C: "POST message (Idempotency-Key)"
    C->>G: "CP-16 authorize conversation.history.read"
    G-->>C: "Allow"
    C->>C: "persist user message, increment turn_epoch"
    C->>O: "start execution (agent version pin)"
    O->>G: "CP-04 authorize agent.execute"
    G-->>O: "Allow"
    O->>O: "create execution, bind ExecutionIdentity at Queued"
    loop "iteration within code-enforced limits"
        O->>O: "claim lease, enter Initializing, then Running"
        O->>G: "CP-10 authorize knowledge.retrieve per candidate"
        G-->>O: "Allow for authorized candidates only"
        O->>R: "retrieve authorized chunks"
        R-->>O: "chunks with citations"
        O->>G: "CP-09 authorize orchestration.model.invoke"
        G-->>O: "Allow"
        O->>G: "CP-12 authorize data.external.transmit when remote"
        G-->>O: "Allow or Deny"
        O->>M: "invoke model with structured parts"
        M-->>O: "response parts"
        alt "response contains tool call"
            O->>G: "CP-11 authorize tool.invoke"
            G-->>O: "Allow"
            O->>G: "CP-12 authorize egress for tool destination"
            G-->>O: "Allow"
            O->>T: "invoke tool with idempotency key"
            T-->>O: "result as untrusted data part"
        else "response is final"
            O->>O: "finalize response"
        end
    end
    O-->>U: "SSE events (projection of durable state)"
    U->>O: "GET stream with Last-Event-ID on reconnect"
    O->>G: "CP-06 authorize stream read"
    G-->>O: "Allow"
    O-->>U: "replayed frames from persisted steps"
```

CP-08 (resume) is deliberately absent from the diagram: it fires only for a `Suspended` execution whose dependency returned, or for an operator re-queue after dead-letter review, not on the normal path of a new turn.

### 5.1 Checkpoint firing order (normal interactive turn)

| Order | Checkpoint | Fires when |
|---|---|---|
| 1 | CP-16 | Message is submitted (before persisting it) |
| 2 | CP-04 | The turn's execution is created |
| 3..n | CP-10, CP-09, CP-12 | Each iteration, per candidate and per route |
| 3..n | CP-11, CP-12 | Per tool call proposed and validated |
| — | CP-13 | Only when a policy obligation requires approval |
| on read | CP-05, CP-06, CP-14 | On status, stream and trace access |
| recovery | CP-08 | Only for `Suspended` or dead-lettered executions |

**Invariant CP-I-4.** Within one operation, checkpoints fire in the order above. A later checkpoint is never evaluated before an earlier one has returned Allow.

## 6. What the checkpoints deliberately do not cover

| Not a checkpoint | Why | Where it is handled instead |
|---|---|---|
| Authentication | Identity's responsibility | Host authentication pipeline |
| Organization membership validation as a standalone PEP | Governance mandatory gates revalidate it | Governance decision algorithm |
| Model-requested tool calls | The model is not a principal | CP-11 authorizes the resulting call |
| Human approval | Approval complements but never replaces authorization | CP-13 authorization plus [ADR-023](../../../architecture/adr/ADR-023-human-approval.md) state machine |
| Rate limiting and quotas | Operational control, not authorization | Host middleware and budget enforcement |
| Content safety of model output | Probabilistic; not an authorization control | [prompt-injection-defense.md](prompt-injection-defense.md) section 6 |

## 7. Persistence of checkpoint evidence

| Checkpoint class | Where the reference is persisted | Retention |
|---|---|---|
| Execution-time (CP-04 .. CP-14, CP-16 send) | `orchestration.execution_steps` (`decision_id`, `outcome`, `reason_code`, `policy_set_version`, `evaluated_at`) | Execution retention (default 90 days) |
| Agent lifecycle (CP-01, CP-03, CP-15) | `agents.agent_change_log` | Life of the agent |
| Read-only checkpoints (CP-02, CP-05) | Not persisted per read; denied reads are counted in metrics | Operational telemetry |

Only references are stored. Governance keeps the authoritative decision record.

## 8. Testing

| Id | Test | Type |
|---|---|---|
| T-CP-1 | Every REST operation maps to at least one checkpoint; an unmapped route fails the architecture test | Architecture |
| T-CP-2 | For each checkpoint, the PDP-throws case produces Deny and no side effect | Integration, fault injection |
| T-CP-3 | CP-04 .. CP-14 never appear with a worker or agent subject | Architecture over call sites |
| T-CP-4 | Cross-organization probe returns a non-enumerating response | Integration |
| T-CP-5 | CP-10 excludes unauthorized chunks from the *actual* model input, asserted on captured input | Integration |
| T-CP-6 | CP-11 denial occurs before any network call reaches the tool adapter | Integration with a recording adapter |
| T-CP-7 | CP-14 response withholds payloads while still returning metadata when only metadata is permitted | Integration |
| T-CP-8 | A second checkpoint in the same operation re-evaluates rather than reusing the first `DecisionId` | Unit |
| T-CP-9 | A denied stream connection produces no SSE frame, not even a heartbeat | Integration |

## 9. Related documents

- [Execution identity and on-behalf-of authorization](execution-identity.md)
- [Prompt injection defence](prompt-injection-defense.md)
- [Agents & Orchestration threat model](threat-model.md)
- [Governance authorization and enforcement](../../../security/governance-authorization.md)
- [Governance policy model](../../governance/policy-model.md)
- [Agents API](../api/agents-api.md), [Orchestration API](../api/orchestration-api.md), [Conversations API](../api/conversations-api.md)
- ADR-0007(../../../architecture/adr/0007-governance-enforcement.md), [ADR-010](../../../architecture/adr/ADR-010-deny-overrides.md), [ADR-018](../../../architecture/adr/ADR-018-execution-identity-and-on-behalf-of-authorization.md), [ADR-023](../../../architecture/adr/ADR-023-human-approval.md), [ADR-026](../../../architecture/adr/ADR-026-streaming-strategy.md)
