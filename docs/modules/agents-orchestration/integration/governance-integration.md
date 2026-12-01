# Governance Integration — PEP to PDP Mapping

Status: **Proposed** integration document. The authorization mechanism it uses is **Fixed** by existing documentation and is reused without modification: [Governance contracts](../../governance/contracts.md), [Governance domain model](../../governance/domain-model.md), [Governance policy model](../../governance/policy-model.md), [governance authorization and enforcement](../../../security/governance-authorization.md), [ADR-007](../../../architecture/adr/0007-governance-enforcement.md), [ADR-008](../../../architecture/adr/ADR-008-governance-boundary.md), [ADR-010](../../../architecture/adr/ADR-010-deny-overrides.md). Everything this package adds — the checkpoint identifiers, the proposed permission codes, the revocation epoch, the decision verifier — is labelled **Proposed**.

## 1. Scope, and the one thing this document does not do

This document defines **where** Agents, Orchestration and Conversations ask Governance for a decision, **what** they send, **what** they do with the answer, and **how** the answer is referenced later without being recreated. It does not define how a decision is computed. Evaluation semantics — mandatory gates, deny-overrides, indeterminate-is-deny, policy composition, caching rules — remain exclusively Governance's ([ADR-008](../../../architecture/adr/ADR-008-governance-boundary.md), [ADR-010](../../../architecture/adr/ADR-010-deny-overrides.md)).

Three prohibitions are absolute and are enforced by architecture tests:

1. **No second authorization mechanism.** There is exactly one contract family: `IAuthorizationService.EvaluateAsync`. No module implements its own permission table, its own role model, its own ACL evaluator or its own "isAdmin" shortcut.
2. **No caller-constructed Allow.** `AuthorizationDecision` is produced only by the trusted Governance implementation. No module may instantiate it, deserialize it from a request body, or accept a boolean in its place ([Governance contracts](../../governance/contracts.md) section 1).
3. **Agent capabilities are not permissions.** A `cap:`-prefixed capability is a declaration about an agent version's design; it can only add a narrowing gate on top of a Governance `Allow`. It can never produce an `Allow` and is never compared one-to-one with a bare permission code.

## 2. Vocabulary this document uses

| Term | Meaning in this package | Stability |
|---|---|---|
| PEP | Policy Enforcement Point — the Application-layer code that builds a request and enforces the answer. In Agents this is a command handler; in Orchestration the ReAct engine stage; in Retrieval the candidate filter; in Tools the invoker guard. | **Fixed** concept ([governance authorization](../../../security/governance-authorization.md) section 1) |
| PDP | Policy Decision Point — Governance. | **Fixed** |
| Checkpoint | A named PEP, `CP-01` to `CP-16`, closed set. | **Proposed**, canonical register in [authorization checkpoints](../security/authorization-checkpoints.md) |
| Permission code | A bare, platform-owned Governance catalog code, e.g. `agent.execute`. | **Proposed** until registered by a Governance catalog release ([ADR-014](../../../architecture/adr/ADR-014-permission-catalog.md)) |
| Capability code | A `cap:`-prefixed declaration stored in Agents, e.g. `cap:tool.invoke`. | **Proposed** ([ADR-027](../../../architecture/adr/ADR-027-agent-capability-model.md)) |
| Decision reference | The persisted `AuthorizationReference`: `DecisionId`, `Outcome`, `ReasonCode`, `PolicySetVersion`, `EvaluatedAt`. Evidence, never a capability. | **Proposed** |
| Revocation epoch | A monotonic, organization-scoped counter Governance advances on authorization-relevant change; used only as a *detector*. | **Proposed** |

## 3. What is documented, what is proposed

| Item | Status | Source |
|---|---|---|
| `IAuthorizationService`, `AuthorizationRequest`, `ResourceReference`, `AuthorizationEnvironment`, `AuthorizationDecision`, `AuthorizationOutcome` | **Fixed** | [Governance contracts](../../governance/contracts.md) sections 2 to 4 |
| Mandatory gates, deny-overrides, indeterminate-is-deny, fail-closed PEPs | **Fixed** | [Governance domain model](../../governance/domain-model.md) section 6, [ADR-010](../../../architecture/adr/ADR-010-deny-overrides.md) |
| Role assignments for platform (`User`) and organization (`Membership`) scopes; membership revalidated at authorization time | **Fixed** | [ADR-013](../../../architecture/adr/ADR-013-role-assignment-scopes.md), [domain model](../../governance/domain-model.md) section 3.2 |
| Resource grants are narrow and never bypass membership, organization boundary or mandatory policy | **Fixed** | [domain model](../../governance/domain-model.md) section 3.5, [ADR-009](../../../architecture/adr/ADR-009-rbac-abac-acl.md) |
| Revocation must be effective for subsequent checks; a cache must be invalidated or bounded | **Fixed** (principle) | [policy model](../../governance/policy-model.md) section 8 |
| On-behalf-of evaluation of the effective user during execution | **Fixed** by [ADR-018](../../../architecture/adr/ADR-018-execution-identity-and-on-behalf-of-authorization.md) (Proposed) | [execution identity](../security/execution-identity.md) |
| The `CP-01` to `CP-16` register, its operation-to-checkpoint mapping and permission codes | **Proposed** | [authorization checkpoints](../security/authorization-checkpoints.md) |
| The revocation epoch, its transport and its observable behaviour | **Proposed** | this document, section 7 |
| `IAuthorizationDecisionVerifier` | **Proposed** | this document, section 9 |
| Timeouts, suspension versus failure, failure codes | **Proposed** | this document, sections 8 and 11 |
| Agent/service execution identities as first-class Governance subjects | **Deferred** | [Governance domain model](../../governance/domain-model.md) section 8 |

