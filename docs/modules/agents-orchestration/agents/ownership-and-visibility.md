# Agent Ownership, Visibility, Lifecycle and Sharing

## 1. Purpose and fixed decisions

This document fixes **who owns an agent, who can see it, who may change it, how ownership moves, and how an agent disappears**, without inventing any authorization mechanism. Every access decision in this document is made by the Governance PDP through `IAuthorizationService.EvaluateAsync` ([Governance contracts](../../governance/contracts.md)); the Agents module only resolves attributes, enforces the organization boundary, and calls the PDP.

Fixed by [ADR-015](../../../architecture/adr/ADR-015-agent-ownership-and-visibility.md) and the baseline section 4:

| Decision | Value | Status |
|---|---|---|
| `OwnershipType` closed set | `Platform`, `Organization` | Fixed (ADR-015) |
| User-owned agents | Deferred in V1 | Fixed (ADR-015) |
| `Visibility` closed set | `Private`, `Organization`, `Public` | Fixed (ADR-015) |
| Lifecycle states | `Active`, `Deactivated`, `Archived` | Fixed (baseline) |
| Sharing mechanism | Governance `ResourceGrant`, referenced by `AgentShare` | Fixed (ADR-015) |
| Deletion | Soft delete, purge only when no execution references remain | Fixed (ADR-015) |
| Cross-organization sharing | Deferred (Governance also defers it) | Fixed |

## 2. Ownership model

### 2.1 Two ownership types

| `OwnershipType` | `OrganizationId` | Created by | Meaning |
|---|---|---|---|
| `Platform` | `NULL` | Platform administration | An installation-wide agent published by the platform operator for every organization |
| `Organization` | non-null | Authorized member of that organization | An organization's own operational asset |

The pairing is enforced three times: in the domain constructor, in a database `CHECK` constraint (`(ownership_type = 'Platform' AND organization_id IS NULL) OR (ownership_type = 'Organization' AND organization_id IS NOT NULL)`), and by the absence of any command field that would set them independently.

`OwnershipType` and `OrganizationId` are **immutable after creation**. There is no "convert to platform" operation and no "adopt into organization" operation; the only cross-owner path is **clone** (§6.6) plus **transfer** (§6.5) inside the same ownership type.

### 2.2 Why user-owned agents are deferred (V1)

A third ownership scope would require:

1. a new `agent` resource scope and a new role-assignment subject/scope combination in Governance (Governance supports `User` (platform) and `Membership` (organization) only, [ADR-013](../../../architecture/adr/ADR-013-role-assignment-scopes.md));
2. a visibility rule for "private to a user across organizations";
3. an ownership-transfer conflict model when the owning user leaves the organization — a case `MembershipId` already models correctly.

The V1 developer-prototyper workflow is served instead by an **organization-owned agent with `Private` visibility and an `OwnerMembershipId`**. Promotion to `Organization` visibility is a visibility change on the same agent, not an ownership change, so it needs no migration of versions, shares or executions.

**Re-evaluation trigger** (from ADR-015): a validated requirement for personal agents usable outside any organization. Until then, the API rejects `ownerType=User` with 422 `unsupported_ownership_type`.

### 2.3 Platform administration versus data access

Platform administration is a permission set, not a data-access right ([Governance policy model §1](../../governance/policy-model.md)). Concretely:

- A `PlatformAdministrator` may create, publish, deprecate, retire and archive **platform-owned** agents.
- A `PlatformAdministrator` has **no implicit read access** to an organization's `Private` or `Organization` visibility agent. Reading organization business content requires an organization membership and a role assignment in that organization.
- A `PlatformAuditor` may read agent metadata (names, ownership, visibility, version history) without reading instruction text or knowledge bindings; instruction text access is subject to an obligation check (§7.3).

## 3. Visibility model

Visibility is an attribute of the **Agent**, not of the Agent Version. Changing visibility never creates a version, never changes `VersionNumber`, and never changes `ContentHash`.

| Ownership | `Private` | `Organization` | `Public` |
|---|---|---|---|
| `Platform` | Platform maintenance only: visible to platform actors with `agent.read`; **not** visible to organizations | Not used in V1 (422 `invalid_visibility`) | Visible to every organization in the installation as a selectable, cloneable, **non-modifiable** resource |
| `Organization` | Visible to `OwnerMembershipId` holders and to members holding an active `AgentShare` for that agent | Visible to every active member of that organization, subject to the PDP | **Not permitted in V1** — cross-organization sharing is deferred ([Governance domain model §8](../../governance/domain-model.md)); 422 `public_visibility_not_supported` |

