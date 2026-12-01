# Human Approval

## 1. Purpose and scope

This document specifies the `ApprovalRequest` aggregate: how a high-impact agent operation is paused for a human decision, who may decide, how the decision expires or is revoked, and how the paused execution resumes without duplicating side effects.

It belongs to the Orchestration module, which owns execution state, approval workflow and the step lifecycle (module map, [module-boundaries.md](../../../architecture/module-boundaries.md)). The aggregate root `ApprovalRequest` is listed in the baseline (section 5) as a separate aggregate root with its own lifecycle.

Two status vocabularies meet in this document and must never be conflated:

- **Execution status** — the canonical set of exactly 11 values (`Queued`, `Initializing`, `Running`, `WaitingForModel`, `WaitingForTool`, `WaitingForApproval`, `Suspended`, `Completed`, `Failed`, `Cancelled`, `TimedOut`), which is the single published contract for persistence, API, SSE and trace. Approval waiting maps to `WaitingForApproval`; there is no `AwaitingApproval` execution status.
- **Approval status** — the six `ApprovalRequest` states (`Pending`, `Approved`, `Rejected`, `Expired`, `Revoked`, `Superseded`), owned by this document.

Approval `Expired`, `Revoked` and `Superseded` are approval states, not execution statuses. An `Expired` approval fails its step; the execution continues or terminates by its own rules.

**What approval is:** the enforcement of a Governance-mandated *obligation*. Governance policy may return the obligation `RequireApproval` with a scope descriptor; Orchestration then creates an `ApprovalRequest`. Orchestration never decides **what** needs approval — that is a policy question — and never decides **who may** approve — that is a Governance decision.

**What approval is not:** an authorization mechanism. It is a second, independent gate. An operation must satisfy *both* its own authorization (for the effective user) and its approval. Approval can never turn a Deny into an Allow, and a granted approval does not remove the need for the operation's normal authorization checkpoint. [ADR-023](../../../architecture/adr/ADR-023-human-approval.md) fixes this: "Approval never substitutes for authorization; both must pass."

Fixed decisions reused verbatim: `ApprovalRequest` aggregate; model cannot approve; approval requires an authenticated human holding `orchestration.approval.decide` (proposed) authorized by Governance; expiration default 24 h; rejection is terminal for the step; revocation invalidates an unexecuted approval; the execution resumes idempotently after re-authorization.

Out of scope: the ReAct loop and its stage ordering ([react-engine.md](react-engine.md)), the tool contract itself ([tool-invocation.md](tool-invocation.md)), the trace field catalogue ([execution-tracing.md](execution-tracing.md)). Lease and recovery mechanics are in [recovery-and-checkpointing.md](recovery-and-checkpointing.md).

## 2. Domain model

### 2.1 Aggregate

```text
ApprovalRequest (aggregate root)  -- orchestration.approval_requests
  Id                      uuid PK
  OrganizationId          uuid NOT NULL
  ExecutionId             uuid NOT NULL          -- Orchestration execution whose step is blocked
  StepId                  uuid NOT NULL          -- the blocked ExecutionStep
  StepSequence            int  NOT NULL
  DelegationId            uuid NULL              -- set when raised inside a child execution
  RequestedByExecution    uuid NOT NULL
  ObligationSourceType    enum NOT NULL          -- GovernanceObligation (V1: the only source)
  ObligationCode          text NOT NULL          -- e.g. require_approval.data_external_transmit
  DecisionId              uuid NOT NULL          -- the Governance decision that carried the obligation
  PolicySetVersion        text NOT NULL
  OperationKind           enum NOT NULL          -- ToolInvocation | ModelEgress | KnowledgeExport | Delegation
  OperationReference      jsonb NOT NULL         -- redacted, structured description (section 11)
  ApprovalFingerprint     text NOT NULL          -- SHA-256, section 2.3
  OperationFingerprintAlg text NOT NULL          -- "sha256-v1"
  RequiredPermission      text NOT NULL          -- orchestration.approval.decide
  RiskClassification      enum NOT NULL          -- classification of the operation's payload
  Status                  enum NOT NULL          -- Pending|Approved|Rejected|Expired|Revoked|Superseded
  RequestedAt             timestamptz NOT NULL
  ExpiresAt               timestamptz NOT NULL
  ResolvedAt              timestamptz NULL
  ResolvedByUserId        uuid NULL
  ResolvedByMembershipId  uuid NULL
  ResolutionDecisionId    uuid NULL              -- Governance decision of the approver's authorization
  ResolutionReason        text NULL              -- mandatory when Rejected
  RevokedAt               timestamptz NULL
  RevokedByUserId         uuid NULL
  SupersededByApprovalId  uuid NULL
  SupersededReason        text NULL
  Version                 int NOT NULL           -- optimistic concurrency
  CorrelationId           text NOT NULL
```

