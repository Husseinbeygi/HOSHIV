# ADR-023: Human Approval for High-Impact Operations

- Status: Proposed
- Related: [ADR-019](ADR-019-react-engine.md), [human-approval](../../modules/agents-orchestration/orchestration/human-approval.md), [orchestration-api](../../modules/agents-orchestration/api/orchestration-api.md)

## Context

Some operations are authorized and still too consequential to run unattended: external data transmission, sensitive export, destructive writes and high-impact tool execution. The security architecture lists `require approval` as a policy obligation, so approval is the natural enforcement of a Governance-mandated obligation rather than a separate security system.

The critical invariant is that the model cannot approve its own operation, and that an approval granted for one context cannot be replayed for another.

## Decision

1. **Approval is a Governance obligation.** Governance returns an obligation `RequireApproval` with a scope descriptor; Orchestration creates an `ApprovalRequest` when an obligation is present. Orchestration does not decide what needs approval.
2. **ApprovalRequest is its own aggregate** with states `Pending`, `Approved`, `Rejected`, `Expired`, `Revoked`, `Superseded`.
3. **Approver must be an authenticated human** holding an explicit permission (`orchestration.approval.decide`, proposed) whose authorization is evaluated by Governance against the execution's resource scope. Self-approval is prohibited: the approver must not equal the initiating user unless policy explicitly permits it; policy is the switch, code only supplies the fact.
4. **Approval binds to a fingerprint.** The request records `ApprovalFingerprint = SHA-256(tool id, tool version, canonical arguments, destination, classification, agent version)`. Execution resumes only if the recomputed fingerprint matches; otherwise the request is `Superseded`.
5. **Expiration** defaults to 24 h; an expired request terminates the step with `approval_expired`. **Revocation** is allowed until execution begins.
6. **Resumption is idempotent.** On approval, Orchestration re-authorizes the operation (permissions may have changed during the wait), revalidates the fingerprint, then executes exactly once under the step's unique key.
7. **Audit.** Request, decision, approver identity, timestamp, redacted preview hash and decision id are recorded.

## Alternatives

1. **Approval inside the tool adapter.** Rejected: scatters policy and makes the audit incomplete.
2. **Model-requested confirmation.** Rejected: the model is not a principal and cannot approve.
3. **Time-boxed blanket approval per session.** Rejected: replay of an old approval for a new operation is exactly the risk being mitigated.

## Consequences

Positive:
- High-impact operations have a human decision point with a durable audit trail.
- No second authorization system is introduced.

Negative:
- Interactive latency; the workflow requires a configured approver.

## Security implications
- Approval never substitutes for authorization; both must pass.
- Approval cannot be granted by the initiating agent or by the worker identity.
- An approval is bound to a fingerprint to prevent argument substitution after approval.

## Operational implications
- Approval backlog is an operational metric; expired requests must be visible.
- Split Host requires approval resolution to wake a worker (polling or notification).
