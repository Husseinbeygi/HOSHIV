# Execution Identity and On-Behalf-Of Authorization

Status: normative for the Agents & Orchestration work package. The core decision is fixed by [ADR-018](../../../architecture/adr/ADR-018-execution-identity-and-on-behalf-of-authorization.md) (Proposed) and by the shared [working baseline](../PACKAGE-CONVENTIONS.md) section 2. Permission codes in this document are **Proposed** (see [ADR-014](../../../architecture/adr/ADR-014-permission-catalog.md)); they must be registered in the platform permission catalog before they become enforceable.

## 1. Purpose, scope and the problem this solves

An agent executes tools, retrieves documents and calls models without a human sitting in the loop for every step. The platform must still answer, deterministically and per operation: **who is acting, on whose behalf, with what authority, and for which resource**. Four failure modes motivate a dedicated model:

1. **Agent-as-subject.** If an agent held permissions, publishing a misconfigured agent would be privilege escalation, and configuration would become an authorization source. ADR-0007(../../../architecture/adr/0007-governance-enforcement.md) and [governance model](../../governance/domain-model.md) forbid this.
2. **Worker-as-subject.** If the worker service account authorized side effects, every execution would run with the union of all users' rights. The worker is infrastructure, not a person.
3. **Creator inheritance.** If execution inherited the agent creator's permissions, a private prototype in one membership would silently become an organization-wide capability.
4. **Snapshot freeze.** If the authorization state at session start were cached and reused, a revoked user would keep operating until the session ended.

This document defines the identity vocabulary, the immutable execution identity tuple, the on-behalf-of evaluation procedure, the delegation attenuation rule, the limits of the worker identity, and the invariants each must satisfy. The enforcement points themselves are catalogued in [authorization-checkpoints.md](authorization-checkpoints.md).

## 2. The six identity kinds

Six identities exist. They are distinct types with distinct owners and distinct authority, and the platform never substitutes one for another. Kinds 3–6 are not Governance subjects in V1.

| # | Identity kind | Owner module | Representative value | Is it a subject? | Authority held | Lifetime |
|---|---|---|---|---|---|---|
| 1 | Human user identity | Identity | `UserId` | Yes (with a membership) | Whatever Governance grants through role assignments and resource grants | Account lifetime; revalidated per request |
| 2 | Organization membership | Organizations | `MembershipId` for one `OrganizationId` | Yes (as `SubjectType = Membership`) | Role assignments scoped to that membership | Membership lifetime; revalidated per checkpoint |
| 3 | Agent identity | Agents | `AgentId` + `AgentVersionId` | **No** — a *resource* | None. The agent holds no permissions and is never a request subject | Agent lifetime; a version is immutable |
| 4 | Execution identity | Orchestration | `ExecutionIdentity` tuple (section 3) | **No** — an *evaluation context* | None of its own; borrows (1) and (2) | One execution |
| 5 | Conversation session identity | Conversations | `SessionId` (+ `TurnEpoch`) | **No** — a *resource/scope* | None | Session lifetime |
| 6 | Worker service identity | Host/infrastructure | `WorkerIdentity` (process/host credential) | **No** — infrastructure | Infrastructure operations only (section 6) | Process lifetime |

**Invariant I-1.** No authorization decision is ever evaluated with an Agent, an Execution, a Session or the Worker as the `UserId` or `MembershipId`. A request that cannot name a human user and an active membership is denied before the PDP is called.

**Invariant I-2.** An agent capability (declared intent, [ADR-027](../../../architecture/adr/ADR-027-agent-capability-model.md)) is not a permission. Capability coverage is an additional gate *on top of* a Governance Allow, never a source of Allow.

**Invariant I-3.** The worker service identity appears in exactly two places in the authorization path: lease claiming and outbox dispatch. It never appears in an `AuthorizationRequest` evaluated for a business operation.

### 2.1 Why the execution identity is not a Governance subject in V1