Separate table `orchestration.approval_request_events` (append-only) records every transition with `ApprovalRequestId`, `Sequence`, `FromStatus`, `ToStatus`, `ActorKind` (Human, System, Policy), `ActorUserId?`, `DecisionId?`, `Reason`, `OccurredAt`. The aggregate's current `Status` is a projection of this history for fast filtering; the history is the audit truth.

### 2.2 Identity binding

An approval names the human who decided: `ResolvedByUserId` **and** `ResolvedByMembershipId`. The membership is the one under which the decision was authorized and validated at decision time by Organizations, in line with [ADR-013](../../../architecture/adr/ADR-013-role-assignment-scopes.md). Storing only `UserId` would lose which organization context authorized the decision.

### 2.3 Approval fingerprint

```text
ApprovalFingerprint = SHA-256( canonical( operationKind,
                                         toolId, toolVersion,
                                         canonical(arguments),        -- canonical JSON, sorted keys
                                         destination,
                                         dataClassification,
                                         agentVersionId,
                                         stepSequence ) )
```

The fingerprint exists to make argument substitution after approval impossible. It is stored, displayed (as a short hex prefix such as `a3f1c9d2`) and recomputed at resumption. `OperationFingerprintAlg` is versioned so a future algorithm change does not silently compare incomparable hashes.

### 2.4 Invariants

1. An `ApprovalRequest` belongs to exactly one step of one execution; a step has at most one **open** (`Pending`) request.
2. `Approved`, `Rejected`, `Expired`, `Revoked` and `Superseded` are terminal for the request. A revoked-then-retried operation creates a **new** request; the old one is never resurrected.
3. `ResolvedByUserId` is never the worker service identity and never an agent; no code path populates it from execution context ([ADR-018](../../../architecture/adr/ADR-018-execution-identity-and-on-behalf-of-authorization.md)).
4. `ExpiresAt > RequestedAt`, and `ExpiresAt - RequestedAt` never exceeds the configured maximum (default 24 h, ceiling 7 days).
5. Every transition writes exactly one `approval_request_events` row in the same transaction.
6. An approval is never reusable across executions, across steps, or across a retry that changed the fingerprint.

## 3. State machine

```mermaid
stateDiagram-v2
    [*] --> Pending: obligation raised
    Pending --> Approved: authorized human decides and fingerprint matches
    Pending --> Rejected: authorized human decides no
    Pending --> Expired: now reaches ExpiresAt
    Pending --> Revoked: requester or operator withdraws
    Pending --> Superseded: fingerprint or context changed
    Approved --> Revoked: revoked before execution begins
    Approved --> Superseded: recomputed fingerprint differs at resume
    Approved --> [*]
    Rejected --> [*]
    Expired --> [*]
    Revoked --> [*]
    Superseded --> [*]
```

| From | To | Trigger | Actor | Effects |
|---|---|---|---|---|
| (none) | `Pending` | Governance obligation `RequireApproval` on an operation | Orchestration (system) | Execution to `WaitingForApproval` (one of the 11 canonical statuses); step outcome `AwaitingApproval`; notification event emitted. Executions reach `WaitingForApproval` only after `Queued` and `Initializing`. |
| `Pending` | `Approved` | Approver decision, fingerprint matches, approver authorized | Human | `ResolvedByUserId`, `ResolvedByMembershipId`, `ResolutionDecisionId` set; execution wakes for re-authorization. |
| `Pending` | `Rejected` | Approver decision, reason mandatory | Human | Step fails terminally; execution resumes with a typed observation or fails per policy. |
| `Pending` | `Expired` | `now() >= ExpiresAt` observed by the expiry sweep or at resume | System | Step fails with `approval_expired`. |
| `Pending` | `Revoked` | Requester cancels, execution is cancelled, or an operator revokes | Human / System | Step fails with `approval_revoked`. |
| `Pending`/`Approved` | `Superseded` | Recomputed fingerprint or policy/context revision differs | System | New request required; `SupersededByApprovalId` links forward when one is created. |