## 4. Architecture: one PDP, sixteen checkpoints, three libraries of PEPs

```mermaid
flowchart LR
    subgraph APPS["Application layer PEPs"]
        A["Agents handlers"]
        O["Orchestration engine stages"]
        C["Conversations handlers"]
    end
    subgraph OTHER["Module-internal PEPs"]
        R["Retrieval candidate filter"]
        T["Tools invoker guard"]
        M["Models egress guard"]
    end
    G["Governance PDP IAuthorizationService"]
    D["governance.authorization_decisions"]
    A -->|CP-01 CP-02 CP-03 CP-15| G
    O -->|CP-04 CP-05 CP-06 CP-07 CP-08 CP-09 CP-10 CP-11 CP-12 CP-13 CP-14| G
    C -->|CP-16| G
    R --> G
    T --> G
    M --> G
    G --> D
    G -. "AuthorizationDecision" .-> A
    G -. "AuthorizationDecision" .-> O
    G -. "AuthorizationDecision" .-> C
```

The arrow into Governance is always the same shape: one `AuthorizationRequest`, one `CancellationToken`, one `AuthorizationDecision` back. Modules differ only in the resource they name and the permission they require.

## 5. Request construction rules (binding for every PEP)

| Field | Rule | Why |
|---|---|---|
| `UserId` | The authenticated user taken from server-side request context. During execution it is `ExecutionIdentity.EffectiveUserId` loaded from the execution row, never a value in a message or tool argument. | Prevents client-supplied and model-supplied principal substitution |
| `OrganizationId` | The organization validated by Organizations for this request, equal to the execution's `organization_id`. | Cross-organization probing must fail at the mandatory gate, not at a module filter |
| `MembershipId` | The validated membership for organization-scoped requests; `null` only for platform-scoped operations performed by a platform subject. | Governance revalidates membership status at evaluation time |
| `PermissionCode` | Bare and catalog-owned. A capability code in this field is a defect and fails a contract test. | Prevents capability-as-permission substitution |
| `Resource.ResourceType` | One of the catalog resource types: `Agent`, `AgentVersion`, `Execution`, `Conversation`, `KnowledgeSource`, `Tool`, `ModelProfile`, `Organization`. | Makes policy authoring and decision evidence meaningful |
| `Resource.ResourceId` | The owning module's identifier as a string. | Governance stores external identifiers as opaque values |
| `Resource.ResourceVersion` | The module's concurrency version when the decision depends on a specific version, e.g. `Agent.Version`, `Execution.Version`. | Lets a decision be bound to what was actually assessed |
| `Environment.Purpose` | The operation verb, e.g. `agent.execute`, `tool.invoke`, `orchestration.approval.decide`. | Policy conditions and audit readability |
| `Environment.ExecutionMode` | `Interactive`, `Background`, or `System` for platform-administration use cases. Execution operations pass the execution's mode. | Lets policy distinguish an attended action from an unattended one |
| `Environment.RequestedAt` | Database or server clock at the moment of the call. | Deterministic evidence; never a client timestamp |
| `Environment.CorrelationId` | The request or execution correlation id. | Joins the decision to the trace without copying payload |

**Invariant G-01.** No request is built from a value that originated in model output, retrieved content or tool output. Executable content can name resources; it can never name a principal, an organization, a membership or a permission.

## 6. PEP to PDP mapping — every checkpoint

The checkpoint register is canonical in [authorization checkpoints](../security/authorization-checkpoints.md). Each row below states which module owns the PEP, the exact request the PEP builds, the local pre-gates that may only narrow the outcome, and the failure behaviour.

### 6.1 Agents checkpoints

