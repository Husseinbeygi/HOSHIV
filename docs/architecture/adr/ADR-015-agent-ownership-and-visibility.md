# ADR-015: Agent Ownership and Visibility Model

- Status: Proposed
- Date: 2026-12-01
- Supersedes: none
- Related: [ADR-016](ADR-016-immutable-agent-versioning.md), [ADR-018](ADR-018-execution-identity-and-on-behalf-of-authorization.md), [ADR-027](ADR-027-agent-capability-model.md), [Governance domain model](../../modules/governance/domain-model.md), [ownership and visibility](../../modules/agents-orchestration/agents/ownership-and-visibility.md), [authorization checkpoints](../../modules/agents-orchestration/security/authorization-checkpoints.md)

## Context

Agents are governed business resources. The platform must serve two audiences with one model:

- Internal enterprise deployments where agents are operational assets of a department or the whole organization.
- Public or general-purpose deployments where the platform operator publishes agents to many organizations.

Existing decisions constrain the design:

- [ADR-014](../adr/ADR-014-permission-catalog.md) establishes that permissions are platform-owned; resource visibility cannot be implemented by inventing permission codes per organization.
- The Governance domain model records **cross-organization sharing as explicitly deferred**, and states that Platform Administrator administrative power does not imply business-data access.
- The Governance authorization algorithm is default-deny with mandatory gates; visibility must therefore never be a shortcut that bypasses the PDP.

A design is needed for: who owns an agent, who can see it, how it is shared, how ownership moves, and how deletion behaves when immutable versions are referenced by historical executions.

## Decision

### Ownership is a closed set of two types in V1

`OwnershipType` is `Platform` (OrganizationId = null) or `Organization` (OrganizationId is not null). Both the column and the check constraint enforce the pairing. Ownership type and organization are immutable after creation.

**User-owned agents are deferred.** A user-owned agent would require a third ownership scope in the permission catalog, a fourth subject/scope combination in Governance role assignments, and an ownership-transfer conflict model. The V1 workflow "a developer prototypes an agent" is served by an organization-owned agent with `Private` visibility owned by one membership; promotion to `Organization` visibility is a visibility change, not an ownership change. Re-evaluation trigger: a validated requirement for personal agents outside any organization.

### Visibility is a property of the Agent, not of the Agent Version

`Visibility` is one of `Private`, `Organization`, `Public`.

| Ownership | Private | Organization | Public |
|---|---|---|---|
| Platform | Platform-maintenance only | Not used in V1 | Installation-wide, all organizations |
| Organization | Owner membership + explicitly shared members | All active members of that organization | **Not permitted in V1** (cross-organization sharing deferred) |

Visibility is evaluated by Governance as an authorization input, not by application branching on a comparison operator. The Agents module resolves visibility and passes it to the PDP as resource attributes; the decision remains Governance's.

### Sharing uses Governance resource grants

`agent_shares` records the collaboration intent (grantee, granted scope, granted by, expiry, grant reference). The authoritative authorization record is the Governance `ResourceGrant`. Agents creates the share record and the grant in a single use case; if grant creation fails the share row is not written. Agents never evaluates a share itself.

### Lifecycle

`Active`, `Deactivated`, `Archived`. Deactivated rejects new executions but preserves history. Archived is read-only and hidden from listings. **Soft delete only**: an Agent is deleted by PostgreSQL delete of directory rows after all execution references are gone; while any `orchestration.agent_executions` row references an `AgentVersionId`, the version row and the Agent row are retained. This rule is not enforceable by foreign key (no cross-schema FK per [ADR-0004](../adr/0004-database-and-module-ownership.md)); it is enforced in the Agents application service, which queries the Orchestration contract `IExecutionReferenceQuery`.

Purging an agent is permitted only when the requesting organization is authorized and every referencing execution is older than the retention window; this requires a Platform Administrator action for agents referenced outside the organization.

### Organization boundary enforcement

Every Agents command derives `OrganizationId` from the validated membership, never from the request body. Platform-owned agents are writable only through Platform Administrator permissions; an organization may read and clone them but never modify them. Cloning a Platform agent creates a new Organization-owned Agent with `VersionNumber = 1` and no back-reference that could later mutate the source.

## Alternatives

1. **Three ownership types including User in V1.** Rejected: it requires Governance scope changes and a personal-to-organization transfer workflow that no validated requirement demands.
2. **Visibility as an access-control list per agent version.** Rejected: it duplicates Governance resource grants and makes visibility change part of the immutable version, forcing a republish to change who can see the agent.
3. **Public cross-organization sharing in V1.** Rejected: Governance defers cross-organization sharing; enabling it would create an authorization path the PDP does not model.
4. **Hard delete of agents and versions.** Rejected: historical executions must remain explainable; deleting a referenced version breaks trace reconstruction.

## Consequences

Positive:
- Ownership and visibility are a closed, testable set.
- Sharing reuses the existing resource-grant mechanism instead of a second ACL.
- Historical executions remain reconstructible.

Negative:
- Promotion of a privately prototyped agent to organization visibility is a two-step operation rather than an implicit consequence of publishing.
- Purge of referenced agents requires an administrative path.

## Security implications

- Any non-Platform agent read must pass CP-02 and CP-03 with the organization resolved from server context.
- A Platform-owned agent must never be modified by an organization-scope permission; the Agents module rejects this before the PDP is reached as defense in depth, and the PDP rejects it as the authoritative check.
- `Public` visibility never implies that the agent's knowledge sources or tools are public.

## Operational implications

- Archival is used for the deletion workflow so that operational queries keep a stable set of active agents.
- Operators need an audit view of ownership transfer and purge operations.

## Open questions

- Whether organization-owned `Public` agents should be allowed inside an organization that enables a "catalog" setting. Tracked in the architecture review.