Fixed rules:

1. **Visibility is evaluated by Governance**, never branched on by Agents as an access check. Agents sends `ResourceReference(ResourceType : "agent", ResourceId: agentId, OrganizationId, ResourceVersion: versionNumber)` plus a visibility resource attribute; the PDP decides.
2. A `Private` agent is invisible to other members of the same organization unless explicitly shared. An organization administrator cannot enumerate private agents they neither own nor were shared.
3. `Public` visibility never implies that the agent's knowledge sources, tools or model profile are accessible. Each is authorized separately at execution time.
4. Visibility is included in the resource attribute set on **every** checkpoint, so a visibility downgrade takes effect on the next request without touching versions or sessions.

### 3.1 Attribute provider contract

```csharp
namespace Hoshiv.Agents.Contracts;

public sealed record AgentAuthorizationAttributes(
    Guid AgentId,
    string ResourceType,          // always "agent"
    Guid OrganizationId,          // owning organization, or the requesting organization for platform agents
    AgentOwnershipType OwnershipType,
    AgentVisibility Visibility,
    Guid? OwnerMembershipId,
    AgentStatus Status,
    Guid? AgentVersionId = null,
    int? VersionNumber = null);

public interface IAgentAuthorizationAttributesProvider
{
    Task<AgentAuthorizationAttributes?> GetAsync(
        Guid agentId, Guid requestingOrganizationId, Guid? agentVersionId, CancellationToken ct);
}
```

The provider returns `null` when the agent does not exist **or** when it belongs to another organization and is not `Public`. `null` produces 404 `agent_not_found`: the existence of another organization's `Private` agent is never disclosed. This is fixed by the isolation requirement (task) rather than proposed.

## 4. Lifecycle: states, transitions and operations

State set is fixed by the baseline: `Active`, `Deactivated`, `Archived`.

| State | Semantics | New sessions | New executions | Listed | Draft edits | Publish |
|---|---|---|---|---|---|---|
| `Active` | Normal operational state | Yes | Yes | Yes | Yes | Yes |
| `Deactivated` | Temporarily withdrawn; all history and published versions preserved | No | No | Yes, marked | Yes | Yes (nothing selectable until reactivated) |
| `Archived` | Read-only; hidden from all listings except the archive view | No | No | Archive view only | No | No |

Transitions: `Create → Active`; `Active ⇄ Deactivated`; `{Active, Deactivated} → Archived`; `Archived → Purged` (row deletion, §8). **Archived is terminal for editing**: there is no un-archive operation in V1, because restoring a resource archived to satisfy a retention obligation requires an explicit operator policy (open question §12).

```mermaid
stateDiagram-v2
    [*] --> Active: "Create (metadata and first draft)"
    Active --> Deactivated: "Deactivate"
    Deactivated --> Active: "Activate"
    Active --> Archived: "Archive"
    Deactivated --> Archived: "Archive"
    Archived --> [*]: "Purge by platform operator"
```

### 4.1 Operation catalogue

Permission codes are **proposed** (§12 P1). Each maps to a checkpoint pattern (CP-`nn`) owned by [authorization checkpoints](../security/authorization-checkpoints.md).

