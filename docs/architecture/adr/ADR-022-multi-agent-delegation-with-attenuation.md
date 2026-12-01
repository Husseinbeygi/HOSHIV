# ADR-022: Multi-Agent Delegation with Privilege Attenuation

- Status: Proposed
- Related: [ADR-018](ADR-018-execution-identity-and-on-behalf-of-authorization.md), [ADR-019](ADR-019-react-engine.md), [multi-agent-coordination](../../modules/agents-orchestration/orchestration/multi-agent-coordination.md)

## Context

Multi-agent coordination delivers value only if a delegated agent cannot become a privilege-escalation path. The naive design — a general "delegate to any agent" tool — lets a model choose the target and thereby select the permissions of another agent, which is capability laundering.

The platform's authorization model is permit-based on the effective human principal; the agent's declared capabilities are not permissions. Delegation must not change that.

## Decision

1. **Pre-approved targets only.** An Agent Version declares `DelegationTargets` explicitly in its immutable content. Delegation to an agent not on that list is rejected at validation before any authorization call.
2. **Authorization at delegation time** for `agent.delegate` on the target agent version, evaluated for the same effective user as the parent. A permitted target is re-checked per delegation, not once per execution.
3. **Attenuation.** The child execution's effective permission set is the **intersection** of (a) the parent execution's currently effective set and (b) the delegated capability allowlist. The implementation does this by evaluating child operations with the parent's effective user plus a `DelegationScope` attribute containing the allowlist; a child operation not covered by the allowlist is denied before Governance is called. Delegation can only narrow.
4. **Depth and cycle control.** `MaxDelegationDepth` defaults to 3 with a hard ceiling of 5. Cycle detection uses the execution path stack of `(AgentId, AgentVersionId)`; a repeat is rejected.
5. **Shared budget.** The parent owns a shared budget pool; each child receives a strict sub-budget smaller than the parent's remaining balance. A child overrun terminates the child and returns a typed failure.
6. **Failure and cancellation propagation.** A child failure becomes a typed failure result for the parent's corresponding step; parent cancellation cancels all descendants through a cancellation epoch.
7. **No general workflow engine.** Sequential and parallel delegation between declared agents is supported; arbitrary DAG authoring, conditionals and human-task graphs are out of scope for V1.

## Alternatives

1. **Any agent may delegate to any agent, authorized per call.** Rejected: the model would choose the privilege set; declared targets make the attack surface static and reviewable at publish time.
2. **Delegation inherits the child agent's own permissions.** Rejected: that is escalation by definition and contradicts [ADR-018](ADR-018-execution-identity-and-on-behalf-of-authorization.md).
3. **Full workflow engine (DAG, retries, human tasks, versioning).** Rejected as over-engineering for V1; revisit only on a validated requirement.

## Consequences

Positive:
- Static, reviewable delegation graph.
- Budget and depth are bounded; runaway fan-out is impossible.

Negative:
- Adding a delegation target requires a new agent version.
- Parallel fan-out adds state and tracing complexity.

## Security implications
- Privilege escalation through delegation is structurally prevented by attenuation and declared targets.
- Cross-organization delegation is impossible because the target must be resolvable within the same organization or be platform-owned and publicly visible.

## Operational implications
- Sub-executions are first-class rows with their own leases, allowing recovery per branch.
- Aggregated tracing must present the parent and children as one trace tree.