**Rejection is terminal for the step**, per the baseline: the same step is never retried to obtain a different answer. Whether the *execution* continues is a loop decision: by default the parent receives the rejection as a typed observation and may answer without the operation; the execution fails only when the rejected operation was the loop's sole remaining path and its result is required.

## 4. Approver authorization

### 4.1 The decision algorithm

A decision is accepted only when **all** of the following hold, evaluated in this order:

```text
0. CHECKPOINT     This is CP-13 in the [authorization checkpoints](../security/authorization-checkpoints.md) register
                  (permission orchestration.approval.decide; resource Execution plus the approval resource).
1. AUTHENTICATED   Caller is an authenticated human user (not a service, not an agent, not a worker).
2. NOT MODEL       Caller is the executing agent or the worker loop -> reject: the model cannot approve.
3. SELF-CHECK      caller.UserId == execution.EffectiveUserId -> flagged as self-approval (section 4.3).
4. GOVERNANCE      IAuthorizationService.EvaluateAsync(
                       AuthorizationRequest(
                           UserId         = caller.UserId,
                           OrganizationId = approval.OrganizationId,
                           MembershipId   = caller.MembershipId (validated server-side),
                           PermissionCode = "orchestration.approval.decide",   -- CP-13
                           Resource       = ResourceReference("Execution", executionId, orgId, "v<Version>"),
                           Environment    = AuthorizationEnvironment(
                                              Purpose = "orchestration.approval.decide",
                                              ExecutionMode = "Interactive",
                                              RequestedAt = now,
                                              CorrelationId = approval.CorrelationId)))
                   Outcome must be Allow. Deny or Indeterminate -> reject with the decision id.
5. STATE           approval.Status == Pending and now < ExpiresAt (otherwise approval_stale).
6. FINGERPRINT     caller-supplied expected fingerprint == approval.ApprovalFingerprint.
7. CONCURRENCY     conditional update WHERE Status='Pending' AND Version=@expected;
                   zero rows => 409 approval_already_resolved.
```

The Governance decision is recorded on the request as `ResolutionDecisionId` and copied into the audit trail. Per CP-13 the resource reference is the blocked **Execution** (with the approval id and its version carried as request attributes), so the approver's authority is evaluated in the same resource scope as the operation they are approving; the obligation that created the approval is referenced, never trusted.

### 4.2 Why Governance and not a new mechanism

The platform owns authorization in exactly one place ([ADR-008](../../../architecture/adr/ADR-008-governance-boundary.md), ADR-0007(../../../architecture/adr/0007-governance-enforcement.md)). An "approver role check" inside Orchestration would create a second authorization path with different evaluation semantics, defaults and audit. `orchestration.approval.decide` is a **proposed** catalog permission ([ADR-014](../../../architecture/adr/ADR-014-permission-catalog.md)); until it is added in a catalog release, approval is unavailable and the obligation path fails closed with `approval_permission_not_provisioned`. It is never temporarily mapped to an existing code.

### 4.3 Self-approval prohibition

The initiating user of the execution may approve **only if policy explicitly permits it**. The split is deliberate:

- Orchestration **supplies the fact**: the request carries a `selfApprovalRequested` attribute and the environment `Purpose` `orchestration.approval.decide`.
- Governance **decides the consequence**: a policy may deny self-approval outright, allow it for lower classification, or require dual control. Code supplies the fact; only policy decides.

Default posture (**Proposed**): self-approval is denied for operations whose `RiskClassification` is `Confidential` or above and permitted otherwise; absent any applicable policy the stricter behavior (deny) applies, consistent with default-deny in [ADR-010](../../../architecture/adr/ADR-010-deny-overrides.md).

Prohibited unconditionally, independent of policy:

- The executing agent: model output cannot approve; any model text claiming approval is inert data.
- The worker service identity: infrastructure principals are rejected by the request builder before Governance is consulted.
- A user whose membership in the execution's organization is not active (mandatory gate in Governance).

This restates [security-architecture.md](../../../security/security-architecture.md) ("Model instructions cannot grant access, alter permissions, or approve egress") and [ADR-023](../../../architecture/adr/ADR-023-human-approval.md).

### 4.4 Approver scope of authority