| CP | Operation | PEP (handler) | `ResourceType` / `ResourceId` | Permission (Proposed) | Fail-closed behaviour |
|---|---|---|---|---|---|
| CP-01 | Create agent; clone an agent into a target organization | `CreateAgentHandler`, `CloneAgentHandler` | `Organization` / target `OrganizationId` | `agent.create` | Deny on PDP error; no row, no draft, no outbox event |
| CP-02 | Read agent, list agents, read version history; also the **source read** half of a clone | `GetAgentHandler`, `ListAgentsHandler`, `GetVersionHistoryHandler` | `Agent` / `AgentId` | `agent.read` | Deny returns `403` or a non-enumerating `404`; a list returns an empty page, never a partial page |
| CP-03 | Update draft, change visibility, share or revoke a share, archive | `UpdateDraftHandler`, `ChangeVisibilityHandler`, `ShareAgentHandler`, `RevokeShareHandler`, `ArchiveAgentHandler` | `Agent` / `AgentId`, `ResourceVersion` = `Agent.Version` | `agent.update`, `agent.share`, `agent.delete` | Deny on PDP error; no draft row and no share row written |
| CP-15 | Publish, deprecate, retire, roll back | `PublishVersionHandler`, `DeprecateVersionHandler`, `RetireVersionHandler`, `RollbackHandler` | `AgentVersion` / target `AgentVersionId` | `agent.publish` | Deny on PDP error; the draft is preserved untouched |

**Bindings inside these handlers** (proposed; rationale: a share is a grant, therefore granting one must be authorized as a grant operation and not as an ordinary draft edit):

- `agent.share` is a **distinct permission** from `agent.update`, checked at CP-03. Holding draft-edit rights does not imply the right to hand access to another membership.
- `agent.delete` (archive) and the proposed `agent.purge` are distinct; purge additionally requires the Orchestration reference check in section 6.2, so an archive cannot become a data-destroying operation.
- A left-behind draft after a Deny is impossible: CP-03 is evaluated **before** the transaction opens, and the handler writes nothing when the outcome is not `Allow`.

**Clone is two checkpoints, not one.** A clone creates a new agent in the target organization from an immutable source version, so it requires both the create-class decision on the target and the read decision on the source:

```
AUTHORIZE  CP-01  agent.create  on ResourceReference("Organization", targetOrganizationId, targetOrganizationId)
           EMPTY,   no row, no event
AUTHORIZE  CP-02  agent.read    on ResourceReference("Agent", sourceAgentId, sourceAgent.OrganizationId,
                                 "v" + sourceAgent.Version)
           DENY,    no row; the refusal is non-enumerating: the caller sees the same 404 as for an unknown agent
COPY       inside one agents-schema transaction: new Agent row (status Active, visibility of the request,
           cloned_from_agent_version_id = source version), new Draft version copied from the source content,
           change-log row recording both DecisionIds under metadata.sourceDecisionId / targetDecisionId
```

Both `DecisionId` values are recorded on the change-log entry. Neither is reused as proof; the copy is performed only because both decisions returned `Allow` for this specific operation.

### 6.2 Orchestration checkpoints

| CP | Operation | PEP (stage or handler) | `ResourceType` / `ResourceId` | Permission (Proposed) | Fail-closed behaviour |
|---|---|---|---|---|---|
| CP-04 | Start an execution | `StartExecutionHandler`, ReAct stage 1 at claim time | `AgentVersion` / `AgentVersionId` | `agent.execute` | No execution row; `403 permission_denied` |
| CP-05 | Read execution, status, steps, approval list | `GetExecutionHandler`, `GetExecutionStatusHandler`, `ListExecutionStepsHandler` | `Execution` / `ExecutionId` | `orchestration.execution.read` | No projection, no partial body |
| CP-06 | Open or re-attach the SSE stream | `StreamExecutionEventsHandler`, evaluated once per connection and again at each reconnect | `Execution` / `ExecutionId` | `orchestration.execution.read` | Connection refused before the first frame; not even a heartbeat |
| CP-07 | Cancel an execution | `CancelExecutionHandler` | `Execution` / `ExecutionId` | `orchestration.execution.cancel` | No `cancel_requested_at` written; the execution continues |
| CP-08 | Resume a suspended or dead-lettered execution | `ResumeExecutionHandler`, pump re-claim | `Execution` / `ExecutionId` | `orchestration.execution.resume` | State unchanged; attempt counter untouched |
| CP-09 | Invoke a model | ReAct stage 5 | `ModelProfile` / `ModelProfileVersionId` | `orchestration.model.invoke`, plus `model.use.external` when the resolved route is remote | Step fails closed; execution `Failed` with `reason_code = authorization_denied` |
| CP-10 | Retrieve knowledge into context | ReAct stage 4, delegated to Retrieval's candidate filter | `KnowledgeSource` / `KnowledgeSourceId` per candidate | `knowledge.retrieve` | Candidate removed; if every candidate is removed the step completes with an empty context and records the removal count |
| CP-11 | Invoke a tool | ReAct stages 9 and 10 | `Tool` / `ToolVersionId` | `tool.invoke` | No dispatch; step records a `tool_denied` observation; the model sees an observation, not an error page |
| CP-12 | Transmit data to an external destination | ReAct stages 5 and 10, and inside the Models gateway before outbound transfer | `ModelProfile` or `Tool` / target id | `data.external.transmit` | Outbound call never starts; the step fails closed |
| CP-13 | Approve or reject a human approval request | `DecideApprovalHandler` | `Execution` / `ExecutionId`, with the approval id in `ResourceVersion` context | `orchestration.approval.decide` | Approval remains `Pending`; no resolution decision recorded |
| CP-14 | Read a protected trace payload | `GetTracePayloadHandler` | `Execution` / `ExecutionId` | `orchestration.trace.read` **after** `orchestration.execution.read` at CP-05 | Payload absent; metadata-only trace still returned |

