# Agents Module — Domain Model

## 1. Purpose, scope and boundaries

The Agents module owns the **definition** of an agent: who owns it, who may see it, what it is configured to do, which instruction text it runs, which tools and knowledge sources it may request, which model profile it binds to, and which versions of that definition have been published. It does not execute anything.

| Concern | Owner | Notes |
|---|---|---|
| Agent identity, ownership, visibility, lifecycle | **Agents** | This document |
| Agent Version content (instructions, declarations, bindings, execution policy) | **Agents** | [versioning-and-publishing.md](versioning-and-publishing.md) |
| Instruction layer composition and template grammar | **Agents** | [prompt-management.md](prompt-management.md) |
| Declared capability catalogue | **Agents** | [capabilities-and-permissions.md](capabilities-and-permissions.md) |
| Model profile binding | **Agents** (reference) / **Models** (definition) | [model-binding.md](model-binding.md) |
| Permission catalog, roles, role assignments, policies, grants, authorization decisions | **Governance** | Never duplicated here: [Governance domain model](../../governance/domain-model.md), [Governance contracts](../../governance/contracts.md) |
| Execution lifecycle, ReAct loop, tool-call coordination, budgets at runtime | **Orchestration** | [orchestration domain model](../orchestration/domain-model.md) |
| Sessions, messages, session pins, `SessionMigration` | **Conversations** | [conversations integration](../integration/conversations-integration.md) |
| Model profile versions, capability metadata, provider availability | **Models** | [models integration](../integration/models-integration.md) |
| Tool definition versions and security metadata | **Tools** | [tools integration](../integration/tools-integration.md) |
| Knowledge source lifecycle, retrieval authorization | **Knowledge** / **Retrieval** | [knowledge integration](../integration/knowledge-integration.md) |
| Physical schema | **Agents** | [agents schema](../persistence/agents-schema.md) — this document defines aggregates and invariants only |

Fixed by [module-boundaries.md](../../../architecture/module-boundaries.md) : "Agents: agent definitions, immutable versions, model/tool/knowledge references, budgets. Does not own runtime execution state."

### 1.1 The ten distinct concepts (baseline section 3)

The baselines fixes ten concepts that must never be collapsed. Their ownership in this module:

| # | Concept | Owner | Aggregate |
|---|---|---|---|
| 1 | **Agent** — stable identity/ownership container | Agents | `Agent` (root) |
| 2 | **Agent Version** — immutable published definition | Agents | `AgentVersion` (root) |
| 3 | **Agent Configuration** — content of a draft, edited in place while draft | Agents | content of the draft `AgentVersion` |
| 4 | **Agent Execution** — one run of one Agent Version | Orchestration | `AgentExecution` |
| 5 | **Conversation Session** | Conversations | `Session` |
| 6 | **Model Profile Version** | Models | `ModelProfileVersion` (referenced by scalar id) |
| 7 | **Tool Definition** | Tools | `ToolDefinition` (referenced by scalar id) |
| 8 | **Tool Execution** | Orchestration | tool invocation record |
| 9 | **Knowledge Snapshot** | Conversations (reference), Knowledge (content) | recorded reference only |
| 10 | **Authorization Decision** | Governance (ephemeral) | Orchestration persists a decision *reference* |

An **agent is never an authorization subject**. It holds no permissions, no roles and no grants, and it is never treated as a user (baseline section 2, identity 3). Execution authorization is always evaluated on behalf of the effective user/membership ([execution identity](./../security/execution-identity.md)).

## 2. Bounded context

- **Language**: Agent, Agent Version, Agent Configuration, Draft, Publish, Latest Stable Version, Visibility, Ownership Type, Agent Share, Declared Capability, Instruction Layer, Model Binding.
- **Persistence and events**: the module's tables live in PostgreSQL schema `agents`; there are no cross-schema foreign keys ([ADR-0004](../../../architecture/adr/0004-database-and-module-ownership.md), [ADR-008](../../../architecture/adr/ADR-008-governance-boundary.md)).
- **Layer rules**: Domain references Primitives only; Application references own Domain plus other modules' Contracts; Agents never reads another module's tables.

Terminology is fixed by the baseline section 0: "Organization" (never "tenant"), "Agent Version", "Model Profile Version".

## 3. Ubiquitous language