- A decision is **not transferable**: it cannot be replayed for a different `ApprovalRequest`, step or execution.
- A decision resolved under membership M binds the decision to that membership context; the decision remains auditable if the membership later changes, but no new decision can be made with an inactive membership.
- Dual control (two distinct approvers) is **not** implemented in V1: it requires a Governance construct not present in the current model. Recorded as open question Q-1.

## 5. Contract

```csharp
public sealed record RaiseApprovalCommand(
    Guid ExecutionId,
    int StepSequence,
    string ObligationCode,
    Guid DecisionId,
    string PolicySetVersion,
    string OperationKind,
    string RedactedOperationReferenceJson,
    string RiskClassification);

public sealed record DecideApprovalCommand(
    Guid ApprovalRequestId,
    Guid ExpectedVersion,
    string ExpectedFingerprint,
    ApprovalOutcomeChoice Choice,   // Approve | Reject
    string? Reason);

public sealed record ApprovalRequestResult(
    Guid ApprovalRequestId,
    string Status,
    Guid? ResolutionDecisionId,
    string? FailureReasonCode);

public interface IApprovalService
{
    Task<ApprovalRequestResult> RaiseAsync(
        RaiseApprovalCommand command, CancellationToken cancellationToken);

    Task<ApprovalRequestResult> DecideAsync(
        DecideApprovalCommand command, CancellationToken cancellationToken);

    Task<ApprovalRequestResult> RevokeAsync(
        Guid approvalRequestId, Guid expectedVersion, string reason,
        CancellationToken cancellationToken);
}
```

`RaiseAsync` recomputes the fingerprint server-side from stored step data; it **never accepts a caller-computed fingerprint** as authoritative, because a caller (including the model loop) must not be able to shape what the approver is shown differently from what will execute.

Creation is transactional with the step transition: the `ApprovalRequest` row, the `Pending` event, the step's `AwaitingApproval` outcome and the execution's `WaitingForApproval` state commit together. A crash before commit leaves no approval and the step is retried; a crash after commit leaves an approval found by `(execution_id, step_sequence)` — never two.

## 6. Expiration

| Parameter | Default | Configurable by | Ceiling |
|---|---|---|---|
| `ApprovalExpiration` | 24 h | Organization setting; Agent Version execution policy may shorten only | 7 days |
| Expiry sweep interval | 30 s | Deployment configuration | — |
| Reminder at | 50 % of the window | Organization setting | — |

Rules:

1. `ExpiresAt` is computed at creation from the effective expiration (shortest of organization value and agent policy) and is never extended afterwards. Extension would be a silent weakening.
2. Expiration is evaluated **authoritatively at resume time**, not by the sweep alone: an execution resuming after expiry fails its step with `approval_expired` even if the sweep has not run. The sweep releases waiting executions; it is not the source of truth.
3. An expired request is terminal. A later attempt to perform the operation creates a **new** `ApprovalRequest` (and a new notification), so approver load stays visible and is bounded by `MaxIterations`.
4. Waiting counts against `MaxExecutionDuration`: if the duration limit elapses while waiting, the execution terminates `TimedOut` and the request becomes `Revoked` by the system. **Proposed**; rationale: an unbounded approval queue must not become an unbounded resource hold.
5. Time is taken from the database `now()`, not worker clocks, so multiple workers cannot disagree about expiry.

## 7. Rejection

- A rejection requires a non-empty `ResolutionReason` (3–500 characters): an approver states why.
- The step's outcome becomes `Failed` with reason `approval_rejected` and category `Policy`. The step is **not** retried, and the parent loop receives a typed observation `{"approval":"rejected","operation":"...","reason":"..."}` as delimited untrusted data.
- By default the execution continues and the model may choose another path. The observation omits the approver's identity (visible only to users authorized for the trace, section 10).
- Repeated rejections are bounded by `MaxIterations`; a policy may additionally fail the execution on the first rejection for high classification.

## 8. Revocation

Revocation invalidates an approval that has not yet been consumed.