**CP-14 ordering rule (fixed by this package).** `orchestration.execution.read` and `orchestration.trace.read` are separate permissions. A payload read performs CP-05 first and CP-14 second; a principal that passes CP-05 but not CP-14 receives the execution metadata and an empty payload section. Two decisions, two `DecisionId` values, no reuse.

**CP-09 also carries `model.use.external`.** When the resolved model profile version routes to a non-local endpoint, both decisions are required and both are evaluated; a single `Allow` for `orchestration.model.invoke` does not authorize a remote route.

**CP-10 is owned by Retrieval, not by Orchestration.** The engine passes the effective principal and the `KnowledgeSnapshotId`; Retrieval builds one request per candidate. The engine never builds a retrieval request itself and never sees a removed candidate. See [knowledge integration](knowledge-integration.md).

**Delegation.** A delegation is authorized with `agent.delegate` on the **target** agent version, evaluated for the same effective user; the delegate resource is an `AgentVersion`. Delegation additionally passes through the local attenuation pre-gate described in section 12.

### 6.3 Conversations checkpoints

| CP | Operation | PEP (handler) | `ResourceType` / `ResourceId` | Permission (Proposed) | Fail-closed behaviour |
|---|---|---|---|---|---|
| CP-16 | Create a session | `CreateSessionHandler` | `Agent` / `AgentId` (the session is authorized against the agent it pins) | `conversation.create` | No session row |
| CP-16 | Read a session or its metadata | `GetSessionHandler`, `ListSessionsHandler` | `Conversation` / `SessionId` | `conversation.read` | Non-enumerating `404` |
| CP-16 | Read message history, and append history on send | `ListMessagesHandler`, `SendMessageHandler` | `Conversation` / `SessionId` | `conversation.history.read` | Metadata-only response (cell omitted), or the message is not persisted and the turn never begins |

**`SendMessage` performs two decisions, in order.** CP-16 on the session (may this user write into this history) and CP-04 on the pinned agent version (may this user execute it). The execution authorization is Orchestration's; Conversations performs CP-16 and delegates CP-04 by calling `IExecutionLifecycle.StartAsync`, which authorizes before it inserts a row. A caller who may read a session but may not execute its agent receives `403` and no message is persisted.

### 6.4 Module-internal checkpoints referenced from this package

| CP | Owner | Where | Note |
|---|---|---|---|
| CP-10 | Retrieval | Candidate filter inside `IAuthorizedContextRetriever` | One decision per candidate, or a batched decision per candidate set when Governance exposes batching; the outcome per candidate must be individually attributable |
| CP-11 | Tools | Invoker guard verifying `AuthorizationDecisionId` | Tools never evaluates policy; it verifies that the referenced decision exists, is `Allow`, is bound to the execution and has not been invalidated (section 9) |
| CP-12 | Models | Egress guard before outbound transfer | The gateway enforces data classification and destination policy; a failure means the transfer does not happen |

## 7. On-behalf-of evaluation and the effective user

### 7.1 The rule

Every authorization evaluated **during** an execution is evaluated on behalf of the **effective human principal**, never on behalf of the agent and never on behalf of the worker ([ADR-018](../../../architecture/adr/ADR-018-execution-identity-and-on-behalf-of-authorization.md)). The execution identity is captured once, at `Queued -> Initializing`, and persisted on the execution row:

| Field | Becomes | Request field |
|---|---|---|
| `EffectiveUserId` | The subject | `AuthorizationRequest.UserId` |
| `EffectiveMembershipId` | The subject's membership in this organization | `AuthorizationRequest.MembershipId` |
| `OrganizationId` | The organization boundary | `AuthorizationRequest.OrganizationId` and `ResourceReference.OrganizationId` |
| `AgentId`, `AgentVersionId` | **Resource scope only** | `ResourceReference("AgentVersion", AgentVersionId, OrganizationId, "v" + VersionNumber)` |
| `ExecutionId` | **Resource scope only** | `ResourceReference` id for `Execution`-typed checks; `CorrelationId` carries the execution correlation |
| `InitiatorKind` | Distinguishes attended from scheduled | `AuthorizationEnvironment.ExecutionMode` (`Interactive` / `Background`) |