| Term | Definition | Owner |
|---|---|---|
| **Agent** | Mutable metadata container: identity, ownership, visibility, lifecycle state, pointers to the current draft and the latest stable version. Mutable fields are metadata only — **no configuration content**. | Agents |
| **Agent Version** | Immutable snapshot of the complete agent configuration, identified by `(AgentId, VersionNumber)` plus `ContentHash`. Created only by publishing. | Agents |
| **Agent Configuration** | The content of a version: instruction set, declared capability set, tool bindings, knowledge bindings, model binding, execution policy. | Agents |
| **Draft** | The single open, mutable `AgentVersion` with status `Draft` and `VersionNumber = null`. Not executable and not selectable for sessions. | Agents |
| **Published** | A version that passed validation and was immutably committed with a `VersionNumber`. | Agents |
| **Deprecated** | A published version that remains executable, is hidden from new-session selection, and warns when pinned. | Agents |
| **Retired** | A published version that accepts no new executions; in-flight executions continue; sessions pinned to it must be migrated or blocked. | Agents |
| **Latest Stable Version** | The published version currently pointed to by `Agent.LatestStableVersionId`; the default selection for new sessions and the target of rollback. | Agents |
| **Owner Membership** | The `MembershipId` responsible for a `Private` organization-owned agent. A responsibility reference, **not** a permission. | Agents (value) / Organizations (validity) |
| **Visibility** | `Private`, `Organization`, `Public`. An authorization *input* evaluated by Governance, never a grant evaluated by Agents. | Agents (attribute) / Governance (decision) |
| **Agent Share** | Recorded collaboration intent for a specific grantee; the authoritative authorization record is the Governance `ResourceGrant` referenced by id. | Agents (intent) / Governance (authority) |
| **Declared Capability** | A platform-defined capability code, stored and exchanged with the `cap:` prefix (e.g. `cap:tool.invoke`, `cap:knowledge.retrieve`, `cap:model.use.external`), that an agent version declares as required by its design. **Not a permission**, never compared with one. | Agents |
| **Instruction Layer** | One of four ordered text layers: Platform, Organization, Agent Version, Execution-time context. | Agents (composition) |
| **Model Binding** | The reference from an Agent Version to a `ModelProfileVersionId`, an optional `EmbeddingModelProfileVersionId`, required model capabilities, fallback chain and budget ceilings. | Agents (binding) / Models (definition) |
| **Effective Capability Set** | Runtime intersection of an agent version's declared capabilities, the user's Governance permissions, and the tool/knowledge authorization results. Always narrows. | Computed at execution (Orchestration) |

## 4. Aggregate map

Three aggregates and zero cross-aggregate navigation. `Agent` and `AgentVersion` are **separate aggregate roots** because a published version must be loadable, hashable and referenceable independently of the agent's mutable metadata, and because publication must not contend with metadata edits.

### 4.1 Aggregate A — `Agent` (root)

Fields fixed by the baseline section 4:

| Field | Type | Notes |
|---|---|---|
| `Id` | `Guid` | |
| `OrganizationId` | `Guid?` | `null` if and only if `OwnershipType = Platform` |
| `OwnershipType` | `Platform` \| `Organization` | Immutable after creation |
| `Code` | `string` | Stable, human-readable key, unique per ownership scope (see §5.4) |
| `Name`, `Description` | `string` | Mutable metadata; never affects authorization |
| `OwnerMembershipId` | `Guid?` | Required when visibility is `Private`; optional otherwise |
| `Visibility` | `Private` \| `Organization` \| `Public` | See [ownership-and-visibility.md](ownership-and-visibility.md) |
| `Status` | `Active` \| `Deactivated` \| `Archived` | See §6 |
| `CurrentDraftVersionId` | `Guid?` | At most one open draft |
| `LatestStableVersionId` | `Guid?` | `null` until the first publish; rollback target |
| `ClonedFromAgentVersionId` | `Guid?` | Provenance for audit only; never dereferenced for behaviour |
| `Version` | `int` | Optimistic concurrency token |
| `CreatedAt`, `CreatedByUserId`, `UpdatedAt`, `UpdatedByUserId` | | Audit columns |

The root **does not own** instruction text, capability codes, tool bindings, knowledge bindings, model bindings or execution policy. Those belong to `AgentVersion`.

### 4.2 Aggregate B — `AgentVersion` (root)