| Operation | Command | Permission (proposed) | Platform agent | Organization agent | Effects |
|---|---|---|---|---|---|
| **create** | `CreateAgent` | `agent.create` | Platform administrator | Member with `agent.create` in that organization | Agent row + first `Draft` version; no published version yet |
| **edit** | `UpdateAgentMetadata`, `UpdateDraft` | `agent.update` | Platform administrator | Owner member, sharee with update authority, or role with `agent.update` | Mutable metadata or draft content only |
| **publish** | `PublishVersion` | `agent.publish` | Platform administrator | Member with `agent.publish` | Allocates `VersionNumber`, sets `LatestStableVersionId` |
| **deprecate** | `DeprecateVersion` | `agent.publish` | Platform administrator | Member with `agent.publish` | Version → `Deprecated`; hidden from new sessions |
| **retire** | `RetireVersion` | `agent.publish` | Platform administrator | Member with `agent.publish` | Version → `Retired`; emits `AgentVersionRetired` |
| **archive** | `ArchiveAgent` | `agent.delete` | Platform administrator | Member with `agent.delete` | Agent → `Archived`; versions untouched; new executions refused |
| **activate** | `ActivateAgent` | `agent.activate` (proposed) | Platform administrator | Member with `agent.activate` | `Deactivated → Active` |
| **deactivate** | `DeactivateAgent` | `agent.deactivate` (proposed) | Platform administrator | Member with `agent.deactivate` | `Active → Deactivated`; running executions not cancelled (§4.2) |
| **clone** | `CloneAgent` | CP-01 `agent.create` (target) + CP-02 `agent.read` (source) | Platform agent → organization-owned copy | New organization-owned agent in the same organization | New agent id, new draft, numbering restarts; provenance recorded |
| **share** | `CreateAgentShare`, `RevokeAgentShare` | `agent.share` | Not applicable (installation-wide) | Member with `agent.share` and share authority over the agent | `AgentShare` + Governance `ResourceGrant` in one use case (§6.4) |
| **transfer** | `TransferAgentOwnership` | `agent.transfer` (proposed) | Responsible platform actor change | Responsibility transfer between memberships of the **same** organization only | `OwnerMembershipId` changes; no version created |
| **delete** | `ArchiveAgent` then `PurgeAgent` | `agent.delete` (+ `agent.purge` proposed) | Platform administrator | `agent.delete` to archive; purge needs a platform operator when references exist outside the organization | Soft delete then physical purge (§8) |

Every operation writes an entry to `agents.agent_change_log` (§9).

### 4.2 Deactivate versus retire versus archive

| Question | `DeactivateAgent` | `RetireVersion` | `ArchiveAgent` |
|---|---|---|---|
| Running executions continue? | Yes, until completion | Yes, until completion | Yes, until completion |
| New sessions may pin it? | No | No for that version; other published versions remain selectable | No |
| Version status changes? | No | `Published`/`Deprecated` → `Retired` | No |
| Reversible? | Yes (`ActivateAgent`) | No (terminal) | No in V1 |
| Draft remains editable? | Yes | Yes | No |
| Integration event | `AgentDeactivated` | `AgentVersionRetired` | `AgentArchived` |

## 5. Organization-boundary enforcement

This section specifies enforcement of two rules: **an organization can never modify a platform-owned agent**, and **organization A can never see organization B's private agent**.

### 5.1 Enforcement layers, in order

1. **Transport.** `OrganizationId` is never read from a request body or query string. It is resolved from the authenticated principal's validated membership (Organizations contract). A request body field that disagrees with the resolved membership is rejected with 400 `organization_scope_mismatch`.
2. **PEP / Application.** The Agents application service loads the agent by id **and** organization predicate: `WHERE id = @id AND (organization_id = @orgId OR ownership_type = 'Platform')`. An organization-owned agent of another organization is indistinguishable from a missing row.
3. **Domain.** `Agent.EnsureWritableBy(caller)` throws `PlatformAgentImmutable` when the agent is platform-owned and the caller is an organization actor, before any PDP call. This is defence in depth, never the authoritative check.
4. **PDP.** The Governance decision is authoritative. Agents never substitutes its own comparison for a `Deny`.
5. **Read models.** The organization predicate is in SQL, not in memory. No pagination window may expose a count that includes another organization's rows.

### 5.2 Access matrix — organization actor

`A` = allowed subject to PDP `Allow`; `D` = denied before the PDP with 404 semantics; `P` = PDP is the only authority (expected outcome shown for an actor holding the matching permission).

| Requesting actor | Platform agent (read) | Platform agent (write) | Own organization's `Organization` agent | Own `Private` agent (not owner, not shared) | Other organization's `Private` agent | Other organization's `Organization` agent |
|---|---|---|---|---|---|---|
| Member with `agent.read` | P (`Allow`, read-only) | D (403) | P (`Allow`) | D (404) | D (404) | D (404) |
| `OwnerMembershipId` holder | P (read-only) | D (403) | P (full) | P (full) | D (404) | D (404) |
| Sharee with an `agent.read` share | P | D (403) | P | P (read-only) | D (404) | D (404) |
| Organization `Admin` without a share | P (read-only) | D (403) | P | D (404) | D (404) | D (404) |
| Member with `agent.update` | P (read-only) | D (403 `platform_agent_immutable`) | P | D (404) unless shared | D (404) | D (404) |
| Member with `agent.publish` | P (read-only) | D (403 `platform_agent_immutable`) | P | D (404) unless shared | D (404) | D (404) |

