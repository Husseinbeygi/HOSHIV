# Agent Versioning and Publishing

## 1. Purpose and fixed decisions

An Agent Version is the unit of reproducibility for every execution. This document specifies how versions are created, validated, published, superseded, deprecated, retired and rolled back, what happens to sessions that pin a version, and which audit evidence is retained.

Fixed by [ADR-016](../../../architecture/adr/ADR-016-immutable-agent-versioning.md), [ADR-017](../../../architecture/adr/ADR-017-session-snapshot-semantics.md) and the baseline section 4:

| Decision | Value | Status |
|---|---|---|
| Identifier | Monotonic integer `VersionNumber` per agent, starting at 1, allocated at publish | Fixed |
| Ordering | `VersionNumber` only; no semantic version strings, no date labels | Fixed |
| Identity | `AgentVersionId` (Guid); `(AgentId, VersionNumber)` unique | Fixed |
| Integrity | `ContentHash` = SHA-256 over canonical JSON of version content | Fixed |
| Mutability | Draft is editable; published version content is immutable | Fixed (ADR-012 precedent) |
| Concurrency | Unique `(agent_id, version_number)` plus an optimistic check on the `Agent` row; concurrent publish gives 409 `publish_conflict` | Fixed |
| Rollback | Move `LatestStableVersionId` to a prior published version; never mutate a version | Fixed |
| Status set | `Draft`, `Published`, `Deprecated`, `Retired` | Fixed |
| Session behaviour | Sessions keep their pin; only an explicit `SessionMigration` moves them | Fixed (ADR-017) |

## 2. Version identity and numbering

### 2.1 Number allocation

- `VersionNumber` is allocated inside the publish transaction as `max(version_number) + 1` for that agent, computed under `SELECT ... FOR UPDATE` on the `agents.agents` row.
- Numbers are contiguous by allocation, not by database sequence: if a publish transaction fails after allocation, nothing is written and the number is reused by the next publish, so operator-facing history has no gaps.
- A deprecated or retired version keeps its number forever. A number is never reused across successful publishes.
- The draft carries `VersionNumber = NULL` and is not part of the numbered sequence.

### 2.2 Content fingerprint

`ContentHash` is computed over a canonical content document and is recorded on the version **and copied onto every execution** at execution start, so tampering with published content is detectable by re-hashing.

```text
content = {
  "schemaVersion": 1,
  "instructions": {
    "agentLayer": { "text" : "..." },
    "variables": [ { "name", "type", "required", "default" } ]
  },
  "capabilities": [ <sorted cap: codes> ],
  "tools": [ { "toolDefinitionId", "toolDefinitionVersionId" } ],
  "knowledge": [ { "knowledgeSourceId", "sourceVersionId" } ],
  "modelBinding": {
    "modelProfileVersionId",
    "embeddingModelProfileVersionId",
    "fallbackChain": [ ... ],
    "requiredModelCapabilities": [ ... ],
    "budget": { ... },
    "localOnly": false
  },
  "executionPolicy": {
    "maxSteps", "maxToolCalls", "maxInputTokens", "maxOutputTokens", "timeoutSeconds", "maxApprovals"
  },
  "policyBindingReferences": [ <sorted policy binding ids> ]
}
```

Canonicalisation rules (fixed by ADR-016): UTF-8; object keys sorted lexicographically at every level; absent optional fields omitted rather than `null`; arrays that represent sets sorted by their identifying key, arrays that represent order left ordered; numbers rendered without trailing zeros; no insignificant whitespace. The result is hashed with SHA-256 and stored as 64 lowercase hex characters.

The hash **excludes** `AgentId`, `AgentVersionId`, `VersionNumber`, lifecycle timestamps, validation report content and display-only metadata. Two versions with equal content therefore share a hash but remain distinct versions: the hash is used for duplicate detection, audit integrity and cache keys, never for identity.

## 3. Version states and transitions

```mermaid
stateDiagram-v2
    [*] --> Draft: "CreateAgent or first edit after publish"
    Draft --> Draft: "Update content"
    Draft --> Published: "Validate and publish"
    Draft --> [*]: "Discard draft"
    Published --> Deprecated: "Deprecate"
    Deprecated --> Published: "Undeprecate"
    Published --> Retired: "Retire"
    Deprecated --> Retired: "Retire"
    Retired --> [*]
```