| Field | Type | Notes |
|---|---|---|
| `Id` | `Guid` | |
| `AgentId` | `Guid` | Same schema, same module (a same-schema FK is permitted) |
| `Status` | `Draft` \| `Published` \| `Deprecated` \| `Retired` | §7 |
| `VersionNumber` | `int?` | `null` for the draft; allocated at publish; immutable afterwards |
| `ContentHash` | `string(64)` | SHA-256 hex over canonical JSON; §5.2 |
| `ValidatedContentHash` | `string(64)?` | Hash that passed validation; publishing requires equality with `ContentHash` |
| `ValidationReportId` | `Guid?` | Latest validation outcome |
| `ContentRevision` | `int` | Optimistic concurrency token for draft edits |
| `PublishedAt`, `PublishedByUserId`, `DeprecatedAt`, `DeprecationReason`, `RetiredAt`, `RetirementReason` | | Lifecycle metadata |

Children (all owned by exactly one `AgentVersion`, replaced atomically, never updated individually after publish):

| Child | Kind | Cardinality | Described in |
|---|---|---|---|
| `AgentVersionInstruction` | Owned value set | 1..4 rows, one per layer (Platform/Organization layers are *bindings*, not copies — see §4.4) | [prompt-management.md](prompt-management.md) |
| `AgentVersionCapability` | Owned set | 0..n declared capability codes | [capabilities-and-permissions.md](capabilities-and-permissions.md) |
| `AgentVersionToolBinding` | Owned set | 0..n references to Tools definition versions | [tools integration](../integration/tools-integration.md) |
| `AgentVersionKnowledgeBinding` | Owned set | 0..n references to Knowledge source ids (or source-version pins) | [knowledge integration](../integration/knowledge-integration.md) |
| `AgentVersionModelBinding` | Owned entity | Exactly 1 | [model-binding.md](model-binding.md) |
| `AgentVersionExecutionPolicy` | Owned entity | Exactly 1 | [orchestration domain model](../orchestration/domain-model.md) for enforcement semantics |

**Rule:** `Agent` owns lifecycle metadata; it does **not** own version content (baseline section 4). Cross-reference between the two aggregates is by id at the Application layer, inside one transaction of the `agents` schema.

### 4.3 Aggregate C — `AgentShare` (secondary root)

| Field | Type | Notes |
|---|---|---|
| `Id` | `Guid` | |
| `AgentId` | `Guid` | |
| `OrganizationId` | `Guid` | Always equal to the agent's organization in V1 |
| `GranteeType` | `Membership` | V1 uses organization memberships only |
| `GranteeId` | `Guid` | A `MembershipId` |
| `GrantedPermissionCode` | `string` | One of `agent.read`, `agent.execute` (proposed catalogue, §9) |
| `GovernanceGrantId` | `Guid` | Reference to the authoritative Governance `ResourceGrant` |
| `ValidFrom`, `ExpiresAt` | `timestamptz` | Mirrors the grant; Agents never extends beyond it |
| `Status` | `Active` \| `Revoked` | |
| `GrantedByUserId`, `RevokedAt`, `RevokedByUserId` | | Audit |

A separate aggregate because shares have an independent lifecycle (create/revoke) and must not contend with agent metadata edits. **The share row is never the authorization source**; revoking the Governance grant outside the share use case leaves a share row that grants nothing — by design (fail closed), reconciled by a background consistency check (§12.4).

### 4.4 Reference vs copy inside a version

Only data the Agents module owns may be copied into a version. Everything else is a **reference**:

| Content | Stored in version as | Why |
|---|---|---|
| Agent instruction text | Full text (Agents-owned) | Immutability and reproducibility |
| Platform policy text (layer 1) | `PolicyBindingReference` (list of binding ids) + `ContentHash` contribution | Governance owns the text and its versioning; copying it would create drift and a second policy source |
| Organization policy text (layer 2) | `PolicyBindingReference` | Same |
| Tool binding | `ToolDefinitionId`, `ToolDefinitionVersionId` (scalar) + non-authoritative display metadata | Tools owns definitions; Agents never interprets tool security metadata |
| Knowledge binding | `KnowledgeSourceId`, `SourceVersionId?` (scalar) | Knowledge owns sources and classification |
| Model binding | `ModelProfileVersionId`, `EmbeddingModelProfileVersionId?` (scalar) | Models owns profiles and availability |

Because layers 1–2 are references, an execution logs the `PolicySetVersion` that was actually composed — a session observes changes in platform/organization instruction text **live**, exactly as it observes live authorization. This is consistent with [ADR-017](../../../architecture/adr/ADR-017-session-snapshot-semantics.md): configuration owned by the agent is frozen, policy is not.

## 5. Invariants

### 5.1 Ownership