The asymmetry is deliberate: a platform-agent write returns **403** `platform_agent_immutable` because the policy is public and actionable; a cross-organization attempt returns **404** because existence must not be disclosed. Both fail closed.

### 5.3 Access matrix — platform actor

| Requesting actor | Platform agent write | Organization agent read | Organization agent write |
|---|---|---|---|
| `PlatformAdministrator` | `Allow` with the matching `agent.*` permission | **Deny** unless also a member of that organization with a role assignment | **Deny** except purge (§8.2 rule 3) |
| `PlatformOperator` | Maintenance reads and `agent.purge` only | Deny | `agent.purge` on archived agents only |
| `PlatformAuditor` | Read metadata and version history | Read **metadata only** (no instruction text, no bindings) | Deny |

### 5.4 Storage-level defence

Organization-owned rows carry a non-null `organization_id`; platform rows carry `NULL`. Every organization-scoped read in `agents` constrains on `organization_id`. PostgreSQL Row-Level Security may be added as defence in depth only when the connection/session context can be set and reset safely under pooling; it never replaces the application predicate ([Governance persistence §8](../../governance/persistence-schema.md) applies the same rule to Governance).

## 6. Command specifications

Every command follows one pipeline: **resolve principal → resolve membership → load resource inside the organization predicate → domain invariants → PDP evaluate → transaction → outbox event**. PDP failure means no write.

### 6.1 Create (platform)

- Preconditions: `agent.create` with a platform-scope role assignment (`SubjectType = User`, [ADR-013](../../../architecture/adr/ADR-013-role-assignment-scopes.md)).
- Writes: agent row with `OwnershipType = Platform`, `OrganizationId = NULL`, `Visibility ∈ {Private, Public}`, `Status = Active`, and one `Draft` version with placeholder content that cannot be published until it passes validation.
- Rejects: `Visibility = Organization` → 422 `invalid_visibility`.
- Audit: `agent.created`.

### 6.2 Create (organization)

- Preconditions: `agent.create` in the organization scope.
- Defaults (fixed by the baseline): `Visibility = Private`, `OwnerMembershipId = requesting MembershipId`, `Status = Active`.
- Creating with `Visibility = Organization` additionally requires `agent.publish` at the time visibility is set to `Organization`.
- Rejects: `Visibility = Public` → 422 `public_visibility_not_supported`.

### 6.3 Edit metadata and draft

- Editable metadata: `Name`, `Description`, `Visibility` (§6.3.1), `OwnerMembershipId` (§6.3.2).
- Not editable: `OwnershipType`, `OrganizationId`, `Code`, `Status` (own commands), `LatestStableVersionId` (publish and rollback only).
- Draft content edits are specified in [versioning-and-publishing.md](versioning-and-publishing.md) §5 and never touch the `Agent` row except `updated_at`.

#### 6.3.1 Visibility change

| From → To | Who | Extra permission | Side effects |
|---|---|---|---|
| `Private → Organization` | Owner member or an actor with `agent.share` and update authority | `agent.publish` (organization scope) | Owner membership retained; existing shares become redundant but are **not** deleted |
| `Organization → Private` | Owner member, or an actor with `agent.update` and share authority | none beyond `agent.update` | Shares preserved; non-shared members lose visibility on the **next** request — no version change and no session migration |
| Any → `Public` (organization-owned) | — | — | 422 `public_visibility_not_supported` |

A visibility change never terminates an execution and never changes a session pin; it changes only the next authorization decision ([ADR-017](../../../architecture/adr/ADR-017-session-snapshot-semantics.md)).

#### 6.3.2 Owner membership change

- Allowed only to an active membership of the same organization, by the current owner or an actor holding `agent.transfer`, and audited.
- If the owner membership becomes inactive, the agent stays `Private` and remains reachable only by actors holding `agent.transfer` (typically `Admin`) through an audited reassignment. It is never auto-promoted to `Organization` visibility.

### 6.4 Share and revoke

Fixed by ADR-015: the authoritative grant is the Governance `ResourceGrant`; `AgentShare` records intent and references `GovernanceGrantId`.