| Transition | Command | Permission (proposed) | Preconditions | Effects |
|---|---|---|---|---|
| none to `Draft` | `CreateAgent` or `BeginDraft` | `agent.create` / `agent.update` | Agent is `Active` or `Deactivated`; no open draft | Creates the single draft version row |
| `Draft` to `Draft` | `UpdateDraft` | `agent.update` | Draft is current; `ContentRevision` matches | Replaces content children atomically; clears `ValidatedContentHash` |
| `Draft` to `Published` | `PublishVersion` | `agent.publish` | Validation report has no errors; content hash equals the validated hash; agent is `Active` or `Deactivated` | Allocates the number, flips status, sets `LatestStableVersionId`, clears the draft pointer |
| `Draft` to none | `DiscardDraft` | `agent.update` | — | Deletes the draft row and children; published history untouched |
| `Published` to `Deprecated` | `DeprecateVersion` | `agent.publish` | Agent is not `Archived` | Sets `deprecated_at` and reason; emits `AgentVersionDeprecated` |
| `Deprecated` to `Published` | `UndeprecateVersion` | `agent.publish` | — | Reverses deprecation; audited |
| `Published`/`Deprecated` to `Retired` | `RetireVersion` | `agent.publish` | For the current `LatestStableVersionId`, a `replacementVersionId` or `expectNoReplacement = true` is required | Sets `retired_at`; emits `AgentVersionRetired` |

`Retired` is terminal. Restoring retired content means publishing a **new** version with the same content (a new `VersionNumber`, an equal `ContentHash`) and recording provenance in the publish note. No version number is ever rewritten.

## 4. Editing a published agent (draft mechanics)

1. `BeginDraft` is idempotent: if `Agent.CurrentDraftVersionId` is not null it returns the existing draft with 200. A concurrent second creation is resolved by the optimistic `Agent.Version` check (409 `concurrency_conflict`); a retry then returns the winning draft.
2. A draft may be seeded from any published version of the agent (`seedFromVersionId`, default `LatestStableVersionId`). Seeding copies content; it does not link to the source version.
3. `UpdateDraft` requires the current `ContentRevision`. A mismatch returns 409 `draft_modified` with the current revision and the id of the last modifier, never another user's uncommitted content.
4. Any content change clears `ValidatedContentHash`; publishing after an unvalidated change fails with 422 `validation_required`.
5. Editing a published version is impossible: content columns are write-once once the status leaves `Draft`, enforced by the application and by a database trigger (**Proposed** P1).

## 5. Validation

### 5.1 Workflow

```mermaid
sequenceDiagram
    actor Author as "Agent Author"
    participant API as "Agents API"
    participant App as "Agents Application"
    participant Val as "Validation Service"
    participant Deps as "Tools / Knowledge / Models Contracts"
    participant Gov as "Governance PDP"
    participant DB as "agents schema"

    Author->>API: PUT /api/v1/agents/{id}/draft
    API->>App: UpdateDraft
    App->>Gov: Evaluate agent.update
    Gov-->>App: Allow
    App->>DB: Replace draft content children
    App-->>Author: 200 ContentRevision and cleared validation
    Author->>API: POST /api/v1/agents/{id}/draft/validate
    API->>App: ValidateDraft
    App->>Val: Run static rules
    Val->>Deps: Resolve tool, knowledge and model references
    Deps-->>Val: References and capability metadata
    Val-->>App: Findings
    App->>DB: Insert agent_validation_reports and set validated hash
    App-->>Author: 200 report
    Author->>API: POST /api/v1/agents/{id}/publish
    API->>App: PublishVersion
    App->>Gov: Evaluate agent.publish
    Gov-->>App: Allow
    App->>DB: Lock agent, compare hashes, allocate number, insert version
    App-->>Author: 201 version number and content hash
```

Validation is a **separate command** from publish so that a cross-module check can fail without holding a write lock and a publish attempt can be rejected without re-running validation.

### 5.2 Rule set