1. `OwnershipType = Platform` ⇔ `OrganizationId IS NULL`. Enforced by the domain and by a database check constraint.
2. `OwnershipType` and `OrganizationId` are immutable after creation; no command accepts them as update fields.
3. `Visibility = Private` requires `OwnerMembershipId IS NOT NULL`, and that membership must be active in the agent's organization (validated through the Organizations contract at command time).
4. A `Platform`-owned agent is never writable by an organization actor — rejected by the Agents application service *before* the PDP call and by Governance at the PDP.

### 5.2 Version content

5. A version row with `Status <> Draft` is never modified except for its status transition fields and lifecycle timestamps. Application-level enforcement plus a database trigger (proposed) rejecting content-column updates on published rows.
6. `ContentHash` is SHA-256 over a canonical JSON document with sorted keys, no nulls, no whitespace, using the same canonicalisation algorithm as publication (§ [versioning-and-publishing.md](versioning-and-publishing.md) §4).
7. Publishing requires `ContentHash = ValidatedContentHash` on the same draft row.
8. `(AgentId, VersionNumber)` is unique globally within `agents.agent_versions` (`VersionNumber IS NOT NULL`).
9. `Agent.LatestStableVersionId` always references a `Published` or `Deprecated` version of the same agent; it never references a `Retired` version.
10. An agent has at most one `Draft` version, matched by `Agent.CurrentDraftVersionId`.

### 5.3 Composition

11. Every `Published` version has exactly one model binding, a positive `MaxInputTokens` budget, and at least one declared capability if it declares any tool bindings.
12. Every tool binding references a `ToolDefinitionVersionId` that is published in Tools at bind time (re-validated at publish time, not at execution time).
13. A version declares no capability code outside the platform catalogue (§9); unknown codes are a validation error, not a warning.
14. A version's execution policy cannot exceed the platform maximum for any limit (baseline section 5).

### 5.4 Uniqueness

15. `Code` is unique per ownership scope: `(OrganizationId, Code)` for organization agents and `Code` for platform agents. Case-insensitive.
16. `ContentHash` duplicates across versions of the same agent are allowed (ADR-016); publishing an identical hash triggers a warning, not a block.

## 6. Agent lifecycle states

```mermaid
stateDiagram-v2
    [*] --> Active: "Create (org or platform owned)"
    Active --> Deactivated: "Deactivate"
    Deactivated --> Active: "Activate"
    Active --> Archived: "Archive"
    Deactivated --> Archived: "Archive"
    Archived --> [*]: "Purge (no execution references)"
    Active --> Active: "Edit draft / Publish / Share / Transfer"
```

| State | New sessions | New executions | Visible in listings | Draft editable | Publish allowed |
|---|---|---|---|---|---|
| `Active` | Yes | Yes | Yes | Yes | Yes |
| `Deactivated` | No | No | Yes (marked) | Yes | Yes (publishes stop being selectable until reactivation) |
| `Archived` | No | No | No (owner/administrator view only, read-only) | No | No |
| Purged (row deleted) | No | No | No | No | No |

`Active` / `Deactivated` / `Archived` are fixed by the baseline section 4 and [ADR-015](../../../architecture/adr/ADR-015-agent-ownership-and-visibility.md). Bulk "activate/deactivate" of versions is expressed per version (`Deprecated`, `Retired`) and per agent (`Deactivated`) — the two axes are orthogonal: an agent may be deactivated while its versions remain published.

## 7. Version lifecycle states

```mermaid
stateDiagram-v2
    [*] --> Draft: "Create agent or edit published agent"
    Draft --> Draft: "Edit content (optimistic ContentRevision)"
    Draft --> Published: "Validate + Publish"
    Draft --> [*]: "Discard draft"
    Published --> Deprecated: "Deprecate"
    Deprecated --> Published: "Undeprecate"
    Published --> Retired: "Retire"
    Deprecated --> Retired: "Retire"
    Retired --> [*]
```

| State | Executable | Selectable for a new session | Pinned by an existing session | Session migration target |
|---|---|---|---|---|
| `Draft` | No | No | No | No |
| `Published` | Yes | Yes | Yes | Yes |
| `Deprecated` | Yes | No | Yes (warning shown) | Yes (requires explicit acknowledgement) |
| `Retired` | Only in-flight executions that already started | No | Pinned sessions become blocked | No |