Governance records service and agent execution identities as future subject types and keeps `RoleAssignment.SubjectType` at `User`/`Membership`. Adding an execution subject would require a fourth subject/scope combination, role-delegation rules for a non-human actor, and revocation semantics for a principal that does not exist between executions. On-behalf-of evaluation achieves the same least-privilege outcome with the subject types Governance already supports.

**Proposed**, rationale: no change to Governance is needed and the revocation model stays identical to the human case. **Open question:** whether `ScheduledAutomation` executions (no live user) should later warrant a governed service subject with explicit export/egress limits; deferred until a scheduled-execution requirement is validated.

## 3. The `ExecutionIdentity` tuple

The tuple is created once at execution start, is immutable for the life of the execution, and is persisted on the `agent_executions` row.

```csharp
public enum InitiatorKind
{
    InteractiveUser,
    ScheduledAutomation
}

/// Immutable. Persisted on orchestration.agent_executions.
public sealed record ExecutionIdentity(
    Guid EffectiveUserId,
    Guid EffectiveMembershipId,
    Guid OrganizationId,
    Guid AgentId,
    Guid AgentVersionId,
    Guid ExecutionId,
    Guid SessionId,
    InitiatorKind InitiatorKind,
    Guid? ResponsibleUserId,      // required when InitiatorKind = ScheduledAutomation
    Guid AuthorizationEpoch,      // set at start; see section 4.4
    DateTimeOffset CreatedAt);
```

| Field | Source | Trust requirement | Purpose |
|---|---|---|---|
| `EffectiveUserId` | Authenticated server context at start | Never accepted from the request body | The subject of every on-behalf-of evaluation |
| `EffectiveMembershipId` | Validated membership for `OrganizationId` | Server-resolved, revalidated each checkpoint | Subject scope |
| `OrganizationId` | Session or agent scope, resolved server-side | Must match both agent and session organization | Boundary; never client-asserted |
| `AgentId`, `AgentVersionId` | Execution pin ([ADR-016](../../../architecture/adr/ADR-016-immutable-agent-versioning.md), [ADR-017](../../../architecture/adr/ADR-017-session-snapshot-semantics.md)) | Immutable; no rebinding mid-execution | Becomes `ResourceReference.ResourceType = "AgentVersion"` |
| `ExecutionId` | Orchestration | Server-generated | Correlation, trace, approval binding |
| `SessionId` | Conversations | Server-generated | Correlation, conversation scope |
| `InitiatorKind` | Request type | Determined by entry point, not by payload | Policy condition, audit |
| `ResponsibleUserId` | Configured owner of the scheduled job | Required for `ScheduledAutomation` | The human accountable when no live user is present |
| `AuthorizationEpoch` | Governance authorization epoch at start | Server-observed | Detects revocation since start |
| `CreatedAt` | Clock | Server clock | Audit |

**Invariant I-4.** `ExecutionIdentity` carries no token, no permission list and no role set. It is a set of identifiers; authority is always resolved live by Governance.

**Invariant I-5.** A `ScheduledAutomation` execution without `ResponsibleUserId` is rejected at creation (fail closed), because it would have no human on whose behalf to evaluate.

**Persistence.** Columns on `orchestration.agent_executions`: `effective_user_id uuid not null`, `effective_membership_id uuid not null`, `organization_id uuid not null`, `agent_id uuid not null`, `agent_version_id uuid not null`, `session_id uuid not null`, `initiator_kind varchar(30) not null`, `responsible_user_id uuid null`, `authorization_epoch uuid not null`, `created_at timestamptz not null`. No cross-schema foreign keys; these are scalar references to Identity, Organizations, Agents and Conversations.

## 4. On-behalf-of evaluation against Governance

The platform uses the single canonical Governance contract from [Governance contracts](../../governance/contracts.md) unchanged. There is no second authorization mechanism, no execution-specific policy engine and no local allow list.