| Category | Code | Severity | Rule |
|---|---|---|---|
| Instructions | `instructions.empty` | Error | The agent instruction layer is non-empty after trimming |
| Instructions | `instructions.template_invalid` | Error | Every placeholder matches the closed grammar ([prompt-management.md](prompt-management.md)) |
| Instructions | `instructions.undeclared_variable` | Error | A placeholder is not declared in the variable list |
| Instructions | `instructions.unused_variable` | Warning | A declared variable never appears |
| Instructions | `instructions.size_exceeded` | Error | Instruction bytes exceed the platform maximum (default 64 KiB) |
| Instructions | `instructions.reserved_placeholder` | Error | A reserved placeholder is used (P3) |
| Capabilities | `capability.unknown_code` | Error | Code outside the platform catalogue ([capabilities-and-permissions.md](capabilities-and-permissions.md)) |
| Capabilities | `capability.tool_without_model_support` | Error | `cap:tool.invoke` declared but the bound model profile version lacks tool-calling capability |
| Capabilities | `capability.binding_without_declaration` | Error | A tool or knowledge binding exists without its corresponding capability |
| Capabilities | `capability.declaration_without_binding` | Error | `cap:tool.invoke` with no tool binding, or `cap:knowledge.retrieve` with no knowledge binding |
| Tools | `tool.version_not_published` | Error | A bound tool definition version is not published in Tools |
| Tools | `tool.binding_denied_for_author` | Warning | The author cannot use the bound tool (advisory evaluation, §7.2) |
| Tools | `tool.max_bindings_exceeded` | Error | More than 32 tool bindings |
| Knowledge | `knowledge.source_not_found` | Error | A bound source does not exist or belongs to another organization |
| Knowledge | `knowledge.source_retired` | Error | A bound source version is retired |
| Knowledge | `knowledge.max_bindings_exceeded` | Error | More than 64 knowledge bindings |
| Model | `model_binding.unresolved` | Error | The bound model profile version does not exist or is not available to the organization |
| Model | `model_binding.capability_missing` | Error | A required model capability is absent ([model-binding.md](model-binding.md) section 5) |
| Model | `model_binding.fallback_missing` | Error | A declared fallback is unresolvable while the primary is not optional |
| Model | `model_binding.local_only_violation` | Error | Local-only declared but a bound profile version is remote |
| Model | `model_binding.budget_exceeds_platform_max` | Error | A budget ceiling exceeds the platform maximum |
| Policy | `policy_binding.unresolved` | Error | A platform or organization policy binding reference does not exist |
| Policy | `policy_binding.cross_organization` | Error | An organization policy binding of another organization is referenced |
| Scope | `cross_organization_reference` | Error | Any binding references a resource owned by another organization |
| Quality | `content.hash_duplicate` | Warning | The content hash equals a prior version of the same agent (ADR-016: warn, never block) |
| Quality | `visibility.publish_mismatch` | Warning | A `Private` agent publishes its first version (expected for prototypes; surfaced in the UI) |

### 5.3 Validation report

`AgentValidationReport` is append-only per attempt: `id`, `agent_id`, `agent_version_id` (the draft), `content_revision`, `content_hash`, `status` (`Passed`, `PassedWithWarnings`, `Failed`, `DependencyUnavailable`), `findings` (jsonb array of `{code, severity, path, message, references}`), `validated_at`, `validated_by_user_id`, `validator_version`. Reports are never edited; the draft stores only the latest report id and `ValidatedContentHash`.

`validator_version` records the rule-set version. A rule-set change does not retroactively invalidate published versions; it applies to new validations only.

### 5.4 Validation versus authorization

Validation answers *is this configuration internally consistent and within static platform limits*. It never answers *may this user execute this agent*, and a passed validation is not a permission ([capabilities-and-permissions.md](capabilities-and-permissions.md) section 7).

## 6. Publishing concurrency

### 6.1 Transaction shape

One transaction in the `agents` schema:

```text
BEGIN;
  SELECT * FROM agents.agents WHERE id = @agentId FOR UPDATE;
  -- expected Agent.Version mismatch -> 409 concurrency_conflict
  SELECT * FROM agents.agent_versions WHERE id = @draftId AND status = 'Draft' FOR UPDATE;
  -- draft missing or no longer current          -> 409 draft_not_open
  -- expectedContentHash <> draft.content_hash   -> 409 content_hash_mismatch
  -- draft.content_hash <> validated_content_hash -> 422 validation_required
  SELECT COALESCE(MAX(version_number), 0) + 1 FROM agents.agent_versions WHERE agent_id = @agentId;
  UPDATE agents.agent_versions
     SET status = 'Published', version_number = @n, published_at = now(), published_by = @userId
   WHERE id = @draftId;
  UPDATE agents.agents
     SET latest_stable_version_id = @draftId, current_draft_version_id = NULL, version = version + 1
   WHERE id = @agentId;
  INSERT INTO agents.agent_change_log (...);
  INSERT INTO agents.outbox_messages (... AgentVersionPublished ...);
COMMIT;
```

A new draft is created lazily on the next edit, not inside the publish transaction.

The unique index on `(agent_id, version_number)` filtered by `version_number IS NOT NULL` is the last line of defence: a duplicate insert raises `23505`, mapped to 409 `publish_conflict`.

### 6.2 Outcomes

| Situation | Result |
|---|---|
| Two publishes of the same draft, concurrent | One 201; the other 409 `publish_conflict` (unique violation or `draft_not_open`) |
| Publish from a stale `expectedAgentVersion` | 409 `concurrency_conflict`; nothing allocated |
| Content changed after validation | 422 `validation_required` |
| Client sends a different `expectedContentHash` | 409 `content_hash_mismatch`; the response carries the current hash so the client can re-validate |
| Validation report has errors | 422 `validation_failed` with the report id |
| Agent is `Archived` | 409 `agent_archived` |
| Agent is `Deactivated` | Allowed; the version exists but is not selectable until reactivation |
| PDP denies | 403 with `decisionId`; nothing allocated |

`publish_conflict` is retryable only after the client reloads the agent and re-validates. Automatic retry of the same publish command is forbidden because the client must re-confirm the expected hash.

## 7. Publish-time versus execution-time checks

### 7.1 Division of work

| Check | Publish time | Execution time | Rationale |
|---|---|---|---|
| Instruction grammar and size | Blocking | Not repeated | Static property of the content |
| Capability codes in the catalogue and consistent with bindings | Blocking | Capability coverage re-checked as an additional gate | Static property, then narrowing at runtime |
| Model capability requirements satisfied by the bound profile version | Blocking | Re-checked by Models at routing time | Profiles change availability after publication |
| Tool and knowledge references resolvable and same organization | Blocking | Permission re-checked per invocation | References can be retired after publication |
| User permission on the agent | No | Authoritative, at every checkpoint | Permissions are live |
| Tool invocation authorization | Advisory warning only | Authoritative | Authorization must not be pre-decided |
| Retrieval authorization | No | Authoritative, per retrieval | Classification and ACLs change |
| Budget ceilings within platform maxima | Blocking | Enforced | Static limit plus runtime enforcement |

### 7.2 Why authorization is not a publish precondition

Publishing requires `agent.publish`. It does not require the author to hold every permission their agent's users will need, because effective permissions at execution time belong to the requesting user, never to the author. The advisory `tool.binding_denied_for_author` warning informs authors whose configuration they could not themselves exercise; it never blocks publication and never grants anything.

## 8. Rollback

- Command: `RollbackAgent(agentId, targetVersionId, expectedAgentVersion, reason)`.
- Preconditions: the target version is `Published` or `Deprecated` and belongs to the same agent; `agent.publish` (checkpoint CP-15, see [authorization checkpoints](../security/authorization-checkpoints.md)); the agent is not `Archived`.
- Effect: `Agent.LatestStableVersionId = targetVersionId`. No version row changes, no number is allocated, no status changes.
- The target may be earlier or later than the current pointer. A rollback is a pointer move, not a history rewrite.
- A rollback never touches sessions; sessions pinned to the replaced version keep that pin (section 9).
- Audit: `agent_change_log` entry `latest_stable_moved` with from/to version numbers, reason and `DecisionId`.
- Integration event: `AgentLatestStableChanged` so new-session selectors refresh their default.

## 9. Interaction with active sessions

Fixed by [ADR-017](../../../architecture/adr/ADR-017-session-snapshot-semantics.md): a session stores a configuration pin and never a permission snapshot. Conversations owns the pin; Agents owns the definition that the pin references.