```csharp
// Illustrative: the shape every execution-time PEP builds. No new request type is introduced.
var request = new AuthorizationRequest(
    UserId:         identity.EffectiveUserId,
    OrganizationId: identity.OrganizationId,
    MembershipId:   identity.EffectiveMembershipId,
    PermissionCode: "tool.invoke",
    Resource:       new ResourceReference("Tool", toolVersionId.ToString(), identity.OrganizationId,
                                            "v" + toolVersionVersionNumber),
    Environment:    new AuthorizationEnvironment(
                        Purpose:       "tool.invoke",
                        ExecutionMode: identity.InitiatorKind == InitiatorKind.ScheduledAutomation
                                          ? "Background" : "Interactive",
                        RequestedAt:   clock.UtcNow,
                        CorrelationId: execution.CorrelationId));
```

### 7.2 What is never a subject

| Candidate subject | Rejected because |
|---|---|
| The agent or agent version | It is a resource; if it held permissions, publishing an agent would be privilege escalation ([ADR-007](../../../architecture/adr/0007-governance-enforcement.md), [security-architecture](../../../security/security-architecture.md) section 3) |
| The agent's creator | Execution must not inherit creator permissions; creator rights are not operator rights ([governance authorization](../../../security/governance-authorization.md) section 3) |
| The worker service identity | It is an infrastructure identity used only for lease claiming and outbox dispatch ([ADR-018](../../../architecture/adr/ADR-018-execution-identity-and-on-behalf-of-authorization.md)) |
| The tool's outbound credential principal | Used only for network and credential selection by Tools; it never substitutes for the user check |
| A scheduled automation with no responsible user | Rejected at creation with `responsible_user_required`; a background execution always carries an initiating user |

**How the prohibition is enforced, not merely documented:** the request builder is a single Application-layer component that takes an `ExecutionIdentity` value object and has no overload accepting a raw user id; the worker's own identity never reaches it because lease claiming and outbox dispatch never construct an `AuthorizationRequest`. A contract test asserts that no `AuthorizationRequest` is constructed anywhere outside that builder for execution-time operations.

### 7.3 Consequences accepted

- A deactivated user stops every execution they started at the next checkpoint. The execution moves to `Failed` with `reason_code = permission_required`, not to a generic crash.
- A long-running background job loses access when its initiator leaves the organization. This is the intended least-privilege outcome and is surfaced to operators as a typed failure.
- There is no way to express "this agent may do X regardless of who triggered it" in V1. Such a requirement must be expressed as policy over the effective user, not as a separate principal.

## 8. Revocation epoch

### 8.1 What it is

The **revocation epoch** is a monotonically increasing, organization-scoped counter that Governance advances whenever an authorization-relevant fact changes: a role assignment granted or revoked, a role's permissions changed, a policy version published or a binding activated/deactivated, a resource grant created or revoked, a classification change, a user deactivation or a membership revocation.

| Property | Value |
|---|---|
| Scope | One epoch per organization (`organization_id`), plus one platform epoch for platform-scoped checks |
| Type | Monotonic 64-bit counter; the value at the moment of a decision is what Governance returns and what the caller compares |
| Owner | **Governance**. The counter is Governance state, not a module-local cache token |
| Effect | **Detector only.** An advance never grants anything and never changes an outcome by itself |
| Status | **Proposed** |

Rationale: Governance explicitly requires that revocation take effect for subsequent checks and that any cache have a bounded stale window ([policy model](../../governance/policy-model.md) section 8, [domain model](../../governance/domain-model.md) section 7). The epoch is the cheapest correct detector of that requirement that does not require persisting or caching policy state.

### 8.2 How it is observed

```
1. At execution start Orchestration records the current epoch in ExecutionIdentity.AuthorizationEpoch.
2. Governance advances the epoch on any of the change classes listed above, in the same transaction
   as the change, and publishes the corresponding integration event through its outbox.
3. A running execution observes the advance at a stage boundary. Two observation paths exist and both
   are non-authoritative for the outcome:
     a. the integration event (Async) marks the in-process org epoch as stale, and
     b. every Governance response carries the epoch it evaluated under (Sync), so the next checkpoint
        sees the advance without waiting for the event.
4. On mismatch the execution fails closed with reason_code = authorization_epoch_changed BEFORE the
   next protected operation, even when that operation's own evaluation would have returned Allow.
```

**Why a detector and not a decision.** An execution whose initiator still holds every permission can legitimately continue; the epoch alone does not prove a loss of rights. The rule above is therefore deliberately conservative and is the one fixed by [execution identity](../security/execution-identity.md) section 4.4: an epoch change observed during an execution stops it, and the initiator may start a new execution. The alternative — silently continuing under a possibly-changed policy set — was rejected because a long execution would then be governed by a policy the operator believes is no longer in force.