```csharp
// Governance.Contracts — reused verbatim, not redefined here.
public sealed record AuthorizationRequest(
    Guid UserId,
    Guid OrganizationId,
    Guid? MembershipId,
    string PermissionCode,
    ResourceReference Resource,
    AuthorizationEnvironment Environment);

public sealed record ResourceReference(
    string ResourceType,
    string ResourceId,
    Guid OrganizationId,
    string? ResourceVersion = null);

public sealed record AuthorizationEnvironment(
    string Purpose,
    string ExecutionMode,
    DateTimeOffset RequestedAt,
    string? CorrelationId);
```

### 4.1 Mapping rules

Every evaluation during execution projects the tuple into the request with the following fixed mapping. The mapping is code, not policy: it cannot be widened by configuration.

| `AuthorizationRequest` field | Value | Rule |
|---|---|---|
| `UserId` | `EffectiveUserId` | The human on whose behalf the operation runs |
| `OrganizationId` | `OrganizationId` | Server-resolved at start; never client-asserted |
| `MembershipId` | `EffectiveMembershipId` | Revalidated by Organizations at evaluation time |
| `PermissionCode` | The operation's catalog permission | See the checkpoint catalogue, section 3 |
| `Resource.ResourceType` | `AgentVersion`, `Tool`, `KnowledgeSource`, `ModelProfile`, `Conversation`, `Execution` | The object of the operation, not the actor |
| `Resource.ResourceId` | Resource identifier | The specific tool/knowledge/agent/execution |
| `Resource.OrganizationId` | `OrganizationId` | Must equal the resource owner organization |
| `Resource.ResourceVersion` | Pinned version id where one exists | Enables version-aware policy |
| `Environment.Purpose` | `agent.execute`, `tool.invoke`, `knowledge.retrieve`, `model.use.external`, `data.external.transmit`, `orchestration.trace.read`, `conversation.read` | Purpose binding |
| `Environment.ExecutionMode` | `Interactive` or `Automated` from `InitiatorKind` | `ScheduledAutomation` maps to `Automated` |
| `Environment.RequestedAt` | Server clock at the checkpoint | Freshness |
| `Environment.CorrelationId` | `ExecutionId` (+ `step_sequence`) | Traceability |

### 4.2 Decision handling

Governance returns `AuthorizationDecision(DecisionId, Outcome, ReasonCode, PolicySetVersion, EvaluatedAt)`. Orchestration handles it uniformly at every checkpoint:

| `Outcome` | Handling | Terminal effect |
|---|---|---|
| `Allow` | Proceed | Persist a decision *reference* only: `DecisionId`, `Outcome`, `ReasonCode`, `PolicySetVersion`, `EvaluatedAt` |
| `Deny` | Stop the step; classify the reason; the execution transitions to `Failed` (or `Cancelled` if the user cancelled) | Record the reference; no side effect occurs |
| `Indeterminate` | Treated as `Deny` ([ADR-010](../../../architecture/adr/ADR-010-deny-overrides.md)) | Same as `Deny`; `reason_code` records the indeterminate cause |
| Transport failure / timeout / unauthenticated PDP call | Fail closed: `Deny` with `reason_code = governance_unavailable` | The step does not execute |

**Invariant I-6.** Orchestration never stores an `Allow` as reusable evidence. A decision is valid only for the checkpoint that requested it, for the resource version it named, and for the policy set version it recorded. A later step re-evaluates; it does not reuse a `DecisionId` as proof.

**Invariant I-7.** Orchestration may not construct an Allow. The decision type is produced only by Governance; Orchestration records references.

### 4.3 Sequence: one authorization decision during execution