### 9.1 What each Agents event does to an existing session

| Event in Agents | Session pinned to the affected version | Other sessions of the agent |
|---|---|---|
| `AgentVersionPublished` (version N+1) | Unaffected: keeps pin N; the UI may show a "newer version available" badge | Unaffected |
| `Agent.LatestStableVersionId` moved | Unaffected: the pin is explicit, never derived from the pointer | Sessions created after the change pin the new pointer |
| Draft edited | Unaffected: the draft is never executable | Unaffected |
| `AgentVersionDeprecated` | Continues; the UI shows a deprecation warning; removed from new-session selectors | Unaffected unless they pin the same version |
| `AgentVersionRetired` | Blocked for new turns with 409 `agent_version_retired` until `SessionMigration` succeeds; a running execution completes | Unaffected unless they pin the same version |
| `AgentDeactivated` | Blocked for new turns with 409 `agent_deactivated` | Same |
| `AgentArchived` | Same as deactivated, permanent | Same |
| `AgentVisibilityChanged` | The next turn is re-authorized against the new visibility; loss of access yields 403 `authorization_denied` | Same |

### 9.2 `SessionMigration` is the only way a pin changes

`SessionMigration` is a **Conversations** command (owner: Conversations; recorded in the `conversations` schema). Agents contributes resolvability and selectability:

```csharp
namespace Hoshiv.Agents.Contracts;

public sealed record SessionMigrationTarget(
    Guid AgentId,
    Guid AgentVersionId,
    int VersionNumber,
    string ContentHash,
    Guid ModelProfileVersionId,
    AgentVersionStatus VersionStatus);

public enum MigrationTargetRejection
{
    AgentNotFound,
    AgentArchived,
    AgentDeactivated,
    VersionNotMigratable,
    CrossOrganization,
    DeprecatedRequiresAcknowledgement
}

public interface ISessionMigrationTargetResolver
{
    Task<(SessionMigrationTarget? Target, MigrationTargetRejection? Rejection)> ResolveAsync(
        Guid agentId, Guid agentVersionId, Guid requestingOrganizationId,
        bool acknowledgeDeprecated, CancellationToken ct);
}
```

Migration rules:

1. Only `Published` and `Deprecated` versions are migratable. `Deprecated` requires `acknowledgeDeprecated = true`; `Retired` and `Draft` are refused with `VersionNotMigratable`.
2. The migration record stores `from_version_id`, `to_version_id`, `requested_by`, `approved_by`, `requested_at`, `applied_at`; Conversations owns the table and Agents supplies the validated target and hash.
3. Authorization: the requester needs the session permission on the session **and** `agent.execute` on the target version. A session owner cannot migrate onto a version they may not execute.
4. The target version's model profile version is migrated together with the pin; a migration that changes the model profile requires the same approval as any model route change, including `model.use.external` when the target is remote.
5. Migration applies to the **next** turn. The current turn is never interrupted; a message in flight completes under the old pin and records the old `AgentVersionId`.
6. Migration is never automatic. There is no auto-upgrade on deprecation and no auto-migration on retirement; retirement produces a blocked session and an operator task, which is the deliberate trade-off of ADR-017.
7. A migration cannot move between agents. Cross-agent continuation is a new session.

### 9.3 Retiring the version that most sessions pin

Retirement does not force migration in V1. Before confirming, the operator sees the number of pinned sessions obtained through the Conversations contract. Retiring the current `LatestStableVersionId` requires a replacement version or an explicit `expectNoReplacement`. Sessions that are not migrated stay blocked (section 9.1) and appear in an operator report until migrated or abandoned.

## 10. Persistence

Physical tables are specified in [agents schema](../persistence/agents-schema.md): `agents.agent_versions` (with `status`, `version_number`, `content_hash`, `validated_content_hash`, `content_revision`, `published_at`, `published_by`, `deprecated_at`, `retired_at`), `agents.agent_version_instruction`, `agents.agent_version_capabilities`, `agents.agent_version_tool_bindings`, `agents.agent_version_knowledge_bindings`, `agents.agent_version_model_bindings`, `agents.agent_version_execution_policies`, `agents.agent_validation_reports`, `agents.agent_change_log`, `agents.outbox_messages`.