**Open question attached to this decision.** Whether a same-epoch *narrowing* event should terminate an execution or merely force immediate re-evaluation with a fresh `PolicySetVersion`. The current proposal terminates; the alternative costs fewer operator complaints but makes "when did this stop being allowed" harder to state.

### 8.3 What the epoch is not

| Not | Why |
|---|---|
| A decision cache key | The key of a decision, per Governance, is subject, organization, action, resource, version and policy set; the epoch may participate but never replaces evaluation |
| A substitute for the mandatory gates | Membership and user status are still re-read from their owning modules and validated by Governance on every call |
| Persisted as a permission snapshot | The execution stores the epoch it *started* with as part of the identity; it never stores a decision set |

## 9. Decision references: `DecisionId` without recreation

### 9.1 The reference, and only the reference

Modules persist exactly one Governance artifact: an `AuthorizationReference` carrying `DecisionId`, `Outcome`, `ReasonCode`, `PolicySetVersion` and `EvaluatedAt`. It is written on the step row and in the trace before the protected operation proceeds ([Orchestration domain model](../orchestration/domain-model.md) section 5.7).

| Rule | Statement |
|---|---|
| R-1 | A reference is **evidence**, not authority. Nothing may dereference a stored `DecisionId` to obtain permission for a new operation. |
| R-2 | A reference is **operation-scoped**: valid only for the checkpoint that requested it, the resource version it named and the `PolicySetVersion` it recorded. |
| R-3 | A reference is **not transferable** to another execution, step, approval or organization. |
| R-4 | A `Deny` or `Indeterminate` reference is recorded too, because the evidence that a side effect did *not* occur is as important as the evidence that it did. |
| R-5 | A missing reference at a checkpoint is equivalent to a `Deny`. |

### 9.2 The narrow reuse exception after a crash

A crash between "decision committed" and "side effect dispatched" leaves an authorized-but-unexecuted step. Re-evaluation is the default; a stored `Allow` may be reused **only** when all four conditions hold:

1. The step was **never dispatched** — no adapter call was ever initiated for this step attempt.
2. The decision is **younger than 60 seconds** (`DecisionMaxAge`).
3. The **operation fingerprint is unchanged** — `InvocationKey` for tools, or the equivalent canonical digest for model and retrieval operations.
4. **No revocation epoch change** has been observed for the organization since `EvaluatedAt`.

Otherwise the checkpoint re-evaluates. A retry of an already dispatched invocation always re-evaluates ([tool invocation](../orchestration/tool-invocation.md) section 7.4).

### 9.3 Verification across a boundary: `IAuthorizationDecisionVerifier`

When one module passes a `DecisionId` to another (Orchestration to Tools in `ToolInvocationRequest.AuthorizationDecisionId`), the receiving module must not treat the id as a capability. The proposed contract is a **verification** query, not an evaluation:

```csharp
namespace Hoshiv.Governance.Contracts;

public sealed record DecisionVerification(
    bool Verified,               // decision exists, is Allow, matches the execution and permission requested
    string ReasonCode,           // decision_not_found | decision_not_allow | decision_execution_mismatch
                                 // | decision_expired | decision_revoked | decision_organization_mismatch
    DateTimeOffset? EvaluatedAt,
    string? PolicySetVersion);

public interface IAuthorizationDecisionVerifier
{
    Task<DecisionVerification> VerifyAsync(
        Guid decisionId,
        Guid executionId,
        string expectedPermissionCode,
        CancellationToken cancellationToken);
}
```

| Property | Statement |
|---|---|
| What it does | Reads the Governance decision log and confirms that the decision exists, is `Allow`, was evaluated for this execution and organization, for the permission the receiver is about to act under, and has not been invalidated by a later revocation |
| What it never does | It never creates, mutates or re-derives a decision; it never returns a new `DecisionId`; it cannot turn a `Deny` into an `Allow` |
| Failure behaviour | Unavailable or timeout means **not verified**; the receiver refuses (`fail closed`) |
| Status | **Proposed**; open question whether verification belongs in Governance or is served by an audit projection over the decision log |

This closes the classic "the PEP passed a boolean" bypass without introducing a second authorization mechanism: the receiver's question is answered by the same component that owns the decision, about a decision it already made.

## 10. Fail-closed behaviour

### 10.1 Timeouts and outcomes

