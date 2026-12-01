# ADR-017: Session Snapshot Semantics — Configuration Is Frozen, Authorization Is Not

- Status: Proposed
- Related: [ADR-016](ADR-016-immutable-agent-versioning.md), [ADR-018](ADR-018-execution-identity-and-on-behalf-of-authorization.md), [conversations-integration](../../modules/agents-orchestration/integration/conversations-integration.md), [conversations-api](../../modules/agents-orchestration/api/conversations-api.md)

## Context

A Conversation Session spans many turns and many executions. It must produce reproducible behavior for a given agent version, yet the platform's security position requires that revoked permissions take effect immediately. These two requirements are in direct tension and are frequently conflated in agent platforms by "freezing permissions at session start".

The MVP scope already fixes the resolution direction: "Re-evaluate current authorization on every request; session snapshots do not freeze permissions."

## Decision

A Session stores a **configuration pin** and never a **permission snapshot**.

Pinned at session creation and recorded on every execution:

| Pinned item | Owner | Semantics |
|---|---|---|
| `AgentId`, `AgentVersionId` | Conversations (value), Agents (definition) | Immutable for the session until an explicit migration |
| `ModelProfileVersionId` | Conversations (value), Models (definition) | Derived from the Agent Version at session creation |
| `PolicySetVersion` reference | Governance | Recorded for audit and reproducibility of the *decision basis*, not reused as a decision |
| `KnowledgeSnapshotId` | Conversations (reference), Knowledge | The source-version set visible at session creation; a narrowing filter, never a widening grant |
| `ExecutionMode` | Conversations | `Interactive` or `Background`; affects defaults, not permissions |

Not pinned: the user's role assignments, membership state, resource grants, classification changes and policy binding changes. These are resolved live by Governance at every checkpoint.

The `KnowledgeSnapshotId` deserves an explicit warning: it is a **scope** (which source versions the session may retrieve from), not a **grant**. Retrieval authorization is still evaluated by Governance for the effective user on every retrieval. Removing a source from the snapshot narrows the search space; it never authorizes access.

Version changes are applied only by the Conversations `SessionMigration` command, which records from-version, to-version, requested-by and approved-by, and requires authorization for both the session and the target agent version.

## Alternatives

1. **Freeze the effective permission set at session start.** Rejected: violates the security invariant that revocation must take effect for subsequent checks, and directly contradicts the MVP scope.
2. **Freeze nothing and re-resolve the agent version each turn.** Rejected: an agent could change behavior mid-conversation without an auditable decision.
3. **Store a full copy of the agent configuration in the session.** Rejected: duplicates immutable data, creates drift, and bloats storage.

## Consequences

Positive:
- Reproducible configuration with live authorization.
- The audit trail can answer both "what was configured" and "who could do it at the time".

Negative:
- A turn may fail midway when the user loses a permission; the UX must explain partial execution.
- Migrating a session is an explicit operator or owner action.

## Security implications

- A stale snapshot must never preserve a revoked permission; the absence of permission pins is the control.
- The KnowledgeSnapshotId cannot be used to bypass retrieval authorization.
- Trace records must include the live decision ids so a post-hoc review can distinguish "allowed then" from "allowed now".

## Operational implications

- Session row includes the pin columns; model profile changes in Models do not propagate to existing sessions automatically.
- Background (non-interactive) executions inherit the same semantics, with no approver available unless an approval route is configured.

## Open questions

- Whether a session may pin a `Deprecated` version indefinitely. Proposal: yes, with a warning, until the version is `Retired`.