| Invariant | Enforcement |
|---|---|
| Unique `(agent_id, version_number)` | Unique index filtered on `version_number IS NOT NULL` |
| At most one draft per agent | Partial unique index on `(agent_id)` where `status = 'Draft'` |
| Published content immutable | Application check plus a trigger rejecting content-column updates when `status <> 'Draft'` (**Proposed** P1) |
| Validated hash equals content hash at publish | Application check inside the publish transaction |
| Versions never deleted while referenced | Application check through `IExecutionReferenceQuery`; no cross-schema foreign key by design |

Retention: referenced versions follow execution retention and are otherwise retained indefinitely (rows are small). Validation reports follow their version. `agent_change_log` follows the 1-year audit retention in the baseline.

## 11. Authorization

Checkpoint numbers follow the canonical register in [authorization checkpoints](../security/authorization-checkpoints.md), which is authoritative for numbering.

| Operation | Checkpoint | Permission (proposed) | Obligations |
|---|---|---|---|
| Read version metadata and history | CP-02 | `agent.read` | Hide instruction text without the instruction-read permission |
| Begin, update or discard a draft | CP-03 | `agent.update` | — |
| Validate draft | CP-03 | `agent.update` | — |
| Publish | CP-15 | `agent.publish` | — |
| Rollback, deprecate, undeprecate, retire | CP-15 | `agent.publish` | — |

Every decision id is recorded in `agent_change_log`; denials return the `decisionId` in the RFC 9457 problem body.

**One permission for four lifecycle actions (V1):** publish, deprecate, undeprecate, retire and rollback all require the same permission `agent.publish` at CP-15. The permission is identical; the evaluation still distinguishes the actions through the action code in `AuthorizationEnvironment.Purpose` (`agent.publish`, `agent.deprecate`, `agent.undeprecate`, `agent.retire`, `agent.rollback`), which is recorded on the decision and in the change log so that obligations and audit can differ per action without a different permission code.

V1 deliberately does **not** introduce a distinct `agent.retire` or `agent.deprecate` permission: separation would fragment role matrices before there is evidence that organizations want "may publish but may not withdraw" as a role split. A dedicated code is recorded as an Open question in section 15.

## 12. Events

| Integration event | Payload | Consumers |
|---|---|---|
| `AgentVersionPublished` | `AgentId`, `AgentVersionId`, `VersionNumber`, `ContentHash`, `PublishedByUserId` | Observability |
| `AgentLatestStableChanged` | `AgentId`, from, to, reason | Conversations (new-session selector), Observability |
| `AgentVersionDeprecated` | `AgentId`, `AgentVersionId`, reason | Conversations (warn pinned sessions) |
| `AgentVersionRetired` | `AgentId`, `AgentVersionId`, replacement | Conversations (block pinned sessions), Orchestration (refuse new executions) |

Payloads never carry instruction text or the full content document; consumers that need content call `IAgentVersionResolver.GetVersionSnapshotAsync`.

## 13. Failure behaviour

| Failure | Behaviour |
|---|---|
| A validation dependency (Tools, Knowledge, Models) is unavailable | Report status `DependencyUnavailable`; the draft is preserved; publish returns 422 `validation_dependency_unavailable`; no partial result is cached as passed |
| Crash after commit, before the response | The version is published; a client retry receives 409 `draft_not_open` plus current agent state; `Idempotency-Key` on the publish endpoint prevents a duplicate side effect |
| Crash inside the transaction | Rolled back; no number consumed |
| Outbox insert fails | Transaction rolls back; no version exists without its event |
| Publish while the agent is archived concurrently | Row lock plus status check yield 409 `agent_archived` |
| Re-hash mismatch on a stored published version | Integrity job reports `content_hash_tampered`; the version is quarantined from new sessions and an operator incident is raised |

## 14. Testing