| Condition | Module behaviour | Published representation |
|---|---|---|
| PDP responds `Allow` | Proceed; persist the reference before the side effect | Operation continues |
| PDP responds `Deny` | Do not proceed in any form, including a partial or degraded form | `403` at an API boundary, or step failure with `reason_code` naming the denial |
| PDP responds `Indeterminate` | Treated exactly as `Deny` ([ADR-010](../../../architecture/adr/ADR-010-deny-overrides.md)); the indeterminate cause is recorded in `reason_code` | Same as `Deny` with the indeterminate cause attached |
| PDP times out | Timeout budget: **2 s** for interactive and configuration-time checks; **2 s** for execution checkpoints; a single bounded retry is permitted only for a transport failure that provably never reached the PDP | `governance_unavailable` |
| PDP unreachable | No degraded mode, no offline allow cache, no circuit-breaker bypass | Execution `Suspended` when the cause is transient; `Failed` with `governance_unavailable` when the retry budget is exhausted |
| Malformed or unparsable response | Treated as unavailable | `governance_unavailable` |
| Missing membership, inactive user, inactive organization | Governance's mandatory gates return `Deny`; the module adds no interpretation | `permission_required` or the gate's reason code |

### 10.2 What fail-closed means at each boundary

| Boundary | Fail-closed effect |
|---|---|
| Agent create or edit | Nothing is written; the transaction is never opened |
| Publish or retire | The immutable version is unchanged; the draft survives; no event is emitted |
| Execution start | No execution row; `403` |
| Model invocation | No inference request is created; no token is spent |
| Retrieval | The candidate is dropped; the model never receives it |
| Tool invocation | The adapter is never called; no network connection is opened |
| Approval decision | The approval remains `Pending` and expires normally; no side effect is authorized |
| Trace payload read | Payload is omitted; metadata may still be returned when CP-05 alone passes |
| SSE stream | The connection is refused before the first frame |

**No degraded-allow path exists anywhere.** There is no configuration flag, no environment switch, no "maintenance mode" and no feature toggle that lets a PEP allow on error. A configuration flag that could do so fails an architecture test.

## 11. Failure codes (Proposed)

| Reason code | Produced when |
|---|---|
| `authorization_denied` | Governance returned `Deny` or `Indeterminate` |
| `permission_required` | A mandatory gate failed: missing permission or inactive membership |
| `governance_unavailable` | Timeout, transport failure, malformed response, or retry budget exhausted |
| `authorization_epoch_changed` | A revocation epoch advance was observed during execution |
| `delegation_denied` | `agent.delegate` was denied for the target agent version |
| `approval_not_authorized` | CP-13 denied for the approver |
| `decision_not_verified` | `IAuthorizationDecisionVerifier` did not confirm the referenced decision |

These are stable identifiers; a client branches on them only for presentation. They are registered in the Agents failure-code seed ([agents schema](../persistence/agents-schema.md)) and in the Orchestration reason-code catalogue ([Orchestration API](../api/orchestration-api.md) section 3).

## 12. Capability versus permission at the checkpoint

At checkpoints CP-09, CP-10, CP-11 and CP-12 a second, local gate runs **after** Governance returns `Allow`: the pinned agent version must declare the matching capability. The two gates answer different questions and both are required.