```text
CreateAgentShare(agentId, granteeMembershipId, permissionCode in {agent.read, agent.execute}, expiresAt?)
  1. Authorize agent.share on the agent (organization resolved from membership).
  2. Validate the grantee membership is active and belongs to the agent's organization.
  3. Reject permissionCode outside the shareable allowlist
     (agent.update, agent.publish, agent.delete, agent.transfer are never shareable).
  4. Governance IResourceGrantService.GrantAsync(ResourceType = agent, ResourceId, SubjectType = Membership,
     SubjectId = granteeMembershipId, PermissionCode, ExpiresAt).
  5. Insert AgentShare with GovernanceGrantId.

Steps 4 and 5 cannot share a transaction (different schemas). If 5 fails after 4 succeeds, a compensating RevokeAsync is issued.
If the compensation also fails, the orphan grant remains: it conveys exactly the intended share scope, and the reconciler removes it.
```

- Revoke: `RevokeAsync` first, then mark the share `Revoked`. If the grant revoke fails, the share stays `Active` and the call returns 503 `governance_unavailable`, retried by the caller or the reconciler. The share is **never** marked revoked before the grant is revoked.
- A share never confers `agent.share`, `agent.publish`, `agent.delete` or `agent.transfer`.

### 6.5 Transfer (responsibility transfer)

- V1 scope: moving responsibility for an organization-owned agent between memberships of the **same** organization. Cross-organization transfer is unsupported because it is cross-organization sharing, which Governance defers.
- Permission: `agent.transfer` (proposed) plus the Organizations `Owner` designation for source and target membership when the actor is not the current owner.
- Effects: `OwnerMembershipId` changes; `Visibility` unchanged; **no version is created**; sessions keep their pins; shares unaffected.
- Audit: `agent.ownership_transferred` with from/to membership ids and the `DecisionId`.

### 6.6 Clone

- Permissions (two checkpoints, both recorded): CP-02 `agent.read` on the source version **and** CP-01 `agent.create` in the caller's organization. Clone is a create-class operation: it produces a new agent id, a new ownership row and `VersionNumber` restarting at 1, so it is never authorised as an update of the source. A denial at either checkpoint aborts without creating a row.
- Behaviour: creates a new `Organization`-owned agent in the caller's organization with a new `Draft` seeded from the source version content; published numbering starts at 1; `ClonedFromAgentVersionId` is recorded for audit only and is **never dereferenced at execution time**.
- Rebinding required before the clone can be published: knowledge bindings are dropped and must be re-selected from sources visible in the caller's organization; tool bindings are re-validated against the caller's permissions; the model binding is re-validated against organization-approved model profile versions.
- Visibility defaults to `Private` with the caller as `OwnerMembershipId`.
- Cloning a platform agent is the only way an organization obtains a modifiable copy; the source is never modified.
- Cloning is a command, not an aggregate (baseline section 4).

## 7. Authorization

### 7.1 Request construction

Every Agents checkpoint constructs an `AuthorizationRequest` exactly as defined by Governance; no field is added or reinterpreted:

```csharp
var request = new AuthorizationRequest(
    UserId: principal.UserId,
    OrganizationId: resolvedMembership.OrganizationId,
    MembershipId: resolvedMembership.MembershipId,
    PermissionCode : "agent.update",
    Resource: new ResourceReference(
        ResourceType : "agent",
        ResourceId: agent.Id.ToString(),
        OrganizationId: agent.OrganizationId ?? resolvedMembership.OrganizationId,
        ResourceVersion: versionNumber?.ToString()),
    Environment: new AuthorizationEnvironment(
        Purpose : "agent.administration",
        ExecutionMode : "Interactive",
        RequestedAt: timeProvider.GetUtcNow(),
        CorrelationId: correlationId));

var decision = await authorizationService.EvaluateAsync(request, ct);
```

### 7.2 Decision handling

- `Allow` → proceed. `Deny` → 403 with `code = authorization_denied`, `decisionId` and the stable `reasonCode` (never policy internals).
- `Indeterminate` → treated as `Deny` ([ADR-010](../../../architecture/adr/ADR-010-deny-overrides.md)).
- Timeout above 2 s or transport failure → `Deny` with `authorization_unavailable`; no write occurs.
- Mutation checkpoints never cache decisions. A short-lived allow cache is permitted only for the read checkpoint and is invalidated by the organization revocation epoch (baseline section 7).