| # | Test | Type | Expected |
|---|---|---|---|
| V-1 | Sequential publishes | Integration | Numbers 1, 2, 3; pointer follows each publish |
| V-2 | Eight parallel publishes of one draft | Integration | Exactly one 201, seven 409 `publish_conflict`, one version row |
| V-3 | Content update on a published version | Integration | Rejected by the application and by the trigger |
| V-4 | Canonicalisation | Unit | Key order irrelevant, set order irrelevant, array order preserved, nulls omitted, hash stable across processes |
| V-5 | Hash equal to a previous version | Integration | Warning only; publish succeeds |
| V-6 | Validate, edit, publish | Integration | 422 `validation_required` |
| V-7 | `expectedContentHash` mismatch | Integration | 409 `content_hash_mismatch` with the current hash |
| V-8 | Unknown capability code | Domain unit | `capability.unknown_code`; publish blocked |
| V-9 | Tool binding to an unpublished tool version | Integration | `tool.version_not_published` |
| V-10 | Rollback from version 3 to 1 | Integration | Pointer moves to 1; no new version; sessions unchanged |
| V-11 | Rollback to a retired version | Integration | 409 `version_not_active` |
| V-12 | Deprecate, then start a new session | Integration | Version absent from selectors; the existing session continues with a warning |
| V-13 | Retire a pinned version | Integration | Running execution completes; next turn 409 `agent_version_retired` |
| V-14 | Migrate to a deprecated version without acknowledgement | Integration | `DeprecatedRequiresAcknowledgement` |
| V-15 | Migrate to a retired or draft version | Integration | `VersionNotMigratable` |
| V-16 | Migration without `agent.execute` on the target | Integration | 403 `authorization_denied` |
| V-17 | Edit while a session is active | Integration | Pin unchanged; the next turn uses the old pin |
| V-18 | Publish on an archived agent | Integration | 409 `agent_archived` |
| V-19 | Tamper with stored published content | Integration | Re-hash mismatch detected; version quarantined |
| V-20 | Validation with Models unavailable | Integration | `DependencyUnavailable`; publish refused; draft intact |

## 15. Proposed decisions and open questions

| # | Decision | Status | Rationale | Open question |
|---|---|---|---|---|
| P1 | Database trigger rejecting content-column updates on non-draft rows | **Proposed** | Defence in depth beyond the application invariant | Trigger cost versus an append-only layout |
| P2 | Validation is a separate command from publish | **Proposed** | Avoids holding a row lock across cross-module calls and allows report reuse | Whether a publish may reuse a stored report whose hash still matches (proposal: yes) |
| P3 | Reserved placeholders are rejected | **Proposed** | Prevents an author from injecting platform layers or fabricating authorization facts | The exact reserved list is in [prompt-management.md](prompt-management.md) |
| P4 | Numbering is table-derived so failed transactions leave no gaps | **Proposed** | Gap-free operator-facing history; cost is a `MAX` under the agent row lock | Acceptable at expected publish volume |
| P5 | Retired versions are restored by publishing equal content under a new number | **Proposed** | Keeps `Retired` terminal while allowing restoration | Whether an emergency un-retire exception is needed |
| P6 | Author-side tool evaluation produces warnings only | **Proposed** | The author's permissions are irrelevant to the runner's permissions | — |
| P7 | Publish, deprecate, undeprecate, retire and rollback all reuse `agent.publish`; actions are distinguished by action-code purpose | **Proposed** | Keeps the V1 role matrix small while the action code preserves audit granularity | Whether a dedicated `agent.retire` / `agent.deprecate` permission is needed so a role can publish without being able to withdraw |
| — | Should a content-hash duplicate block publishing | Open (ADR-016) | — | Proposal: warn, do not block |
| — | May a session pin a `Deprecated` version indefinitely | Open (ADR-017) | — | Proposal: yes, with a warning, until `Retired` |

## 16. Related documents

- [Agents domain model](domain-model.md)
- [Ownership and visibility](ownership-and-visibility.md)
- [Prompt management](prompt-management.md)
- [Capabilities and permissions](capabilities-and-permissions.md)
- [Model binding](model-binding.md)
- [Agents persistence schema](../persistence/agents-schema.md)
- [Authorization checkpoints](../security/authorization-checkpoints.md)
- [Conversations integration](../integration/conversations-integration.md)
- [ADR-012 — Immutable published policy versions](../../../architecture/adr/ADR-012-policy-versioning.md)
- [ADR-016 — Immutable agent versioning](../../../architecture/adr/ADR-016-immutable-agent-versioning.md)
- [ADR-017 — Session snapshot semantics](../../../architecture/adr/ADR-017-session-snapshot-semantics.md)