| Trigger | Who may trigger | Result |
|---|---|---|
| Requester cancels the turn/execution | user with `orchestration.execution.cancel` (CP-07) | `Revoked`; step `Failed`; execution cancelled per scope. |
| An ancestor execution is cancelled | Orchestration | `Revoked` by System; child step cancelled. |
| Operator withdraws the request | user holding `orchestration.execution.resume` (CP-08) acting on the execution | `Revoked`; step fails with `approval_revoked`; reason recorded. |
| Policy revision withdraws the obligation | Orchestration reacting to a Governance integration event | `Revoked`; step fails with `approval_obligation_withdrawn`. |
| Fingerprint or context changed | Orchestration at resume | `Superseded`, not `Revoked` (a new request is the remedy). |

Boundaries:

- A `Pending` request may be revoked at any time.
- An `Approved` request may be revoked **only before the operation begins executing**. Once execution starts, an in-flight call cannot be un-approved; the platform can only cancel the execution, and the result is then discarded exactly as for any cancellation.
- Revocation is idempotent: revoking a terminal request returns its current state with `already_terminal = true` and writes no new event.

## 9. Resumption and idempotent re-authorization

During the approval wait the world changes: the user may be deactivated, membership revoked, policy revised, the agent version retired, the tool destination de-listed, or the arguments altered by a retry. The resume path must therefore re-establish every fact it depends on.

### 9.1 Resume algorithm

```text
ON approval resolved (worker wakes the execution):

1. CLAIM        Worker claims the execution with its lease and current fencing token
                (see recovery-and-checkpointing.md, section 5).
2. LOAD STATE   Status must be WaitingForApproval; a wake for a different step -> stale, ignore.
3. LOAD REQUEST ApprovalRequest for (execution_id, step_sequence); missing -> fail step approval_missing.
4. STATE CHECK
   - Revoked     -> step outcome approval_revoked, stop.
   - Expired     -> step outcome approval_expired, stop.
   - Rejected    -> step outcome approval_rejected, stop (the step is never retried).
   - Superseded  -> step needs a new request, stop.
   - Pending     -> re-arm the wait (return to WaitingForApproval).
5. FINGERPRINT  Recompute from the step's persisted operation inputs using OperationFingerprintAlg.
                Mismatch -> mark Superseded (reason fingerprint_changed), require a new request, stop.
6. RE-AUTHORIZE Execute the operation's OWN authorization checkpoint again (for example tool.invoke for
                the effective user, with the current policy set version).
                Deny or Indeterminate -> step fails with authorization_denied or authorization_indeterminate;
                no side effect occurs; the approval is consumed and not reopened for this step.
7. IDEMPOTENCY  Look up tool_invocations by InvocationKey = SHA-256(execution_id | step_sequence |
                tool_id | tool_version | canonical(arguments)).
                - Found Completed -> reuse the recorded result; do NOT call the tool again.
                - Found InFlight  -> ReadOnly / IdempotentWrite: retry with the same key;
                                     NonIdempotentWrite: operator resolution (see recovery doc).
                - Not found       -> proceed to step 8.
8. EXECUTE      Perform the operation OUTSIDE any transaction, with timeout and cancellation token.
9. COMMIT       One short transaction: step result, invocation record, execution state, lease release.
                Unique (execution_id, step_sequence) makes a duplicate commit a no-op.
```

### 9.2 Why "idempotent re-authorization"

Three properties are combined and each is required:

1. **Re-authorization** — the decision taken at step creation is stale by construction (the wait can be 24 h). The decision that matters is the one evaluated at the moment of execution.
2. **Idempotent re-execution** — the resume path can run twice (retry, duplicate wake-up, worker restart). The `(execution_id, step_sequence)` key and the `InvocationKey` make the second run observe the first run's result instead of producing a second side effect.
3. **Idempotent status transitions** — every approval transition is a conditional update on `Status = Pending AND Version = @v`, so two approvers racing produce exactly one decision and one 409.

### 9.3 Wake-up is a durable fact

Marking the execution runnable commits in the same transaction as the approval transition; the pump claims runnable executions ([recovery-and-checkpointing.md](recovery-and-checkpointing.md)). In Split Host the approval is resolved in the Web Host process and the Worker discovers the runnable row by polling; no cross-process signalling is required for correctness, and a notification channel is a latency optimisation only. This addresses the ADR-023 operational implication directly.

### 9.4 Refusal cases