This state machine is fixed by the baseline section 4 and [ADR-016](../../../architecture/adr/ADR-016-immutable-agent-versioning.md), and its session interaction by [ADR-017](../../../architecture/adr/ADR-017-session-snapshot-semantics.md). The *enforcement* of the "pinned sessions become blocked" row is described in [conversations integration](../integration/conversations-integration.md); the Agents module publishes `AgentVersionRetired` so Conversations can block.

## 8. Ownership of every entity (complete table)

"Ambient" means the entity is not an aggregate root; it is always loaded and modified together with its root, in the same transaction.

| Entity | Aggregate | Kind | Module | Lifetime |
|---|---|---|---|---|
| `Agent` | A | Root | Agents | Archived then purged |
| `AgentShare` | C | Root | Agents | Revoked, retained for audit |
| `AgentVersion` | B | Root | Agents | Published forever while referenced by an execution; never deleted while referenced |
| `AgentVersionInstruction` | B | Child | Agents | Replaced only while Draft |
| `AgentVersionCapability` | B | Child | Agents | Replaced only while Draft |
| `AgentVersionToolBinding` | B | Child | Agents | Replaced only while Draft |
| `AgentVersionKnowledgeBinding` | B | Child | Agents | Replaced only while Draft |
| `AgentVersionModelBinding` | B | Child (1) | Agents | Replaced only while Draft |
| `AgentVersionExecutionPolicy` | B | Child (1) | Agents | Replaced only while Draft |
| `AgentValidationReport` | B | Child (append-only history) | Agents | Retained with version |
| `AgentChangeLogEntry` | — | Append-only audit projection | Agents | 1 year default (baseline section 8) |
| `CapabilityDefinition` | — | Platform catalogue seed | Agents | Application-release scoped |
| `FailureCodeDefinition` | — | Platform catalogue seed | Agents | Application-release scoped |
| `ModelProfileVersion` | — | Reference only | **Models** | Never stored in this module |
| `ToolDefinition` / version | — | Reference only | **Tools** | Never stored |
| `KnowledgeSource` / version | — | Reference only | **Knowledge** | Never stored |
| `ResourceGrant` | — | Reference only (`GovernanceGrantId`) | **Governance** | Never stored |
| `AuthorizationDecision` | — | Never persisted as an entity | **Governance** | Reference persisted by Orchestration |
| `Session` pin | — | Reference only | **Conversations** | Never stored |
| `AgentExecution` | — | Reference only (`IExecutionReferenceQuery`) | **Orchestration** | Never stored |

Physical tables and columns for every row above are specified in [agents schema](../persistence/agents-schema.md); this document deliberately does not restate the DDL.

## 9. Proposed capability-code catalogue (summary)

**Proposed** — full definitions, semantics and validation rules are in [capabilities-and-permissions.md](capabilities-and-permissions.md); the table here fixes the *namespace* so no other document invents a parallel set.

Every capability code is stored and exchanged with the `cap:` prefix; permission codes are always bare. The two namespaces are never compared or mapped one-to-one (ADR-027, "Vocabulary separation rule").

| Namespace | Examples (stored form) | Meaning |
|---|---|---|
| `knowledge.*` | `cap:knowledge.read`, `cap:knowledge.search`, `cap:knowledge.retrieve`, `cap:knowledge.cite` | Whether the agent may read, search and pull bound knowledge content into context |
| `tool.*` | `cap:tool.invoke`, `cap:tool.parallel_invocation` | Whether the agent may propose tool calls at all, and under which shape |
| `agent.*` | `cap:agent.delegate`, `cap:agent.approval_required` | Structural properties of the agent's own configuration |
| `conversation.*` | `cap:conversation.history.read` | Whether prior turns may enter the context |
| `model.*` | `cap:model.use.external` | Whether a remote model route may be used |
| `data.*` | `cap:data.external.transmit`, `cap:data.query.live` | Whether organization data may leave the installation, or live data may be queried |
| `output.*` | `cap:output.structured` | Whether structured output is required |
| `egress.*` | `cap:egress.local_only` (extension proposed here) | Hard local-only constraint |

Technical model properties (tool calling, streaming, context window, embedding dimensions) are **not** capability codes; they belong to the Models capability catalog and are expressed in the model binding.

Capability codes are **declarations about the agent's design**, evaluated at publish time for consistency and at execution time for narrowing. They never grant access and are never consumed by Governance as permissions.

## 10. Published contracts (illustrative)

Contracts expose identifiers and DTOs only — no persistence entities, no EF Core, no `IQueryable` (baseline section 9).