```mermaid
sequenceDiagram
    autonumber
    participant W as "Orchestration worker"
    participant O as "Orchestration application"
    participant G as "Governance PDP"
    participant Org as "Organizations"
    participant Id as "Identity"
    participant T as "Tools adapter"

    W->>O: "resume step (execution, step, lease token)"
    O->>O: "load ExecutionIdentity, state, pinned versions"
    O->>Id: "IUserStatusQuery.GetStatus(EffectiveUserId)"
    Id-->>O: "Active"
    O->>Org: "IMembershipAccessQuery.Validate(MembershipId, OrganizationId)"
    Org-->>O: "Active"
    O->>G: "EvaluateAsync(AuthorizationRequest on behalf of EffectiveUserId)"
    G->>G: "mandatory gates, deny-overrides, policy evaluation"
    alt "Outcome = Allow"
        G-->>O: "AuthorizationDecision(Allow, DecisionId)"
        O->>O: "persist decision reference on step"
        O->>T: "invoke tool (outside transaction)"
        T-->>O: "result or error"
    else "Outcome = Deny or Indeterminate"
        G-->>O: "AuthorizationDecision(Deny or Indeterminate)"
        O->>O: "persist reference, transition step then execution to Failed"
        Note over O,T: "no side effect, no model context expansion"
    else "PDP unavailable or timeout"
        O->>O: "fail closed, reason_code = governance_unavailable"
    end
```

### 4.4 Freshness and revocation

1. **Every checkpoint re-evaluates.** There is no decision cache for execution operations in V1 ([policy model](../../governance/policy-model.md) section 8).
2. **Membership and user status are re-read from their owning modules** at each checkpoint; Governance's mandatory gates then reject a revoked membership.
3. **`AuthorizationEpoch`** detects revocation cheaply between steps: when Governance's authorization epoch advances (role, policy or membership change), a running execution observes a mismatch at the next stage boundary and fails closed with `reason_code = authorization_epoch_changed`. **Proposed**, rationale: catches revocation even for checkpoints whose permission evaluation would still pass by coincidence; the epoch is a *detector*, not an authorization bypass.
4. **Session snapshots never freeze permissions.** The pinned agent and model-profile versions ([ADR-017](../../../architecture/adr/ADR-017-session-snapshot-semantics.md)) pin *configuration*; authorization is always live.
5. **Background time-of-check work is forbidden.** No long-lived decision is produced at execution start for later use.

## 5. Delegation attenuation

Multi-agent delegation ([ADR-022](../../../architecture/adr/ADR-022-multi-agent-delegation-with-attenuation.md)) is the operation where privilege escalation is most likely. A parent agent may delegate to a child only within the intersection of its own authority and the child's declared capability.

### 5.1 The attenuation formula

For a delegation from parent execution `P` to child agent version `C`:

```text
EffectiveAuthority(E) = { p in Permissions | Governance.Allows(EffectiveUser(E), p, Resource(E)) }
                       INTERSECT
                       DeclaredCapabilities(AgentVersion(E))

Authority(P -> C) = EffectiveAuthority(P)
                    INTERSECT EffectiveAuthority(C)
                    INTERSECT Permissions permitted by the parent's delegation bindings
```

Three structural consequences follow and are enforced by code:

1. **Monotonic non-increase.** `Authority(delegated) subset-of Authority(parent)`. A child can never hold authority the parent lacks, because the subject is the same effective user and the capability set is intersected.
2. **Per-delegation evaluation.** The `agent.delegate` check for a specific target is evaluated *each time* a delegation occurs, not once per execution.
3. **Depth bound.** `MaxDelegationDepth` default 3, hard cap 5 ([ADR-019](../../../architecture/adr/ADR-019-react-engine.md)). Depth is checked before the child execution starts.

### 5.2 Delegation invariants

