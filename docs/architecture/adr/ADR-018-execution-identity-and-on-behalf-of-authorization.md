# ADR-018: Execution Identity and On-Behalf-Of Authorization

- Status: Proposed
- Related: [ADR-022](ADR-022-multi-agent-delegation-with-attenuation.md), [execution-identity](../../modules/agents-orchestration/security/execution-identity.md), [authorization-checkpoints](../../modules/agents-orchestration/security/authorization-checkpoints.md), [Governance contracts](../../modules/governance/contracts.md)

## Context

Governance defines a single canonical authorization request:

```csharp
public sealed record AuthorizationRequest(
    Guid UserId,
    Guid OrganizationId,
    Guid? MembershipId,
    string PermissionCode,
    ResourceReference Resource,
    AuthorizationEnvironment Environment);
```

Governance also records that **service identities and agent execution identities are future subject types** and that `RoleAssignment.SubjectType` is initially `User` and `Membership`. An agent executing a tool is not a user and must not be authorized as one. A background execution has no live human present. The platform must still authorize every side effect.

There are three candidate models:

1. Treat the agent as a subject with its own permissions.
2. Treat the worker service account as the subject.
3. Evaluate every operation on behalf of the initiating human, with the agent and execution as resource scope.

## Decision

**Adopt model 3 for V1.** Every authorization during execution is evaluated on behalf of the **effective human principal**, never on behalf of the agent and never on behalf of the worker.

`ExecutionIdentity` is an immutable value object recorded on the execution:

| Field | Source | Purpose |
|---|---|---|
| `EffectiveUserId` | Initiating principal at execution start; revalidated each checkpoint | Subject |
| `EffectiveMembershipId` | Validated membership at execution start; revalidated each checkpoint | Subject scope |
| `OrganizationId` | Server-resolved organization | Boundary |
| `AgentId`, `AgentVersionId` | Execution pin | Resource scope attribute |
| `ExecutionId`, `SessionId` | Orchestration / Conversations | Correlation attribute |
| `InitiatorKind` | `InteractiveUser` or `ScheduledAutomation` with a recorded responsible user | Audit and policy condition |

The agent's identity is supplied to Governance as `ResourceReference.ResourceType = "AgentVersion"` with the version id, plus `AuthorizationEnvironment.Purpose` values such as `agent.execute`, `tool.invoke`, `knowledge.retrieve`, `model.use.external`, `data.external.transmit`. The agent is an object of the request, never the subject of the request.

For `ScheduledAutomation` executions the platform still records a responsible user (the user who created the schedule) and evaluates on that user's behalf; the run fails closed if that user is inactive or has lost the membership.

The alternative "platform-designated automation principal" with its own role assignments is deferred and requires a Governance subject-type extension. Until that extension exists the platform must not simulate it by reusing the worker identity.

## Alternatives

1. **Agent as a subject with its own grants.** Rejected: contradicts Governance's deferred-subject statement and creates a permission set that no human is accountable for; it also makes revocation of a user meaningless.
2. **Worker service identity as the subject.** Rejected: it is an infrastructure principal with broad technical reach; using it for business operations would create a universal bypass of the initiating user's permissions.
3. **A new `ExecutionAuthorizationService` facade that internally calls Governance.** Rejected as a separate decision-maker; instead this ADR introduces only an Orchestration-side helper that *constructs* the Governance request correctly. It cannot produce an `AuthorizationDecision`; only Governance can.

## Consequences

Positive:
- Revocation of a user, membership or role takes effect on the next checkpoint without any special mechanism.
- Accountability is preserved: every authorized side effect has a human principal.
- No Governance change is required to ship V1.

Negative:
- The platform cannot express "this agent may do X regardless of who triggers it"; such a requirement must be expressed through policy, not identity.
- A deactivated user blocks all executions they started.

## Security implications

- The worker service identity must be rejected by the Orchestration-side request builder: it can never populate `UserId`.
- Each checkpoint revalidates membership and user status through Governance's mandatory gates.
- The effective identity is recorded on the execution and copied into decision references so a trace shows exactly which principal was authorized.

## Operational implications
- Long-running executions can be interrupted by a user deactivation; this is expected and must surface as a typed failure with a clear reason code, not as a generic crash.
- Support procedures need a read-only view of the effective identity per execution.

## Open questions
- Whether a second, explicitly consented "delegated execution principal" should be introduced after Governance adds subject types. Recorded as deferred.