| Case | Behaviour |
|---|---|
| Two approvers decide concurrently | First commits; second receives 409 `approval_already_resolved` with the winning state. |
| Decision arrives after expiry | 409 `approval_stale`; the approver sees the expiry time. |
| Approver supplies a stale `expectedVersion` | 409 `approval_stale_state` including the current version and status. |
| Approval granted but execution was cancelled | Request is `Revoked`; resumption is refused and the attempt is audited. |
| Re-authorization denies after a grant | Step fails `authorization_denied`; the approval is recorded as consumed-but-unauthorized; no call is made. |

## 10. Audit trail

Every approval produces an immutable trail across four records, each with a distinct purpose:

| Record | Owner | Purpose | Content |
|---|---|---|---|
| `approval_requests` row | Orchestration | Current state and query | Status, timestamps, resolver ids, decision ids, fingerprint, version |
| `approval_request_events` | Orchestration | Transition history | Every from-to with actor, reason, decision id |
| Integration event `orchestration.approval.resolved` | Orchestration outbox | Downstream notification and reporting | Ids, status, timestamps; no payload |
| Audit projection | Observability | Security audit and retention | Request id, execution id, approver user and membership, decision id, obligation, fingerprint, preview hash; no operation payload |

Audited events: request raised, approved, rejected, expired, revoked, superseded, and **approver authorization denied** (a denied approval attempt is itself a security event). The preview **hash** is recorded so a later claim about what the approver saw can be verified against the stored redacted preview without storing another copy.

Retention follows the baseline: audit events 1 year, executions and their approval rows 90 days, dead letters until resolved. An approval linked to a dead-lettered execution is retained with it. Organization administrators cannot delete the approval trail.

## 11. The redacted approval preview

The approver must be able to judge the operation without receiving the raw payload. The preview is built by Orchestration from stored step data, always redacted, always classification-aware, and presented with an explicit "what you approve" framing.

### 11.1 Contents

| Section | Shown | Notes |
|---|---|---|
| What | Human-readable operation summary: tool display name and version, or "send data to external model", or "export knowledge" | From Tools/Models metadata, never from model-authored text. |
| Why | The agent's stated intent, sanitised to one line (max 240 chars, control characters stripped, links defused), labelled "Agent-stated intent (untrusted)" | Never presented as a justification the platform endorses. |
| Who | Effective user and membership display names, initiating user, agent name and version, session name | Names and ids; no credentials. |
| Where | Destination scheme and host only (never the full URL with query), organization, target resource names | Full URLs may embed secrets. |
| Data | Highest classification of the payload, byte count, item counts (for example "3 documents, 42 chunks"), field names when a schema is available | Content only when classification is Internal or lower and field policy permits; otherwise field names only. |
| Arguments | Redacted argument preview capped at 2 KB, secret-marked and classification-suppressed fields masked; hash of the full canonical arguments shown | The hash is the input to the fingerprint. |
| Effects | Declared side-effect class (ReadOnly, IdempotentWrite, NonIdempotentWrite), irrevocability statement, compensation availability | From Tools metadata. |
| Binding | Fingerprint short prefix, expiration timestamp, requesting execution id, correlation id | Lets the approver confirm the decision matches what will run. |

### 11.2 Suppression rules

1. Values whose classification exceeds the approver's clearance are **replaced** with `[suppressed: <classification>]`; never partially shown, and length is bucketed coarsely rather than exposed.
2. Fields marked secret in the tool's input schema are always replaced with `[secret]`, regardless of classification.
3. The preview is generated **once** at request creation and stored; the UI reads the stored preview, so the approver at decision time and the auditor later see identical text. Its hash is recorded in the audit projection.
4. The preview is never derived from model narrative beyond the single sanitised Why line: the model cannot dress up an operation for the approver.
5. Binary content, file bodies and document/chunk bodies are never included; only counts and names.

### 11.3 What the approver authorises versus what executes

The decision authorises the exact operation bound by the fingerprint, not "an operation like this". The preview is a *rendering* of that operation; if the preview could diverge from what executes, the fingerprint check at resume (section 9.1, step 5) fails and the request is superseded. Preview accuracy is therefore enforced structurally rather than by trust.

## 12. Testing

Mandatory scenarios:

1. **Model cannot approve** — approval-like text in model output changes no state; a call carrying an agent or worker principal is rejected before Governance.
2. **Approver without permission** — Governance Deny yields 403 with `DecisionId`; the request stays `Pending`; a denied-attempt audit event exists.
3. **Indeterminate approver decision** — treated as Deny, fail closed, request stays `Pending`.
4. **Self-approval** — denied by policy: the initiator's attempt is refused; permitted by policy: allowed and audited as self-approval.
5. **Expiry at resume** — request expires while waiting; `approval_expired` is returned even when the sweep has not run.
6. **Expiry sweep** — waiting executions are released within one sweep interval; none remains in `WaitingForApproval` past `ExpiresAt`.
7. **Rejection terminality** — a rejected step is never retried; a new attempt creates a new request.
8. **Fingerprint substitution** — arguments changed between approval and resume: request becomes `Superseded` and no call is made.
9. **Fingerprint stability** — identical arguments with different JSON key order produce the same fingerprint.
10. **Idempotent resume** — resume executed twice; the tool is invoked exactly once and the second run reuses the recorded result.
11. **Re-authorization after grant** — the effective user loses the permission while pending, then approves: the step fails `authorization_denied` and no side effect occurs.
12. **Concurrent approvers** — exactly one decision commits; the other receives 409.
13. **Revocation before execution** — an approved request revoked before execution never runs the operation.
14. **Cancellation during wait** — cancelling the execution revokes the request and wakes nothing.
15. **Permission not provisioned** — with `orchestration.approval.decide` absent from the catalog, obligations fail closed with `approval_permission_not_provisioned`.
16. **Preview redaction** — a payload containing an API key, a password and a Confidential document name renders as `[secret]`, `[secret]` and `[suppressed]`; searching the stored preview finds no raw value.
17. **Preview immutability** — the stored preview hash equals the hash recomputed from the stored preview.
18. **Crash between transition and wake-up** — kill the worker after the approval commit; recovery finds the runnable row and completes the step exactly once.

## 13. Proposed decisions and open questions

**Proposed**

- P-1: an append-only `approval_request_events` child is the audit truth, with `Status` as a projection. Rationale: approval disputes are about sequence, not only final state.
- P-2: waiting time counts against `MaxExecutionDuration`. Rationale: bounds resource hold and prevents approval debt from pinning executions indefinitely.
- P-3: the preview is generated once and stored with its hash rather than re-rendered. Rationale: approver and auditor must see identical content.
- P-4: the fingerprint covers the operation, not the stored preview. Rationale: it must bind what executes, not how it is presented.
- P-5: obligation naming `require_approval.<operation>`. Rationale: stable codes for policy diagnostics and reason codes.
- P-6: default expansion to Deny when policy is silent on self-approval for high classification. Rationale: fail closed.

**Open questions**

- Q-1: dual control (two approvers) requires a Governance construct for "N distinct approvers"; deferred, V1 has one approver per request.
- Q-2: approval delegation (an approver naming a substitute) is not modelled; would need a time-bounded assignment and its own audit.
- Q-3: whether an approved-but-unauthorized outcome should consume the approval permanently or allow re-authorization after remediation. Current answer: consume it; a new request asks the human again about a changed world.
- Q-4: notification channels (email, in-app, webhook) and delivery guarantees. Orchestration emits a durable event; delivery is an integration concern.

## 14. Related documents

- [Orchestration README](../README.md)
- [ReAct engine](react-engine.md) — where the obligation is discovered and the step blocks
- [Multi-agent coordination](multi-agent-coordination.md) — approvals inside child executions and cancellation propagation
- [Recovery and checkpointing](recovery-and-checkpointing.md) — lease claim, resume, idempotent transitions
- [Execution tracing](execution-tracing.md) — approval references in the trace
- [Tool invocation](tool-invocation.md) — the `InvocationKey` reused at resume
- [Authorization checkpoints](../security/authorization-checkpoints.md), [Execution identity](../security/execution-identity.md)
- [Governance domain model](../../governance/domain-model.md), [Governance contracts](../../governance/contracts.md), [Governance policy model](../../governance/policy-model.md)
- [ADR-014](../../../architecture/adr/ADR-014-permission-catalog.md), [ADR-018](../../../architecture/adr/ADR-018-execution-identity-and-on-behalf-of-authorization.md), [ADR-020](../../../architecture/adr/ADR-020-durable-execution-leasing-and-checkpointing.md), [ADR-021](../../../architecture/adr/ADR-021-tool-invocation-and-idempotency.md), [ADR-023](../../../architecture/adr/ADR-023-human-approval.md)
- [Security architecture](../../../security/security-architecture.md), [Threat model](../../../security/threat-model.md)