| Gate | Question | Owner | Can it allow? | Can it deny? |
|---|---|---|---|---|
| Capability coverage | Is this agent version configured to attempt X? | Agents (declared in the immutable version, evaluated by Orchestration's frozen allowlist) | **Never** | Yes, by narrowing |
| Governance decision | May this human, in this organization, right now, do X to this resource? | Governance PDP | Yes | Yes |

The capability gate is applied **before** the Governance call where it is cheaper (an undeclared capability means the operation is not attempted at all), and the Governance call is never skipped because a capability is declared. A version declaring `cap:tool.invoke` still requires the effective user to hold `tool.invoke`. A user holding `tool.invoke` gains nothing if the version does not declare `cap:tool.invoke` ([capabilities](../agents/capabilities-and-permissions.md) section 1).

## 13. What Governance needs from these modules

| Need | Provided by | Contract |
|---|---|---|
| User status gate | Identity | `IUserStatusQuery` (**Fixed** surface, per [Governance contracts](../../governance/contracts.md) section 6) |
| Membership and organization status gate | Organizations | `IMembershipAccessQuery` (**Fixed** surface) |
| Resource type and resource identity for `ResourceReference` | Agents, Orchestration, Conversations, Knowledge, Tools, Models | The resource types listed in section 5; identifiers are opaque strings to Governance |
| Classification and destination facts for egress policy | Knowledge, Tools, Models | Resource metadata contracts consumed by Governance at CP-12 |
| Audited decision evidence | Governance itself | `governance.authorization_decisions` ([Governance persistence schema](../../governance/persistence-schema.md) section 6) |

Governance does **not** consume `IAgentVersionResolver`, `IToolCatalog` or any other Agents/Orchestration interface. Resource modules depend on Governance contracts; Governance depends only on Identity, Organizations and resource metadata contracts ([Governance contracts](../../governance/contracts.md) section 6).

## 14. Testing

| # | Test | Type | Expected |
|---|---|---|---|
| T-G-01 | Cross-organization access on every checkpoint | Integration | `Deny`; response shape identical to an unknown identifier |
| T-G-02 | Policy change while an execution runs | Integration | Epoch advance observed; execution `Failed` with `authorization_epoch_changed` |
| T-G-03 | Role assignment revoked mid-execution | Integration | Next checkpoint denies; `reason_code = permission_required` |
| T-G-04 | PDP stopped between two checkpoints | Fault injection | First checkpoint fails closed; no side effect; `governance_unavailable` |
| T-G-05 | PDP latency above the 2 s budget | Fault injection | Timeout honoured; fail closed; no partial write |
| T-G-06 | Forged `AuthorizationDecisionId` passed to a tool | Integration | Verification refuses with `decision_not_found` or `decision_execution_mismatch` |
| T-G-07 | Same decision id presented twice for two different operations | Integration | Second use refused by `decision_execution_mismatch` |
| T-G-08 | Crash after decision commit but before tool dispatch | Crash injection | Reuse only within 60 s and unchanged fingerprint; otherwise re-evaluation |
| T-G-09 | Capability declared but permission missing | Integration | `Deny` |
| T-G-10 | Permission held but capability undeclared | Integration | Operation never attempted; no Governance call for that operation |
| T-G-11 | Clone authorized for create but not for source read | Integration | No row; non-enumerating `404` |
| T-G-12 | Trace payload read with CP-05 only | Integration | Metadata returned, payload empty |
| T-G-13 | Worker identity submitted as `UserId` | Unit | Request builder rejects it before Governance is called |
| T-G-14 | Application scan for a second authorization implementation | Architecture | No `IPermissionService`, no role table, no ACL evaluator outside Governance |
| T-G-15 | SSE reconnect after permission revocation | Integration | `403` at reconnect; no frames |
| T-G-16 | `Indeterminate` from a policy evaluator | Integration | Treated as `Deny`; cause recorded |

## 15. Proposed decisions and open questions

| # | Proposed decision | Rationale | Open question |
|---|---|---|---|
| G-P1 | The revocation epoch is org-scoped, monotonic, Governance-owned and a **detector only** | Detects revocation cheaply without caching decisions, which Governance forbids for sensitive operations | Whether an advance should terminate a running execution or force immediate re-evaluation with a fresh policy set (section 8.2) |
| G-P2 | Execution checkpoints use a 2 s PDP timeout with one bounded retry for provably-undelivered transport failures only | Long enough for a local PDP with database gates, short enough not to hold a worker step | Whether background (scheduled) executions may use a longer budget |
| G-P3 | `IAuthorizationDecisionVerifier` is added to Governance contracts for decision-reference verification | Closes the boolean-PEP bypass without a second authorization mechanism | Governance-implemented versus audit-projection-implemented |
| G-P4 | `agent.share` is a distinct permission from `agent.update`, both checked at CP-03 | Granting access is a grant operation, not an edit | Whether share creation should also require CP-01 in the target scope when the agent is platform-owned |
| G-P5 | `orchestration.execution.read` and `orchestration.trace.read` are separate permissions, with execution read always performed first | Metadata visibility and payload visibility are different disclosure risks | none |
| G-P6 | A clone performs CP-01 and CP-02 and records both `DecisionId` values | A clone reads one resource and creates another; one checkpoint cannot cover both | none |
| G-P7 | Capability coverage runs as a local pre-gate and never replaces a Governance call | Capabilities are not permissions; a declared capability without a decision would be a bypass | Whether capability coverage should be recorded as part of the decision evidence |

## 16. Related documents

- [Authorization checkpoints CP-01 to CP-16](../security/authorization-checkpoints.md), [execution identity and on-behalf-of authorization](../security/execution-identity.md)
- [Governance contracts](../../governance/contracts.md), [Governance domain model](../../governance/domain-model.md), [Governance policy model](../../governance/policy-model.md), [Governance persistence schema](../../governance/persistence-schema.md)
- [governance authorization and enforcement](../../../security/governance-authorization.md), [security architecture](../../../security/security-architecture.md), [threat model](../../../security/threat-model.md)
- [module contracts](module-contracts.md), [conversations integration](conversations-integration.md), [tools integration](tools-integration.md), [knowledge integration](knowledge-integration.md), [models integration](models-integration.md)
- [ADR-007](../../../architecture/adr/0007-governance-enforcement.md), [ADR-008](../../../architecture/adr/ADR-008-governance-boundary.md), [ADR-009](../../../architecture/adr/ADR-009-rbac-abac-acl.md), [ADR-010](../../../architecture/adr/ADR-010-deny-overrides.md), [ADR-014](../../../architecture/adr/ADR-014-permission-catalog.md), [ADR-018](../../../architecture/adr/ADR-018-execution-identity-and-on-behalf-of-authorization.md)