### 7.3 Obligations

Governance may return obligations (redact, restrict route, prevent export, require approval). For agent administration the applicable ones are hiding instruction text from roles without `agent.instructions.read` (proposed) and hiding knowledge bindings from roles without `knowledge.retrieve`. Read models apply obligations before serialization; they are never advisory.

## 8. Deletion: archive then purge

### 8.1 Why soft delete

Published versions are referenced by rows in `orchestration.agent_executions`. There is no cross-schema foreign key ([ADR-0004](../../../architecture/adr/0004-database-and-module-ownership.md)), so referential protection is an application responsibility. Deleting a referenced version would destroy reproducibility and audit evidence.

### 8.2 Rules (fixed by ADR-015)

1. `ArchiveAgent` is always available to an authorized actor and never deletes rows.
2. `PurgeAgent` physically deletes `agents.agents` and its version hierarchy only when both hold: `IExecutionReferenceQuery.GetReferencesAsync` reports `LiveExecutionCount = 0` and `OldestLiveExecutionStartedAt` is older than the execution retention window (90 days default, baseline section 8); and the caller holds `agent.purge`.
3. If any reference lies outside the requesting organization (a platform agent used by other organizations), purge requires a Platform Administrator action.
4. Large purges are executed by a background job after the command marks the agent as pending purge (an internal marker, not a fourth lifecycle state). The job deletes children first and the `agents.agents` row last, so an interrupted purge is resumable.
5. Purge never deletes rows in `orchestration` or `governance`; those modules retain their own records under their own retention rules. Execution records that reference a purged `AgentVersionId` render as `agent_version_unavailable`; the `ContentHash` recorded at execution start remains the integrity proof.

### 8.3 Failure behaviour

| Failure | Behaviour |
|---|---|
| `IExecutionReferenceQuery` unavailable | Purge refused with 503 `reference_check_unavailable`; the preceding archive is unaffected |
| Purge job crashes mid-way | Idempotent and resumable; remaining child rows are removed on re-run |
| Concurrent publish during purge | Purge aborts on the optimistic `Agent.Version` check |
| Archive while executions are running | Allowed; executions complete, no new execution starts |

## 9. Events and audit

Domain events stay inside Agents. Integration events are durable, written to `agents.outbox_messages` after commit (baseline section 8), and consumed idempotently.

| Integration event | Payload summary | Consumers |
|---|---|---|
| `AgentCreated` | `AgentId`, `OrganizationId`, `OwnershipType`, `Visibility` | Observability, Governance projection |
| `AgentMetadataChanged` | `AgentId`, changed field names (never values of instruction text) | Observability |
| `AgentVisibilityChanged` | `AgentId`, from, to | Conversations selector invalidation |
| `AgentDeactivated` / `AgentActivated` | `AgentId` | Conversations, Orchestration |
| `AgentArchived` | `AgentId` | Conversations, Orchestration |
| `AgentOwnershipTransferred` | `AgentId`, from/to membership | Observability |
| `AgentShareCreated` / `AgentShareRevoked` | `AgentId`, `GranteeId`, `GovernanceGrantId` | Observability |
| `AgentPurged` | `AgentId` | Observability |

Version events are listed in [versioning-and-publishing.md](versioning-and-publishing.md) §12.

`agents.agent_change_log` (baseline table list) records: `id`, `agent_id`, `organization_id`, `operation` (`create`, `metadata_changed`, `visibility_changed`, `activate`, `deactivate`, `archive`, `transfer`, `share_created`, `share_revoked`, `purge`), `actor_user_id`, `decision_id`, `before_hash`/`after_hash` of the metadata JSON, `occurred_at`, `correlation_id`. The change log never stores instruction text.

## 10. Testing