| Id | Invariant | Failure behaviour |
|---|---|---|
| D-1 | The child execution's `ExecutionIdentity` inherits parent `EffectiveUserId`, `EffectiveMembershipId` and `OrganizationId` unchanged | Cannot express delegation without a human — rejected at creation |
| D-2 | The child agent must be a declared delegation target of the parent agent version | Denied with `delegation_target_not_declared` |
| D-3 | The child must be resolvable in the same organization, or be Platform-owned with `Public` visibility | Denied with `delegation_cross_organization` |
| D-4 | Budget consumed by children is charged to the parent budget | Parent `MaxTotalTokens`/`MaxToolCalls` accounting includes descendants |
| D-5 | Delegation depth recorded on each child execution | Depth > cap is rejected before creation |
| D-6 | Child results return to the parent as **untrusted data parts**, never as instructions | See [prompt-injection-defense.md](prompt-injection-defense.md) |

**Proposed**, rationale: intersection semantics need no Governance change and preserve Deny-Overrides, since each child operation is still individually evaluated. **Open question:** whether attenuation should also intersect *budgets* per child (a child cap) in addition to the aggregate parent budget.

## 6. Worker service identity limits

The Worker host (Split Host) or the hosted service pump (All-in-One) runs background work. Its identity is an infrastructure credential, not a user.

**May do:**

| Operation | Why | Enforcement |
|---|---|---|
| Claim a lease on an execution row (`lease_owner_id`, fencing token) | Scheduling progress | Conditional update on `agent_executions` |
| Heartbeat its own lease | Crash detection | Fencing-token predicate |
| Write step results and checkpoints for leased executions | Durability | Must present its current fencing token |
| Read outbox rows and publish integration events | Reliable delivery | Outbox dispatcher identity |
| Emit telemetry and secure records (redacted, write-time) | Observability | Write-time redaction engine |

**Must never do:**

1. Appear as `UserId`/`MembershipId` in an `AuthorizationRequest` for a business operation (I-3).
2. Publish, deprecate or retire an agent version.
3. Grant, revoke or modify roles, policies, bindings or resource grants.
4. Approve or reject an `ApprovalRequest` ([ADR-023](../../../architecture/adr/ADR-023-human-approval.md) — the worker is not a human).
5. Read secure trace payloads outside an execution's own step writes.
6. Change `ExecutionIdentity`, the agent pin, or an organization boundary.
7. Bypass egress policy because it is "internal".

### 6.1 Invariants for the worker identity

| Id | Invariant | Failure behaviour |
|---|---|---|
| W-1 | The worker carries no business permissions in the permission catalog | It cannot be assigned `agent.*`, `orchestration.*` or `conversation.*` permissions |
| W-2 | A step write without a valid fencing token is rejected | Stale worker write is a no-op; the execution is owned by the newer lease holder |
| W-3 | Approval decisions require an authenticated human session, never the worker credential | Approval endpoint rejects the worker credential |
| W-4 | The worker cannot extend its own lease after losing it | Fencing-token predicate makes the write fail even if it attempts |
| W-5 | Every side effect the worker performs on behalf of an execution carries a persisted `DecisionId` reference | A step lacking a decision reference cannot commit |

**Deployment note.** In All-in-One the same process holds both credentials; the code paths are still separated by interface, so moving to Split Host changes no authorization behaviour ([ADR-0001](../../../architecture/adr/0001-modular-monolith.md), [deployment model](../../../operations/deployment-model.md)).

## 7. Failure behaviour summary

| Condition | Behaviour | Observable result |
|---|---|---|
| Membership revoked mid-execution | Deny at next checkpoint | Execution `Failed`, `reason_code = membership_inactive` |
| Role revoked mid-execution | Deny at next checkpoint for the affected permission | Execution `Failed`, `reason_code = permission_required` |
| Authorization epoch advanced, permissions still valid | Epoch mismatch detected | Execution `Failed`, `reason_code = authorization_epoch_changed` |
| PDP unreachable | Fail closed | Execution `Failed`, `reason_code = governance_unavailable` |
| PDP returns `Indeterminate` | Treated as Deny | Execution `Failed` with the indeterminate cause recorded |
| Scheduled execution with no `ResponsibleUserId` | Rejected at creation | HTTP 400 `responsible_user_required` |
| Delegation to an undeclared target | Denied | Child not created; parent step fails with `delegation_target_not_declared` |
| Stale worker resumes after lease expiry | Write rejected | No state change; new owner continues |