```csharp
namespace Hoshiv.Agents.Contracts;

public sealed record AgentVersionSnapshot(
    Guid AgentId,
    Guid AgentVersionId,
    int VersionNumber,
    string ContentHash,
    AgentVersionStatus Status,
    Guid OrganizationId,
    AgentOwnershipType OwnershipType,
    AgentVisibility Visibility,
    IReadOnlyList<InstructionLayerBinding> InstructionLayers,
    IReadOnlyList<string> DeclaredCapabilities,
    IReadOnlyList<DelegationTargetBinding> DelegationTargets,
    ModelBindingSnapshot ModelBinding,
    ExecutionPolicySnapshot ExecutionPolicy);

/// <summary>
/// An explicitly declared, immutable delegation target. Delegation to any agent not present in this
/// list is rejected by Orchestration before a Governance call is made
/// (see ../orchestration/multi-agent-coordination.md and ../../../architecture/adr/ADR-022-multi-agent-delegation-with-attenuation.md).
/// </summary>
public sealed record DelegationTargetBinding(
    Guid TargetAgentId,
    Guid? PinnedTargetVersionId,      // null = caller must resolve the target's selectable version
    IReadOnlyList<string> AllowedCapabilities,  // cap: codes the parent permits the child to use; attenuation allowlist
    int MaxInvocations);              // per-execution cap for this target

public enum AgentVersionStatus { Draft, Published, Deprecated, Retired }
public enum AgentOwnershipType { Platform, Organization }
public enum AgentVisibility { Private, Organization, Public }

public interface IAgentVersionResolver
{
    /// Returns the immutable snapshot for an execution, or null when the version is not resolvable
    /// for the requesting organization (not found, archived agent, or cross-organization).
    Task<AgentVersionSnapshot?> GetVersionSnapshotAsync(
        Guid agentId, Guid agentVersionId, Guid organizationId, CancellationToken ct);

    /// Returns the version a new session should pin, honouring visibility, agent status and
    /// version status; null when the agent is not selectable for this organization.
    Task<AgentVersionSnapshot?> GetSelectableForNewSessionAsync(
        Guid agentId, Guid organizationId, CancellationToken ct);
}

public interface IExecutionReferenceQuery   // consumed by Agents; implemented by Orchestration
{
    Task<AgentVersionReferenceInfo> GetReferencesAsync(
        Guid agentVersionId, CancellationToken ct);
}

public sealed record AgentVersionReferenceInfo(
    int LiveExecutionCount, DateTimeOffset? OldestLiveExecutionStartedAt, int HistoricalExecutionCount);
```

`GetVersionSnapshotAsync` must never fail open: an unknown organization returns `null`, and callers treat `null` as "not resolvable" and refuse to start an execution.

**Why `DelegationTargets` is part of the snapshot.** Delegation is only permitted to targets declared in the immutable version content ([ADR-022](../../../architecture/adr/ADR-022-multi-agent-delegation-with-attenuation.md)). If the snapshot omitted them, Orchestration could not reject an undeclared target before consulting Governance, and the declared-target control would degrade into a model-chosen target list. The list is therefore part of the contract, not an internal detail. `AllowedCapabilities` is the attenuation allowlist: a child operation not covered by it is denied before Governance is called.

## 11. Module responsibilities and non-responsibilities

| The Agents module does | The Agents module never does |
|---|---|
| Validate configuration shape and static policy maxima at publish time | Decide whether a user may execute the agent (Governance) |
| Resolve visibility as an attribute for the PDP request | Evaluate visibility itself as an access check |
| Record share intent and reference the Governance grant | Create its own ACL or its own permission codes |
| Pin a model profile version reference | Select a provider, run capability negotiation with an adapter, or route to a fallback (Models) |
| Store an execution policy with ceilings | Enforce token/time/budget limits (Orchestration) |
| Compose the four instruction layers deterministically | Interpret model output or decide tool calls (Orchestration) |
| Emit integration events after commit | Move a session to another version (Conversations) |

## 12. Failure behaviour

### 12.1 Cross-module dependency unavailable

| Dependency | Failure | Agents behaviour |
|---|---|---|
| Governance PDP | timeout (> 2 s) or Indeterminate | Deny, fail closed, return `authorization_unavailable` with the `DecisionId` if present |
| Organizations membership query | unavailable | Deny read for the requesting organization; do not serve cached membership |
| Tools definition lookup | unavailable at publish | Publish fails with `validation_dependency_unavailable`; the draft is preserved |
| Knowledge source lookup | unavailable at publish | Publish fails with `validation_dependency_unavailable` |
| Models profile lookup | unavailable at publish | Publish fails with `model_binding_unresolved` unless the binding uses `AllowUnavailableAtPublish = true` (see [model-binding.md](model-binding.md)) |
| Orchestration `IExecutionReferenceQuery` | unavailable | Archive succeeded but purge is refused with `reference_check_unavailable` |