| # | Test | Type | Expected |
|---|---|---|---|
| O-1 | Organization actor updates a platform agent | Integration | 403 `platform_agent_immutable`; no row change; PDP result is `Deny` |
| O-2 | Organization actor publishes a platform agent version | Integration | 403; no version number allocated |
| O-3 | Org A reads Org B's `Private` agent by id | Integration | 404 identical to a random uuid; never 403 |
| O-4 | Org A lists agents | Integration | Org B rows absent from every page and from the total count |
| O-5 | Request body carries a foreign `organizationId` | Integration | 400 `organization_scope_mismatch` |
| O-6 | Organization `Admin` without a share | Integration | `Private` agent absent from listings; direct read 404 |
| O-7 | Platform agent with `Visibility = Organization` | Domain unit | 422 `invalid_visibility` |
| O-8 | Organization-owned `Public` agent | Domain unit | 422 `public_visibility_not_supported` |
| O-9 | Share grants only `agent.execute` | Integration | Sharee can start a session and cannot edit or publish |
| O-10 | Shareable code outside the allowlist | Domain unit | Rejected |
| O-11 | Grant revoked outside the share use case | Integration | Next request denies immediately; reconciler marks the share revoked |
| O-12 | PDP timeout during update | Integration | Denied with `authorization_unavailable`; no write |
| O-13 | Owner membership deactivated | Integration | Agent not auto-promoted; reachable only through `agent.transfer` |
| O-14 | Purge with a live execution | Integration | 409 `execution_references_present` |
| O-15 | Purge of a platform agent used by other organizations | Integration | Refused for organization actors; allowed for a platform operator |
| O-16 | Clone a platform agent | Integration | New organization-owned agent; knowledge bindings dropped; source unchanged |
| O-17 | Deactivate an agent with a running execution | Integration | Execution completes; no new execution starts |
| O-18 | Ownership pairing | Domain unit + integration | Invalid pairing unconstructible; the database constraint rejects a crafted row |
| O-19 | Visibility change during an active session | Integration | Session keeps its execution; the next turn is re-authorized against the new visibility |
| O-20 | Concurrent `TransferAgentOwnership` | Integration | One success, one 409 `concurrency_conflict` |

Full matrix and architecture tests: [test strategy](../testing/test-strategy.md), [test scenarios](../testing/test-scenarios.md).

## 11. Failure modes and mitigations

| Failure | Detection | Mitigation |
|---|---|---|
| Missing organization predicate in a new query | Architecture test forcing repository methods to accept an organization scope; SQL review | Review gate and test |
| Share/grant drift | Hourly reconciler | Reconcile to the grant; never auto-create grants |
| Owner leaves the organization | Agent effectively unowned | Audited `agent.transfer` reassignment |
| Mass deletion by an administrator | Change log shows archive and purge sequence | Soft delete first; purge requires the reference check |
| Cached allow after revocation | Revocation epoch increments on Governance integration events | Cache keyed by epoch; mutation checkpoints never cached |

## 12. Proposed decisions and open questions

| # | Decision | Rationale | Open question |
|---|---|---|---|
| P1 | Add proposed permission codes `agent.activate`, `agent.deactivate`, `agent.transfer`, `agent.purge`, `agent.instructions.read` | Lifecycle operations need distinct permissions so roles can separate an editor from a withdrawer | Separate codes versus policy attributes over `agent.update`/`agent.delete` |
| P2 | `Archived` is terminal (no un-archive) | Archive exists to satisfy retention obligations | Whether an operator-level restore is required |
| P3 | Cross-organization ownership transfer rejected in V1 | It is equivalent to cross-organization sharing, which Governance defers | Revisit together with the sharing design |
| P4 | Purge requires retention-window expiry, not merely zero live executions | A completed execution may still be inside its retention obligation | Whether the window is configurable per organization |
| P5 | Hourly share reconciler | Separate aggregates cannot share a transaction; the safe failure is deny | Whether to reconcile event-driven from `ResourceGrantRevoked` |
| P6 | 403 for platform-agent writes, 404 for cross-organization reads | Existence concealment across organizations versus a publicly stated immutability policy | — |

## 13. Related documents

- [Agents domain model](domain-model.md)
- [Versioning and publishing](versioning-and-publishing.md)
- [Capabilities and permissions](capabilities-and-permissions.md)
- [Governance contracts](../../governance/contracts.md)
- [Governance policy model](../../governance/policy-model.md)
- [Governance authorization](../../../security/governance-authorization.md)
- [Authorization checkpoints](../security/authorization-checkpoints.md)
- [ADR-015 — Agent ownership and visibility](../../../architecture/adr/ADR-015-agent-ownership-and-visibility.md)
- [ADR-009 — RBAC, ABAC and resource ACL](../../../architecture/adr/ADR-009-rbac-abac-acl.md)
- [ADR-014 — Platform-owned permission catalog](../../../architecture/adr/ADR-014-permission-catalog.md)