## 8. Persistence

| Record | Owner | Schema.table | Contents | Cross-module reference discipline |
|---|---|---|---|---|
| Execution identity fields | Orchestration | `orchestration.agent_executions` | The tuple columns from section 3 | Scalar ids only; no FKs to `identity`, `organizations`, `agents`, `conversations` |
| Decision reference per step | Orchestration | `orchestration.execution_steps` (+ `tool_invocations`, `model_invocations`) | `decision_id`, `outcome`, `reason_code`, `policy_set_version`, `evaluated_at` | Governance's decision record remains authoritative evidence |
| Delegation record | Orchestration | `orchestration.execution_steps` (`step_kind = Delegation`) and child execution row | Parent/child execution ids, depth, target agent version | — |
| Approval binding | Orchestration | `orchestration.approval_requests` | Approver id, fingerprint, decision id, state | — |

Orchestration persists decision **references** only. The full Governance decision remains Governance's evidence, keyed by `DecisionId`.

## 9. Authorization

The identity model itself is not an authorization feature; it is the *input* to authorization. The operation that reads an execution, its trace or its approvals is authorized like any other resource read, on behalf of the requesting human, not the execution's initiator. Two humans may therefore see different parts of the same execution according to their own grants.

| Operation | Permission code (Proposed) | Checkpoint |
|---|---|---|
| Start an execution | `agent.execute` | CP-04 |
| Cancel an execution | `orchestration.execution.cancel` | CP-09 |
| Read execution status | `orchestration.execution.read` | CP-05, CP-06 |
| Read trace payloads | `orchestration.trace.read` | CP-14 |
| Decide an approval | `orchestration.approval.decide` | CP-13 |

## 10. Testing

| Id | Test | Type |
|---|---|---|
| T-EI-1 | An `AuthorizationRequest` built from any execution path always carries the effective human user and membership | Unit + architecture test |
| T-EI-2 | No `AuthorizationRequest` in the codebase uses the worker or agent as subject | Architecture test over call sites |
| T-EI-3 | Revoking membership mid-execution fails the execution at the next checkpoint | Integration (Testcontainers, PostgreSQL) |
| T-EI-4 | Revoking a role mid-execution fails the execution at the next checkpoint | Integration |
| T-EI-5 | PDP timeout results in a failed step and no tool side effect | Integration with a fault-injecting PDP stub |
| T-EI-6 | `Indeterminate` is handled identically to `Deny` | Unit |
| T-EI-7 | Delegation to an undeclared target is denied; a child never exceeds the parent's authority | Integration |
| T-EI-8 | Delegation depth beyond the hard cap (5) is rejected | Integration |
| T-EI-9 | A stale worker write after lease expiry is a no-op | Fault injection |
| T-EI-10 | Scheduled execution without a responsible user is rejected | Unit |
| T-EI-11 | A cancelled execution reaches a terminal state and frees the session turn | Integration |

## 11. Related documents

- [Authorization checkpoints](authorization-checkpoints.md) — every PEP and its evaluation timing.
- [Prompt injection defence](prompt-injection-defense.md) — why the model cannot be the authority.
- [Agents & Orchestration threat model](threat-model.md) — STRIDE threats against these identities.
- [Governance contracts](../../governance/contracts.md) — the canonical request/decision types.
- [Governance authorization and enforcement](../../../security/governance-authorization.md) — mandated enforcement points.
- [ADR-018](../../../architecture/adr/ADR-018-execution-identity-and-on-behalf-of-authorization.md), [ADR-022](../../../architecture/adr/ADR-022-multi-agent-delegation-with-attenuation.md), [ADR-020](../../../architecture/adr/ADR-020-durable-execution-leasing-and-checkpointing.md), [ADR-023](../../../architecture/adr/ADR-023-human-approval.md).