### 12.2 Concurrency

- Every `Agent` command carries the `Version` token; mismatch returns 409 `concurrency_conflict`.
- Every draft edit carries `ContentRevision`; mismatch returns 409 `draft_modified`.
- Publish, rollback, deprecate and retire are compare-and-transition operations on the `Agent` or `AgentVersion` row (see [versioning-and-publishing.md](versioning-and-publishing.md) §6–§8).

### 12.3 Uniqueness and validation errors

| Error code | Trigger | HTTP |
|---|---|---|
| `agent_code_conflict` | `(OrganizationId, Code)` collision | 409 |
| `publish_conflict` | Concurrent publish of the same draft | 409 |
| `draft_modified` | Stale `ContentRevision` | 409 |
| `concurrency_conflict` | Stale `Agent.Version` | 409 |
| `validation_failed` | Validation report has errors | 422 |
| `unknown_capability_code` | Capability outside the catalogue | 422 |
| `cross_organization_reference` | Tool/knowledge/profile owned by another organization | 422 |
| `platform_agent_immutable` | Organization actor attempts a write on a platform agent | 403 |
| `agent_archived` | Any write on an archived agent | 409 |
| `agent_version_retired` | Attempt to pin or migrate to a retired version | 409 |
| `execution_references_present` | Purge while executions reference the version | 409 |

Error bodies are RFC 9457 `application/problem+json` with `code`, `correlationId` and `decisionId` for denials (baseline section 9).

### 12.4 Drift reconciliation

Because `AgentShare` and `Governance.ResourceGrant` are separate records, a background reconciler (hourly) compares active shares against their grants and marks shares whose grant was revoked outside the share use case as `Revoked` with reason `grant_revoked_externally`. It never *creates* a grant to match a share. The reconciler is **Proposed** because the failure mode is safe (deny) and immediate reconciliation is not required for correctness.

## 13. Authorization checkpoints (this module)

Checkpoint numbering is owned by [authorization checkpoints](../security/authorization-checkpoints.md) and is not renumbered here. The Agents module hosts the following checkpoints:

| Checkpoint | Operation | Permission (proposed) | Resource |
|---|---|---|---|
| CP-01 | Create, clone (including clone-from-template and clone-from-platform-agent) | `agent.create` | `Organization` scope of the target organization |
| CP-02 | Read agent, version metadata and version history | `agent.read` | `Agent`, with the `Visibility` attribute; `ResourceVersion` = version number when a version is addressed |
| CP-03 | Update draft, visibility change, share, revoke share, archive | `agent.update`, `agent.share`, `agent.delete` | `Agent` + target version or grantee membership |
| CP-15 | Publish, deprecate, retire, rollback | `agent.publish` | `Agent` + target version |

CP-01..CP-03 are the administration checkpoints also used for the create/read/update of other resources; CP-15 is the lifecycle-transition checkpoint. The prohibition on assignment is enforced at CP-03/CP-15 only and never re-implemented as a separate checkpoint. Consolidated treatment: [ownership-and-visibility.md](ownership-and-visibility.md) §7 and [authorization checkpoints](../security/authorization-checkpoints.md).

**Cloning requires two checkpoints:** CP-01 (create in the target organization) **and** CP-02 (read of the source agent). The source is read and a new resource is created, so a single-check reading is insufficient; both decisions are recorded, and a denial at either checkpoint aborts the clone without creating an agent row.

**CP-15 uses one permission for four actions:** publish, deprecate, retire and rollback all require `agent.publish` in V1. The permission is identical; the authorization evaluation still distinguishes the four actions through the action code carried in `AuthorizationEnvironment.Purpose` (`agent.publish`, `agent.deprecate`, `agent.retire`, `agent.rollback`), so a future split does not require renumbering. A dedicated `agent.retire` (or `agent.deprecate`) permission is an open question, not a V1 requirement — see [versioning-and-publishing.md](versioning-and-publishing.md) §15.

These permission codes are **proposed** and not yet in the Governance permission catalog (baseline section 7); adding them is a Governance catalog release, not an Agents decision.

## 14. Testing

| Test | Level | Expectation |
|---|---|---|
| Ownership type and organization pairing | Domain unit | Constructing either half of the pair is impossible |
| Ownership immutability | Domain unit | Update commands cannot change `OwnershipType`/`OrganizationId` |
| Platform agent write by organization actor | Integration (Testcontainers PostgreSQL + Governance stub) | 403 `platform_agent_immutable`, no row written, PDP never reached with an Allow |
| Single draft per agent | Integration | Two concurrent `CreateDraft` produce one draft and one `draft_exists` |
| Published immutability | Integration | Direct content update on a published version fails at both application and trigger level |
| Content hash stability | Unit | Canonicalisation is order-insensitive for maps and order-sensitive for ordered sets |
| Version number allocation | Integration, 8 parallel publishes | Exactly one success; seven `publish_conflict`; numbers are contiguous |
| Snapshot resolution by organization | Integration | Cross-organization resolution returns `null` |
| Retired version pinning | Integration | New session selection and migration reject `Retired` |
| Dependency outage | Integration | Governance outage denies; Tools outage fails publish without data loss |
| Purge with references | Integration | Purge refused while `LiveExecutionCount > 0` |

Architecture tests: Agents.Domain has no reference to EF Core, ASP.NET Core, another module's Domain, or another module's Infrastructure. Full strategy: [test strategy](../testing/test-strategy.md).

## 14.1 Execution-state vocabulary used by this document

This document refers to execution states only as **references**; Orchestration owns them. For consistency the canonical set is repeated here verbatim: `Queued`, `Initializing`, `Running`, `WaitingForModel`, `WaitingForTool`, `WaitingForApproval`, `Suspended`, `Completed`, `Failed`, `Cancelled`, `TimedOut`. Terminal states are `Completed`, `Failed`, `Cancelled`, `TimedOut`.

Two consequences for the Agents module:

1. `Archived`, `Retired`, `Deactivated` and `Deprecated` are **agent and version** states. They are never execution states; an agent cannot be in an execution state and an execution cannot be in an agent state.
2. Budget exhaustion is not a state: it is `Failed` with `reason_code = budget_exhausted`. A cancellation is not a state either: it sets `cancel_requested_at` and the cancellation epoch, and the execution later becomes `Cancelled` (or another terminal state if it was already finishing).

Authoritative definition: [orchestration domain model](../orchestration/domain-model.md) and [execution lifecycle](../orchestration/execution-lifecycle.md).

## 15. Proposed decisions

| # | Decision | Rationale | Open question |
|---|---|---|---|
| P1 | `Agent` and `AgentVersion` are separate aggregate roots | ADR-016 requires publishing to be an `Agent` compare-and-transition while version content is immutable; one large aggregate would make every draft keystroke load the full version history | Whether a transactional outbox write can be combined with the publish transition in the same command (it can; proposed as such) |
| P2 | Platform/organization instruction layers are stored as policy-binding references, not copied text | Governance owns policy text; copying creates drift and a second policy source | Whether deployments need instruction-text snapshots for forensics (proposal: record `PolicySetVersion` per execution instead) |
| P3 | DB trigger rejecting content-column updates on published version rows | Defence in depth beyond application immutability | Trigger complexity versus an append-only partitioned table |
| P4 | `AgentShare` reconciler runs hourly | Separate aggregates cannot share a transaction; the safe failure is deny | Whether reconciliation should be event-driven from `ResourceGrantRevoked` instead |
| P5 | Capability catalogue is seeded per application release and versioned by `CatalogVersion` | Follows the Governance permission-catalog precedent ([ADR-014](../../../architecture/adr/ADR-014-permission-catalog.md)) | Whether capability codes need their own ADR beyond ADR-027 |

## 16. Related documents

- [Ownership and visibility](ownership-and-visibility.md)
- [Versioning and publishing](versioning-and-publishing.md)
- [Prompt management](prompt-management.md)
- [Capabilities and permissions](capabilities-and-permissions.md)
- [Model binding](model-binding.md)
- [Agents persistence schema](../persistence/agents-schema.md)
- [Governance domain model](../../governance/domain-model.md)
- [ADR-015 — Agent ownership and visibility](../../../architecture/adr/ADR-015-agent-ownership-and-visibility.md)
- [ADR-016 — Immutable agent versioning](../../../architecture/adr/ADR-016-immutable-agent-versioning.md)
- [ADR-017 — Session snapshot semantics](../../../architecture/adr/ADR-017-session-snapshot-semantics.md)