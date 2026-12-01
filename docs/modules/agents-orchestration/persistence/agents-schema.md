# Agents Module — PostgreSQL Persistence Schema

Status: **Proposed** logical schema for PostgreSQL schema `agents`. It is the physical counterpart of [agents/domain-model.md](../agents/domain-model.md) and [agents/versioning-and-publishing.md](../agents/versioning-and-publishing.md); final SQL migrations follow implementation review. Conventions follow [governance persistence-schema.md](../../governance/persistence-schema.md): UUID primary keys, `timestamptz` timestamps, explicit status columns, optimistic `version` integer, audit columns, partial unique indexes, and check constraints stated as prose plus short check fragments.

## 1. Schema ownership

| Item | Value |
|---|---|
| PostgreSQL schema | `agents` |
| Owning module | **Agents** (`Hoshiv.Agents.Infrastructure`, one DbContext for this schema only) |
| Table list | Fixed by [baseline section 8](../PACKAGE-CONVENTIONS.md) |
| Boundary rule | **No foreign key crosses a schema boundary.** Every FK in this document targets a table in `agents` and nothing else ([ADR-0004](../../../architecture/adr/0004-database-and-module-ownership.md), [module boundaries](../../../architecture/module-boundaries.md)). |
| Cross-module references | Scalar `uuid` columns with no FK: `identity` (`created_by_user_id`, `actor_user_id`), `organizations` (`organization_id`, `owner_membership_id`, `grantee_membership_id`), `models` (`model_profile_id`, `model_profile_version_id`), `tools` (`tool_definition_id`, `tool_definition_version_id`), `knowledge` (`knowledge_source_id`, `source_version_id`), `governance` (`governance_grant_id`, `decision_id`), `orchestration` (executions, read only through `IExecutionReferenceQuery`). |
| Reason | A cross-schema FK would let one module's migration block another's, couple backup and restore order inside one logical database, and create a second write path to another module's rows. Referential integrity across the boundary is an **application responsibility**, named per invariant in section 11. |

Tables in this schema:

```text
agents.agents                            agent aggregate root (mutable metadata)
agents.agent_versions                    version aggregate root (content immutable after publish)
agents.agent_version_instructions        layer-3 instruction content
agents.agent_version_capabilities        declared capability codes
agents.agent_version_tool_bindings       tool references
agents.agent_version_knowledge_bindings  knowledge source references
agents.agent_version_model_bindings      reasoning/embedding model profile references
agents.agent_version_model_fallbacks     declared fallback chain (Proposed table)
agents.agent_version_execution_policies  limits the version declares
agents.agent_validation_reports          append-only validation attempts
agents.agent_shares                      collaboration intent referencing a Governance grant
agents.agent_change_log                  append-only audit projection
agents.outbox_messages                   integration-event outbox (module-owned copy)
```

## 2. Conventions applied in this schema

| Convention | Rule in `agents` |
|---|---|
| Primary keys | `uuid`, generated in application code (never `serial`), so an id can be referenced in an event before commit. |
| Timestamps | `timestamptz not null`; no timestamp without time zone anywhere. |
| Defaults | "no default" means the application supplies the value explicitly. The only SQL defaults are the ones listed in the column tables (`version = 1`, `metadata '{}'`, `false`, numeric seeds such as `12`). |
| Status columns | `varchar(20)` / `varchar(30)` with an explicit `CHECK` list (section 3). Never an opaque integer. |
| Optimistic concurrency | `version integer not null default 1` on every mutable aggregate row; `UPDATE ... WHERE id = @id AND version = @expected`; zero rows is a typed `409`. |
| Audit columns | `created_at`, `created_by_user_id`, `updated_at`, `updated_by_user_id` on mutable tables; `created_at` plus actor on append-only tables. Append-only tables carry **no** `updated_*` columns, so an update is not expressible without a code change. |
| Case-folded keys | `code` uniqueness is case-insensitive through `lower(code)` in the index, not through a `citext` type. |
| Soft delete | Only `agents.agents` is soft-deleted (`status = 'Archived'` plus `purge_requested_at`). Version content is never soft-deleted; see section 8. |
| Naming | `snake_case`; prefixes `ix_` (index), `ux_` (unique), `ck_` (check), `fk_` (foreign key). |

## 3. Closed value sets (status domains)

Each value below is enforced by a `CHECK` constraint, so no code path, migration script or manual `UPDATE` can introduce a value outside the set.

| Domain | Values | Used by |
|---|---|---|
| `ownership_type` | `Platform`, `Organization` | `agents.agents.ownership_type` |
| `agent_visibility` | `Private`, `Organization`, `Public` | `agents.agents.visibility` |
| `agent_status` | `Active`, `Deactivated`, `Archived` | `agents.agents.status` |
| `version_status` | `Draft`, `Published`, `Deprecated`, `Retired` | `agents.agent_versions.status` |
| `instruction_layer` | `Agent` (layer 3 of the four-layer model) | `agents.agent_version_instructions.layer` |
| `share_status` | `Active`, `Revoked` | `agents.agent_shares.status` |
| `share_grantee_type` | `Membership` (only V1 value) | `agents.agent_shares.grantee_type` |
| `validation_status` | `Passed`, `PassedWithWarnings`, `Failed`, `DependencyUnavailable` | `agents.agent_validation_reports.status` |
| `tool_side_effect_class` | `ReadOnly`, `IdempotentWrite`, `NonIdempotentWrite` | `agents.agent_version_tool_bindings.side_effect_class` — a **copy of Tools-owned metadata**, persisted for display and publish-time warnings only; Tools stays authoritative at invocation |
| `outbox_status` | `Pending`, `Dispatched`, `Failed` | `agents.outbox_messages.status` |

`reason_code`-style values (for example `content_hash_mismatch`, `agent_archived`) are **not** a closed database domain. They are stable application constants; the database stores them as bounded `varchar` and the closed set is versioned with the application release, not with the schema. A `CHECK` list would force a migration for every new reason code, which is the coupling the API's forward-compatibility rule exists to avoid.

## 4. Agent tables

### 4.1 `agents.agents`

One row per agent: identity, ownership, visibility, lifecycle state and pointers to the two version slots. **No version content lives here** (baseline section 4).

| Column | Type | Null | Default | Notes |
|---|---|---|---|---|
| `id` | `uuid` | no | — | Primary key |
| `organization_id` | `uuid` | yes | — | Scalar reference to Organizations; null for platform agents |
| `ownership_type` | `varchar(20)` | no | — | `Platform` or `Organization` |
| `code` | `varchar(80)` | no | — | Stable machine key, unique per ownership scope, case-insensitive |
| `name` | `varchar(200)` | no | — | |
| `description` | `varchar(2000)` | yes | — | |
| `visibility` | `varchar(20)` | no | `'Private'` | Authorization **input**, never a grant |
| `owner_membership_id` | `uuid` | yes | — | Scalar reference to Organizations; required when `Private`; a responsibility reference, not a permission |
| `status` | `varchar(20)` | no | `'Active'` | Lifecycle state |
| `current_draft_version_id` | `uuid` | yes | — | FK to `agent_versions(id)`; the open draft, or null |
| `latest_stable_version_id` | `uuid` | yes | — | FK to `agent_versions(id)`; default for new sessions and the rollback target |
| `cloned_from_agent_version_id` | `uuid` | yes | — | Scalar, audit only; **never dereferenced at execution time** |
| `archived_at` | `timestamptz` | yes | — | |
| `archived_by_user_id` | `uuid` | yes | — | |
| `purge_requested_at` | `timestamptz` | yes | — | Internal "pending purge" marker; **not** a fourth lifecycle state |
| `purge_requested_by_user_id` | `uuid` | yes | — | |
| `metadata` | `jsonb` | no | `'{}'` | Presentation-only labels; section 6 |
| `version` | `integer` | no | `1` | Optimistic concurrency token |
| `created_at` | `timestamptz` | no | — | |
| `created_by_user_id` | `uuid` | no | — | |
| `updated_at` | `timestamptz` | no | — | |
| `updated_by_user_id` | `uuid` | no | — | |

**Primary key:** `(id)`.

**Foreign keys (same schema only):**

| Name | Columns | References | On delete |
|---|---|---|---|
| `fk_agents_current_draft_version` | `current_draft_version_id` | `agents.agent_versions(id)` | `ON DELETE RESTRICT` |
| `fk_agents_latest_stable_version` | `latest_stable_version_id` | `agents.agent_versions(id)` | `ON DELETE RESTRICT` |

Both FKs are **Proposed** as `DEFERRABLE INITIALLY DEFERRED`: the publish transaction writes the version row and repoints the agent inside one transaction, and a deferred check keeps statement order irrelevant while still refusing a committed dangling pointer.

**Check constraints:**

- `ck_agents_ownership_scope`: `(ownership_type = 'Platform' AND organization_id IS NULL) OR (ownership_type = 'Organization' AND organization_id IS NOT NULL)`. Platform ownership implies `organization_id` is null; organization ownership implies it is not.
- `ck_agents_status`: `status IN ('Active','Deactivated','Archived')`.
- `ck_agents_visibility`: `visibility IN ('Private','Organization','Public')`.
- `ck_agents_private_owner`: `visibility <> 'Private' OR owner_membership_id IS NOT NULL`. The deeper rule — that the membership is active **and belongs to this agent's organization** — is cross-module and stays application-enforced through the Organizations contract (domain invariant 5.1.3).
- `ck_agents_public_platform_only`: `visibility <> 'Public' OR ownership_type = 'Platform'` (**Proposed**, P-5). An organization-owned agent cannot be `Public` in V1.
- `ck_agents_archive_stamp`: `(status = 'Archived') = (archived_at IS NOT NULL)`.
- `ck_agents_purge_stamp`: `purge_requested_at IS NULL OR status = 'Archived'` — an agent is never marked for purge before it is archived.
- `ck_agents_code_shape`: `code ~ '^[a-z0-9]([a-z0-9._-]{1,78}[a-z0-9])?$'` — lower case by construction, so `lower(code)` in the unique index is a belt-and-braces guard rather than the only guard.
- `ck_agents_version`: `version >= 1`.

`ownership_type`, `organization_id`, `code` and `created_at` are immutable after insert. A `BEFORE UPDATE` trigger rejecting changes to the first two is **Proposed** (P-1).

**Unique indexes:**

| Index | Definition | Purpose |
|---|---|---|
| `ux_agents_code_platform` | `UNIQUE (lower(code)) WHERE ownership_type = 'Platform'` | Platform agent codes globally unique |
| `ux_agents_code_organization` | `UNIQUE (organization_id, lower(code)) WHERE ownership_type = 'Organization'` | Organization agent codes unique within the organization |
**Indexes (each named with the access pattern it supports):**

| Index | Definition | Access pattern it supports |
|---|---|---|
| `ix_agents_org_visibility_status` | `(organization_id, visibility, updated_at DESC) WHERE status <> 'Archived'` | CP-02 agent listing for one organization, newest first; the partial predicate keeps archived agents out of the index entirely |
| `ix_agents_platform_listing` | `(visibility, updated_at DESC) WHERE ownership_type = 'Platform' AND status = 'Active'` | Platform-agent catalogue for create-from-platform and default selection |
| `ix_agents_owner_membership` | `(organization_id, owner_membership_id) WHERE visibility = 'Private'` | "Agents I own" and the ownership-transfer conflict preview |
| `ix_agents_draft_pointer` | `(current_draft_version_id) WHERE current_draft_version_id IS NOT NULL` | Reverse lookup version to agent without scanning versions; also the cheap side of FK validation |
| `ix_agents_latest_stable_pointer` | `(latest_stable_version_id) WHERE latest_stable_version_id IS NOT NULL` | "Which agents currently execute this version" for deprecate/retire and rollback preview |
| `ix_agents_purge_queue` | `(purge_requested_at) WHERE purge_requested_at IS NOT NULL` | Purge job poll; proportional to pending purges, not to all agents |
### 4.2 `agents.agent_versions`

Version aggregate root. At most one open `Draft` per agent; published rows are content-immutable ([ADR-016](../../../architecture/adr/ADR-016-immutable-agent-versioning.md)).

| Column | Type | Null | Default | Notes |
|---|---|---|---|---|
| `id` | `uuid` | no | — | Primary key |
| `agent_id` | `uuid` | no | — | FK to `agents.agents(id)` |
| `organization_id` | `uuid` | yes | — | Denormalised copy of the agent's `organization_id` (null for platform agents); scalar, no FK |
| `status` | `varchar(20)` | no | `'Draft'` | `Draft`, `Published`, `Deprecated`, `Retired` |
| `version_number` | `integer` | yes | — | Null while `Draft`; allocated at publish as `max(version_number) + 1`; immutable afterwards |
| `content_hash` | `char(64)` | yes | — | SHA-256 hex over canonical version content; null until the draft is completely composed |
| `validated_content_hash` | `char(64)` | yes | — | Hash that passed validation; publishing requires equality with `content_hash` |
| `validation_report_id` | `uuid` | yes | — | FK to `agent_validation_reports(id)`; latest report |
| `content_revision` | `integer` | no | `0` | Optimistic token for draft edits (`409 draft_modified`) |
| `content_schema_version` | `integer` | no | `1` | Canonical-JSON schema version used to compute `content_hash` |
| `published_at` | `timestamptz` | yes | — | |
| `published_by_user_id` | `uuid` | yes | — | |
| `deprecated_at` | `timestamptz` | yes | — | |
| `deprecated_by_user_id` | `uuid` | yes | — | |
| `deprecation_reason` | `varchar(1000)` | yes | — | Mandatory when `deprecated_at` is set |
| `retired_at` | `timestamptz` | yes | — | |
| `retired_by_user_id` | `uuid` | yes | — | |
| `retirement_reason` | `varchar(1000)` | yes | — | Mandatory when `retired_at` is set |
| `created_at` | `timestamptz` | no | — | |
| `created_by_user_id` | `uuid` | no | — | |
| `updated_at` | `timestamptz` | no | — | Touched on status transitions and on draft edits |
| `updated_by_user_id` | `uuid` | no | — | |

There is deliberately **no `version` optimistic column** on this table (P-4). The two concurrency tokens that matter are `content_revision` (draft edits) and the parent `agents.agents.version` (publish and rollback), exactly as [versioning-and-publishing.md](../agents/versioning-and-publishing.md) section 6 fixes. A third token could only disagree with the two that are already authoritative.

**Primary key:** `(id)`.

**Foreign keys (same schema only):**

| Name | Columns | References | On delete |
|---|---|---|---|
| `fk_agent_versions_agent` | `agent_id` | `agents.agents(id)` | `ON DELETE RESTRICT` |
| `fk_agent_versions_validation_report` | `validation_report_id` | `agents.agent_validation_reports(id)` | `ON DELETE RESTRICT` |

`RESTRICT` is not a formality here: it means no `ON DELETE CASCADE` path in this schema reaches `agent_versions` from `agents`, so one mistaken `DELETE` cannot destroy every version of an agent and, with them, every execution's reproducibility (section 8.1).

**Check constraints:**

- `ck_agent_versions_status`: `status IN ('Draft','Published','Deprecated','Retired')`.
- `ck_agent_versions_draft_unnumbered`: `(status = 'Draft') = (version_number IS NULL)` — the draft carries no number, and no numbered version is ever a draft.
- `ck_agent_versions_number_positive`: `version_number IS NULL OR version_number >= 1`.
- `ck_agent_versions_published_stamp`: `status = 'Draft' OR (published_at IS NOT NULL AND published_by_user_id IS NOT NULL)`.
- `ck_agent_versions_deprecated_stamp`: `(deprecated_at IS NULL) = (status <> 'Deprecated')` and `deprecated_at IS NULL OR deprecation_reason IS NOT NULL`. A `Retired` version keeps its earlier deprecation stamp.
- `ck_agent_versions_retired_stamp`: `(retired_at IS NULL) = (status <> 'Retired')` and `retired_at IS NULL OR retirement_reason IS NOT NULL`.
- `ck_agent_versions_lifecycle_order`: `deprecated_at IS NULL OR deprecated_at >= published_at` and `retired_at IS NULL OR retired_at >= COALESCE(deprecated_at, published_at)`.
- `ck_agent_versions_hash_shape`: `content_hash IS NULL OR content_hash ~ '^[0-9a-f]{64}$'`, and the same for `validated_content_hash`. The canonicalisation algorithm itself is application code, because PostgreSQL cannot see it.
- `ck_agent_versions_published_hash`: `status = 'Draft' OR (content_hash IS NOT NULL AND validated_content_hash IS NOT NULL)` — a published version always carries a content hash, because every execution copies it at start.
- `ck_agent_versions_revision`: `content_revision >= 0`.

**Content immutability.** Content columns (`version_number`, `content_hash`, `content_schema_version`, `content_revision`, `organization_id`) are writable only while `status = 'Draft'`. A `BEFORE UPDATE` trigger enforcing that, and a deferred `CHECK (status = 'Draft' OR content_hash = validated_content_hash)` (P-3), are **Proposed**. Together they turn domain invariants 5.2.5 and 5.2.7 into database facts; today they are application checks ([versioning-and-publishing.md](../agents/versioning-and-publishing.md) section 10 lists the trigger as its own Proposed P1).

**Unique indexes:**

| Index | Definition | Purpose |
|---|---|---|
| `ux_agent_versions_number` | `UNIQUE (agent_id, version_number) WHERE version_number IS NOT NULL` | `(AgentId, VersionNumber)` unique; last line of defence for `409 publish_conflict` (SQLSTATE `23505` mapped to the typed conflict) |
| `ux_agent_versions_single_draft` | `UNIQUE (agent_id) WHERE status = 'Draft'` | At most one open draft per agent — the partial unique draft index |
| `ux_agent_versions_published_hash` — **not created** | Would be `UNIQUE (agent_id, content_hash) WHERE status <> 'Draft'` | **Proposed** (P-6) and deliberately absent: it would block two published versions with identical content, while ADR-016 leaves that question open with the proposal "warn, do not block". The duplicate-content response is the validation warning only. |

**Indexes:**

| Index | Definition | Access pattern it supports |
|---|---|---|
| `ix_agent_versions_agent_history` | `(agent_id, version_number DESC NULLS LAST) WHERE status <> 'Draft'` | Version history page at CP-02 and the publish-time `max(version_number)` allocation; the partial form keeps the draft row out of the max scan |
| `ix_agent_versions_agent_status` | `(agent_id, status)` | Deprecate/retire preconditions: "which versions of this agent are still `Published` or `Deprecated`" |
| `ix_agent_versions_purge_scan` | `(agent_id) WHERE status <> 'Draft'` | Purge job enumeration in deletion order |
| `ix_agent_versions_content_hash` | `(content_hash) WHERE content_hash IS NOT NULL` | Integrity re-hash sweep and duplicate-content warning; never on the execution hot path |
| `ix_agent_versions_org_listing` | `(organization_id, status) WHERE organization_id IS NOT NULL` | Cross-organization reference checks for tool, knowledge and model bindings at publish |
### 4.3 `agents.agent_version_instructions`

Layer-3 instruction content of a version. Layers 1 and 2 are **references**, never copies (domain model section 4.4).

| Column | Type | Null | Default | Notes |
|---|---|---|---|---|
| `id` | `uuid` | no | — | Primary key |
| `agent_version_id` | `uuid` | no | — | FK to `agent_versions(id)`, `ON DELETE CASCADE` |
| `layer` | `varchar(20)` | no | — | Only `Agent` (layer 3) in V1 |
| `text` | `text` | no | — | Instruction text with `{{placeholder}}` syntax |
| `text_hash` | `char(64)` | no | — | SHA-256 of `text`; contributes to `content_hash` |
| `variables` | `jsonb` | no | `'[]'` | Declared placeholders with type, enum and max length; section 6 |
| `policy_binding_ids` | `uuid[]` | yes | — | Layer-1/layer-2 Governance policy binding ids — **references only**, no text |
| `created_at` | `timestamptz` | no | — | |

**Primary key:** `(id)`.
**Unique:** `ux_agent_version_instructions_layer` — `UNIQUE (agent_version_id, layer)`, making "one row per layer per version" a database fact.
**Check:** `ck_agent_version_instructions_layer` — `layer = 'Agent'`; `ck_agent_version_instructions_size` — `octet_length(text) BETWEEN 1 AND 65536` (**Proposed** ceiling aligned with the prompt-management size rules); `ck_agent_version_instructions_hash` — `text_hash ~ '^[0-9a-f]{64}$'`.
**Foreign key:** `fk_agent_version_instructions_version` to `agent_versions(id)`, `ON DELETE CASCADE`. `CASCADE` is used for version children because a child has no independent meaning and its only deleter is the purge job, which owns the whole transaction.
**Index:** `ix_agent_version_instructions_version` — `(agent_version_id, layer)`. Access pattern: load a version's instruction content in one lookup when an execution resolves its pin and when CP-02 returns version detail. It is redundant with the unique index and exists so the read path has an explicitly named index (P-11 proposes dropping it if the planner never needs the narrower form).

### 4.4 `agents.agent_version_capabilities`

Declared capability codes. **Not permissions** — never joined, compared or mapped one-to-one to a permission code (vocabulary separation rule).

| Column | Type | Null | Default | Notes |
|---|---|---|---|---|
| `agent_version_id` | `uuid` | no | — | FK to `agent_versions(id)`, `ON DELETE CASCADE` |
| `capability_code` | `varchar(120)` | no | — | Stored **with** the `cap:` prefix |
| `catalog_version` | `integer` | no | — | Capability catalogue version the code was validated against |
| `created_at` | `timestamptz` | no | — | |

**Primary key:** `(agent_version_id, capability_code)` — exactly the key [capabilities-and-permissions.md](../agents/capabilities-and-permissions.md) section 9 fixes.
**Check:** `ck_agent_version_capabilities_prefix` — `capability_code ~ '^cap:[a-z][a-z0-9_]*(\.[a-z][a-z0-9_]*)+$'`. The prefix is part of the stored value, so a bare permission code stored here is a `CHECK` violation and not a review finding.
**Index:** `ix_agent_version_capabilities_code` — `(capability_code, agent_version_id)`. Access pattern: "which versions declare `cap:data.external.transmit`" for the operator capability report and for a catalogue-deprecation impact query. The primary key already serves the per-version read.
Catalogue membership for a given `catalog_version` is application-enforced: the capability catalogue is a release artefact, not a table in this schema.

### 4.5 `agents.agent_version_tool_bindings`

| Column | Type | Null | Default | Notes |
|---|---|---|---|---|
| `id` | `uuid` | no | — | Primary key |
| `agent_version_id` | `uuid` | no | — | FK to `agent_versions(id)`, `ON DELETE CASCADE` |
| `tool_definition_id` | `uuid` | no | — | Scalar reference to Tools; no FK |
| `tool_definition_version_id` | `uuid` | no | — | Scalar reference to the pinned Tools version; re-validated at publish, never trusted at invocation |
| `tool_display_name` | `varchar(200)` | no | — | Non-authoritative copy of Tools metadata for rendering only |
| `tool_definition_organization_id` | `uuid` | yes | — | Scalar copy used by the publish-time same-organization check |
| `side_effect_class` | `varchar(30)` | yes | — | Non-authoritative copy of Tools metadata; Tools remains authoritative at invocation |
| `created_at` | `timestamptz` | no | — | |

**Primary key:** `(id)`.
**Unique:** `ux_agent_version_tool_bindings` — `UNIQUE (agent_version_id, tool_definition_version_id)`. Binding the same tool twice adds nothing and creates two configuration paths for one capability.
**Check:** `ck_agent_version_tool_bindings_side_effect` — `side_effect_class IS NULL OR side_effect_class IN ('ReadOnly','IdempotentWrite','NonIdempotentWrite')`.
**Index:** `ix_agent_version_tool_bindings_tool` — `(tool_definition_version_id)`. Access pattern: the Tools module's "which agent versions pin this tool version" impact query, answered module-to-module through a Contracts query and never by cross-schema SQL.

### 4.6 `agents.agent_version_knowledge_bindings`

| Column | Type | Null | Default | Notes |
|---|---|---|---|---|
| `id` | `uuid` | no | — | Primary key |
| `agent_version_id` | `uuid` | no | — | FK to `agent_versions(id)`, `ON DELETE CASCADE` |
| `knowledge_source_id` | `uuid` | no | — | Scalar reference to Knowledge; no FK |
| `source_version_id` | `uuid` | yes | — | Null means "session-resolved latest at session start" |
| `knowledge_source_organization_id` | `uuid` | yes | — | Scalar copy for the publish-time same-organization check |
| `created_at` | `timestamptz` | no | — | |

**Primary key:** `(id)`.
**Unique:** `ux_agent_version_knowledge_bindings` — `UNIQUE NULLS NOT DISTINCT (agent_version_id, knowledge_source_id, source_version_id)` (**Proposed**, PostgreSQL 15+). Without `NULLS NOT DISTINCT` two `NULL` `source_version_id` values count as distinct, which would allow two "latest" bindings of the same source.
**Index:** `ix_agent_version_knowledge_bindings_source` — `(knowledge_source_id)`. Access pattern: the Knowledge source retirement impact query.

### 4.7 `agents.agent_version_model_bindings`

Exactly one reasoning binding per version ([model-binding.md](../agents/model-binding.md)). The embedding binding is a nullable column; the fallback chain is a separate table (4.8) so each rule is a constraint instead of a JSON convention.

| Column | Type | Null | Default | Notes |
|---|---|---|---|---|
| `agent_version_id` | `uuid` | no | — | FK to `agent_versions(id)`, `ON DELETE CASCADE` |
| `model_profile_id` | `uuid` | no | — | Scalar reference to Models |
| `model_profile_version_id` | `uuid` | no | — | Scalar reference; the pin copied onto every execution |
| `embedding_model_profile_version_id` | `uuid` | yes | — | Optional embedding binding |
| `required_model_capabilities` | `text[]` | no | `'{}'` | For example `tool_calling`, `structured_output`; a flat string list, so a typed array rather than JSONB |
| `local_only` | `boolean` | no | `false` | Constrains the whole fallback chain |
| `allow_unavailable_at_publish` | `boolean` | no | `false` | Opt-in that downgrades `model_binding.unresolved` to a warning |
| `created_at` | `timestamptz` | no | — | |

**Primary key:** `(agent_version_id)` — "exactly one reasoning binding" **is** the key.
**Check:** `ck_agent_version_model_bindings_capabilities` — `array_length(required_model_capabilities, 1) IS NULL OR array_length(required_model_capabilities, 1) <= 16`.
**Index:** `ix_agent_version_model_bindings_profile_version` — `(model_profile_version_id)`. Access pattern: Models' retirement impact query and the publish-time "profile version still exists" batch check.
### 4.8 `agents.agent_version_model_fallbacks` (**Proposed** table)

The fallback chain declared by [model-binding.md](../agents/model-binding.md) section 3, modelled as rows rather than as JSON inside the model binding (P-7).

| Column | Type | Null | Default | Notes |
|---|---|---|---|---|
| `agent_version_id` | `uuid` | no | — | FK to `agent_version_model_bindings(agent_version_id)`, `ON DELETE CASCADE` |
| `fallback_order` | `smallint` | no | — | 1-based position in the chain |
| `model_profile_version_id` | `uuid` | no | — | Scalar reference to Models |
| `must_be_local` | `boolean` | no | `false` | Satisfiability validated at publish |
| `created_at` | `timestamptz` | no | — | |

**Primary key:** `(agent_version_id, fallback_order)`.
**Unique:** `ux_agent_version_model_fallbacks_target` — `UNIQUE (agent_version_id, model_profile_version_id)`; a model listed twice in one chain is a configuration error, not a preference.
**Check:** `ck_agent_version_model_fallbacks_order` — `fallback_order BETWEEN 1 AND 8` (**Proposed** cap).
No further index: the chain is always read for a single `agent_version_id` in `fallback_order`, which the primary key order already serves.

### 4.9 `agents.agent_version_execution_policies`

The limits the version declares. They are a **request**: at execution start Orchestration clamps them to the strictest of version, organization and platform ([orchestration domain model](../orchestration/domain-model.md) section 5.3), and the clamped values — never these — are enforced at runtime.

| Column | Type | Null | Default | Notes |
|---|---|---|---|---|
| `agent_version_id` | `uuid` | no | — | FK to `agent_versions(id)`, `ON DELETE CASCADE` |
| `max_iterations` | `integer` | no | `12` | Default per [react-engine.md](../orchestration/react-engine.md) section 8 |
| `max_tool_calls` | `integer` | no | `24` | |
| `max_execution_seconds` | `integer` | no | `300` | Wall clock; the only limit whose breach yields `TimedOut` |
| `max_total_tokens` | `bigint` | no | `200000` | |
| `max_context_tokens` | `integer` | yes | — | Null means "derive from the model profile context window" |
| `max_estimated_cost` | `numeric(18,6)` | yes | — | Null means no cost cap |
| `cost_currency` | `char(3)` | yes | — | ISO 4217; required when a cost cap is set |
| `max_model_attempts` | `smallint` | no | `3` | |
| `max_repair_attempts` | `smallint` | no | `2` | |
| `max_repeated_tool_signature` | `smallint` | no | `5` | |
| `max_delegation_depth` | `smallint` | no | `2` | Schema ceiling 5, see the check below |
| `tool_require_approval` | `boolean` | no | `false` | Client options may tighten, never loosen |
| `created_at` | `timestamptz` | no | — | |

**Primary key:** `(agent_version_id)`.
**Check constraints** (the static half of "cannot exceed the platform maximum"):
- `ck_agent_version_execution_policies_positive`: `max_iterations >= 1 AND max_tool_calls >= 0 AND max_execution_seconds >= 1 AND max_total_tokens >= 1 AND max_model_attempts >= 1 AND max_repair_attempts >= 0`.
- `ck_agent_version_execution_policies_cost`: `(max_estimated_cost IS NULL) = (cost_currency IS NULL) AND (max_estimated_cost IS NULL OR max_estimated_cost > 0)`.
- `ck_agent_version_execution_policies_delegation_ceiling`: `max_delegation_depth BETWEEN 0 AND 5` — mirrors the hard depth ceiling of [multi-agent-coordination.md](../orchestration/multi-agent-coordination.md) section 3.4, so a version can never declare a deeper tree than the execution table permits.
- `ck_agent_version_execution_policies_thresholds`: `max_repeated_tool_signature BETWEEN 2 AND 20`.

The *platform* maxima are not in this schema. Comparing them is application-enforced at publish (validation code `policy_exceeds_platform_max`), because the maxima are a platform release artefact rather than agents-owned data.

### 4.10 `agents.agent_validation_reports`

Append-only. A report is never edited; the draft points at the latest one.

| Column | Type | Null | Default | Notes |
|---|---|---|---|---|
| `id` | `uuid` | no | — | Primary key |
| `agent_id` | `uuid` | no | — | FK to `agents.agents(id)`, `ON DELETE CASCADE` |
| `agent_version_id` | `uuid` | no | — | FK to `agent_versions(id)`, `ON DELETE CASCADE` |
| `content_revision` | `integer` | no | — | Draft revision the report applies to |
| `content_hash` | `char(64)` | no | — | Hash of the content that was validated |
| `status` | `varchar(30)` | no | — | `Passed`, `PassedWithWarnings`, `Failed`, `DependencyUnavailable` |
| `findings` | `jsonb` | no | `'[]'` | Array of `{code, severity, path, message, references}`; section 6 |
| `error_count` | `integer` | no | `0` | Derived at write so list views need no JSON scan |
| `warning_count` | `integer` | no | `0` | Same |
| `validator_version` | `varchar(40)` | no | — | Rule-set version; a rule change never retro-invalidates published versions |
| `validated_at` | `timestamptz` | no | — | |
| `validated_by_user_id` | `uuid` | no | — | |
| `decision_id` | `uuid` | yes | — | CP-15 decision reference when the attempt was a publish attempt |

**Primary key:** `(id)`.
**Check:** `ck_agent_validation_reports_status` (closed list above); `ck_agent_validation_reports_counts` — `error_count >= 0 AND warning_count >= 0`; `ck_agent_validation_reports_failed_has_error` — `status <> 'Failed' OR error_count > 0`.
**Indexes:**
- `ix_agent_validation_reports_version` — `(agent_version_id, validated_at DESC)`. Access pattern: "latest report for this draft" and the validation history of a version.
- `ix_agent_validation_reports_agent` — `(agent_id, validated_at DESC)`. Access pattern: purge enumeration by agent and the operator report of failing validations per agent.

### 4.11 `agents.agent_shares`

Collaboration **intent**. The authoritative grant is Governance's `ResourceGrant`; revoking that grant outside the share use case leaves a row that grants nothing (fail closed), and an hourly reconciler marks such rows revoked ([ownership-and-visibility.md](../agents/ownership-and-visibility.md) section 12.4, Proposed behaviour).

| Column | Type | Null | Default | Notes |
|---|---|---|---|---|
| `id` | `uuid` | no | — | Primary key |
| `agent_id` | `uuid` | no | — | FK to `agents.agents(id)`, `ON DELETE CASCADE` |
| `organization_id` | `uuid` | no | — | Always the agent's organization in V1 |
| `grantee_type` | `varchar(30)` | no | `'Membership'` | Only `Membership` in V1 |
| `grantee_membership_id` | `uuid` | no | — | Scalar reference to Organizations |
| `granted_permission_code` | `varchar(200)` | no | — | Bare permission code, one of `agent.read`, `agent.execute` (Proposed catalogue) |
| `governance_grant_id` | `uuid` | no | — | Scalar reference to Governance |
| `status` | `varchar(20)` | no | `'Active'` | `Active`, `Revoked` |
| `valid_from` | `timestamptz` | no | — | |
| `expires_at` | `timestamptz` | yes | — | |
| `revoked_at` | `timestamptz` | yes | — | |
| `revoked_by_user_id` | `uuid` | yes | — | |
| `revocation_reason` | `varchar(200)` | yes | — | For example `grant_revoked_externally` |
| `granted_by_user_id` | `uuid` | no | — | |
| `version` | `integer` | no | `1` | |
| `created_at` | `timestamptz` | no | — | |
| `created_by_user_id` | `uuid` | no | — | |
| `updated_at` | `timestamptz` | no | — | |
| `updated_by_user_id` | `uuid` | no | — | |

**Primary key:** `(id)`.
**Check:** `ck_agent_shares_status` (closed list); `ck_agent_shares_grantee_type` — `grantee_type = 'Membership'`; `ck_agent_shares_interval` — `expires_at IS NULL OR expires_at > valid_from`; `ck_agent_shares_revocation` — `(status = 'Revoked') = (revoked_at IS NOT NULL)`; `ck_agent_shares_permission` — `granted_permission_code IN ('agent.read','agent.execute')` (**Proposed** until the permission catalogue is released).
**Partial unique index:** `ux_agent_shares_active` — `UNIQUE (agent_id, grantee_type, grantee_membership_id, granted_permission_code) WHERE status = 'Active'`; one active intent per (agent, grantee, permission).
**Indexes:**
- `ix_agent_shares_governance_grant` — `(governance_grant_id)`. Access pattern: the drift reconciler matching a Governance revocation to the share row that references it.
- `ix_agent_shares_grantee` — `(organization_id, grantee_membership_id) WHERE status = 'Active'`. Access pattern: "shared with me", evaluated before any agent read so a denial is cheap.
## 5. Audit and outbox tables

### 5.1 `agents.agent_change_log`

Append-only audit projection of agent-level operations. It **never** stores instruction text.

| Column | Type | Null | Default | Notes |
|---|---|---|---|---|
| `id` | `uuid` | no | — | Primary key |
| `agent_id` | `uuid` | no | — | Scalar reference, **not** an FK: the log outlives the purge of its agent so the record of the purge survives (P-8) |
| `organization_id` | `uuid` | yes | — | |
| `operation` | `varchar(40)` | no | — | See the check below |
| `actor_user_id` | `uuid` | no | — | |
| `decision_id` | `uuid` | yes | — | CP-01 / CP-03 / CP-15 reference |
| `before_hash` | `char(64)` | yes | — | SHA-256 of the metadata JSON before |
| `after_hash` | `char(64)` | yes | — | SHA-256 of the metadata JSON after |
| `reason` | `varchar(1000)` | yes | — | |
| `correlation_id` | `varchar(64)` | no | — | |
| `occurred_at` | `timestamptz` | no | — | |

**Primary key:** `(id)`.
**Check:** `ck_agent_change_log_operation` — `operation IN ('create','metadata_changed','visibility_changed','activate','deactivate','transfer','share_created','share_revoked','archive','purge_requested','purge_completed','version_published','version_deprecated','version_retired','latest_stable_moved','draft_discarded')`; `ck_agent_change_log_hashes` — each hash is null or 64 lowercase hex characters.
**Indexes:**
- `ix_agent_change_log_agent` — `(agent_id, occurred_at DESC)`. Access pattern: the agent audit timeline at CP-02/CP-03.
- `ix_agent_change_log_org_time` — `(organization_id, occurred_at DESC)`. Access pattern: organization-scoped audit export for the Observability audit projection, and the retention sweep.
- `ix_agent_change_log_decision` — `(decision_id) WHERE decision_id IS NOT NULL`. Access pattern: "what changed because of this Governance decision" during incident review.

The audit log is an append-only table: the application roles hold `SELECT` and `INSERT` only on it, never `UPDATE` or `DELETE`, matching the governance schema's append-only rule.

### 5.2 `agents.outbox_messages`

The module-owned copy of the `Hoshiv.Outbox` shape, living in the `agents` schema so that an integration event is committed in the same transaction as the state change it announces (publish then `AgentVersionPublished`).

| Column | Type | Null | Default | Notes |
|---|---|---|---|---|
| `id` | `uuid` | no | — | Primary key |
| `event_type` | `varchar(160)` | no | — | For example `AgentVersionPublished`, `AgentLatestStableChanged` |
| `event_version` | `smallint` | no | `1` | Contract version of the payload |
| `aggregate_type` | `varchar(60)` | no | — | `Agent`, `AgentVersion`, `AgentShare` |
| `aggregate_id` | `uuid` | no | — | |
| `organization_id` | `uuid` | yes | — | Dispatch routing and consumer authorization |
| `payload` | `jsonb` | no | — | Integration-event body; section 6 |
| `correlation_id` | `varchar(64)` | no | — | |
| `status` | `varchar(20)` | no | `'Pending'` | `Pending`, `Dispatched`, `Failed` |
| `occurred_at` | `timestamptz` | no | — | |
| `available_at` | `timestamptz` | no | — | Earliest dispatch time after backoff |
| `attempt_count` | `integer` | no | `0` | |
| `last_error` | `varchar(1000)` | yes | — | |
| `processed_at` | `timestamptz` | yes | — | |

**Primary key:** `(id)`.
**Check:** `ck_outbox_messages_status` (closed list); `ck_outbox_messages_processed` — `(status = 'Dispatched') = (processed_at IS NOT NULL)`; `ck_outbox_messages_attempts` — `attempt_count >= 0`.
**Index:** `ix_outbox_messages_dispatch` — `(available_at) WHERE status = 'Pending'`. Access pattern: the dispatcher's `SELECT ... WHERE status = 'Pending' AND available_at <= now() ORDER BY available_at LIMIT n FOR UPDATE SKIP LOCKED`; the partial predicate keeps the index proportional to the backlog rather than to total history.
Consumers must be idempotent: at-least-once delivery is the contract, and `(event_type, aggregate_id, occurred_at)` is the natural deduplication key carried in the payload.

## 6. JSONB and array columns — justification, validation, and what is deliberately not in JSONB

| Column | Why JSONB (or an array) | Validated by the database | **Not** validated by the database |
|---|---|---|---|
| `agents.agents.metadata` | Free-form presentation labels whose key set changes with the UI, not with the domain | `jsonb`, non-null, `jsonb_typeof(metadata) = 'object'` | Allowed key names, value types, maximum nesting and size (application allow-list); keys that mirror a real column (`status`, `visibility`) are ignored and never read |
| `agents.agent_version_instructions.variables` | An ordered set of typed variable declarations that exists only as a unit with the instruction text and is never queried field-by-field | `jsonb_typeof(variables) = 'array'`, `jsonb_array_length(variables) <= 64` | Per-element shape, reserved names (`system`, `permissions` and similar), type/enum/max-length consistency with the text — all publish-time validation ([prompt-management.md](../agents/prompt-management.md) section 4.3) |
| `agents.agent_validation_reports.findings` | A variable-length list produced by a versioned validator; new rule packs add fields without a migration | `jsonb_typeof(findings) = 'array'`, `jsonb_array_length(findings) <= 500` | `code` vocabulary, `severity` domain, `path` grammar, message length — validator code and its `validator_version` |
| `agents.outbox_messages.payload` | Contract-versioned documents whose consumers evolve independently of this schema | `jsonb_typeof(payload) = 'object'` | The payload contract itself (`event_version` maps to a JSON Schema enforced by the serialiser) |
| `agents.agent_version_instructions.policy_binding_ids` (`uuid[]`) | Flat list of Governance binding ids; `@>` lookups, no per-element structure | Element type, nullability | That the ids exist in Governance — cross-module, checked at publish and at layer composition, never by this schema |
| `agents.agent_version_model_bindings.required_model_capabilities` (`text[]`) | Flat list of capability tokens | Element type, array length | That the bound profile version actually supports them — Models decides at publish and at routing |

**Fields deliberately kept out of JSONB.** Nothing authorization-relevant lives in a JSON document in this schema. `organization_id`, `ownership_type`, `visibility`, `status`, `owner_membership_id`, `grantee_membership_id`, `granted_permission_code`, `governance_grant_id`, `capability_code`, every model/tool/knowledge reference, and every budget limit are ordinary typed columns with checks and indexes. A PEP precondition and an index filter can be expressed over those columns; neither can be expressed reliably over a JSONB document — which is exactly why those values are not there.

**Consequence for readers.** Any code that answers "may this be executed, by whom, in which organization" must read columns, never `metadata` and never `findings`. The JSONB columns are presentation metadata, validation output and event envelopes only.
## 7. Index summary — every index and the query it exists for

No index exists "for a foreign key" alone. Collecting them in one place makes an unexplained index visible in review.

| Index | Query it serves |
|---|---|
| `ux_agents_code_platform`, `ux_agents_code_organization` | Create/rename conflict check, lookup by code |
| `ix_agents_org_visibility_status` | CP-02 agent listing by organization |
| `ix_agents_platform_listing` | Platform catalogue for create-from-platform and default selection |
| `ix_agents_owner_membership` | "Agents I own" filter |
| `ix_agents_draft_pointer`, `ix_agents_latest_stable_pointer` | Reverse lookup version to agents; cheap FK validation |
| `ix_agents_purge_queue` | Purge job queue poll |
| `ux_agent_versions_number` | Publish allocation and version-addressed read (CP-02 with `ResourceVersion`) |
| `ux_agent_versions_single_draft` | Open-draft lookup and the "one draft" invariant |
| `ix_agent_versions_agent_history` | Version history page (cursor on descending number) |
| `ix_agent_versions_agent_status` | Deprecate/retire preconditions |
| `ix_agent_versions_purge_scan` | Purge enumeration |
| `ix_agent_versions_content_hash` | Integrity sweep, duplicate-content warning |
| `ix_agent_versions_org_listing` | Cross-organization binding validation |
| `ix_agent_version_instructions_version` | Instruction load when resolving a pin |
| `ix_agent_version_capabilities_code` | Capability impact report |
| `ix_agent_version_tool_bindings_tool` | Tool-version retirement impact |
| `ix_agent_version_knowledge_bindings_source` | Knowledge-source retirement impact |
| `ix_agent_version_model_bindings_profile_version` | Model-profile retirement impact and publish-time availability batch check |
| `ix_agent_validation_reports_version`, `ix_agent_validation_reports_agent` | Latest report for a draft; failing-validation operator report |
| `ux_agent_shares_active` | Prevent duplicate active shares |
| `ix_agent_shares_governance_grant` | Drift reconciler |
| `ix_agent_shares_grantee` | "Shared with me" pre-check |
| `ix_agent_change_log_agent`, `ix_agent_change_log_org_time`, `ix_agent_change_log_decision` | Audit timeline, audit export, incident review |
| `ix_outbox_messages_dispatch` | Outbox dispatcher |

## 8. Retention and deletion

| Table | Retention | Deletion mechanism |
|---|---|---|
| `agents.agents` | Life of the organization (or of the platform); after `Archive` retained until an operator purges | **Soft delete** (`status = 'Archived'`), then **async purge**: the command sets `purge_requested_at` and returns `202`; a background job deletes children first and the `agents` row last, so an interrupted purge is resumable |
| `agents.agent_versions` and every version child | **Immutable version retention** — never deleted while any execution references the version | Purge job only, children first, after the reference check (8.1) |
| `agents.agent_validation_reports` | Follows its version | `CASCADE` with the version, or explicit delete by the purge job |
| `agents.agent_shares` | Retained after revocation as audit evidence | `CASCADE` with the agent at purge |
| `agents.agent_change_log` | **1 year** (baseline section 8) | Time-based purge job; outlives the agent it describes because it has no FK to `agents` |
| `agents.outbox_messages` | 7 days after `Dispatched` (**Proposed**) | Generic `Hoshiv.Outbox` pruning job |

### 8.1 Immutable version retention while executions reference a version

There is no FK from `orchestration.agent_executions` to `agents.agent_versions` ([ADR-0004](../../../architecture/adr/0004-database-and-module-ownership.md)). The protection is therefore **enforced in application code**, and this document fixes the exact sequence so it cannot be re-derived differently elsewhere:

1. `PurgeAgent` calls `IExecutionReferenceQuery.GetReferencesAsync` (Orchestration Contracts) **before** any delete.
2. Purge proceeds only when `LiveExecutionCount = 0` **and** `OldestLiveExecutionStartedAt` is older than the execution retention window (90 days default). Otherwise `409 execution_references_present`.
3. If the reference query is unavailable, the purge is refused with `503 reference_check_unavailable`; the archive already happened and nothing is deleted.
4. If references lie outside the requesting organization (a platform agent used elsewhere), purge requires a Platform Administrator action.
5. Execution rows that outlive a successfully purged version render as `agent_version_unavailable`; the `agent_content_hash` copied to the execution at start remains the integrity proof that the exact content ran.
6. No `ON DELETE CASCADE` path in this schema reaches `agent_versions` from `agents`. The only FK in that direction is `RESTRICT`, and the purge job deletes rows explicitly, in order, in a transaction it controls. A cascade here would turn one mistaken `DELETE` into the loss of every version of an agent, and with them the reproducibility of every execution that pinned one.

### 8.2 Soft delete and async purge sequence

```text
ArchiveAgent          -> status = 'Archived', archived_at, archived_by_user_id, version = version + 1
PurgeAgent (command)  -> IExecutionReferenceQuery: live executions in another organization? -> 403 (admin required)
                      -> live executions at all?                                     -> 409 execution_references_present
                      -> purge_requested_at, purge_requested_by_user_id, version = version + 1
                      -> 202 Accepted, AgentPurgeRequested integration event
Purge job (async)     -> one transaction per agent:
                           DELETE agent_version_instructions / _capabilities / _tool_bindings /
                                  _knowledge_bindings / _model_bindings / _model_fallbacks /
                                  _execution_policies
                           UPDATE agent_versions SET validation_report_id = NULL
                           DELETE agent_validation_reports
                           DELETE agent_versions
                           DELETE agent_shares
                           DELETE agents
                           INSERT agent_change_log ('purge_completed')   -- no FK, survives
                           INSERT outbox_messages (AgentPurged)          -- same transaction
```

The job is idempotent: every statement deletes rows that may already be gone, and the marker disappears with the row it marks.

### 8.3 What is never deleted

- A `Published` or `Deprecated` version that any execution pins, until that execution and its retention window are gone.
- `agent_change_log` rows before their one-year horizon, including `purge_completed` — the record of a purge is evidence that the purge happened.
- The `content_hash` of any version that ever executed: it is copied onto the execution row, so deleting it here does not destroy the proof.
## 9. Schema diagram

```mermaid
erDiagram
    agents ||--o{ agent_versions : has
    agents ||--o{ agent_shares : shared_as
    agents ||--o{ agent_change_log : audited_in
    agent_versions ||--|| agent_version_instructions : carries_instructions
    agent_versions ||--o{ agent_version_capabilities : declares
    agent_versions ||--o{ agent_version_tool_bindings : binds_tools
    agent_versions ||--o{ agent_version_knowledge_bindings : binds_knowledge
    agent_versions ||--|| agent_version_model_bindings : binds_model
    agent_version_model_bindings ||--o{ agent_version_model_fallbacks : falls_back_to
    agent_versions ||--|| agent_version_execution_policies : declares_limits
    agent_versions ||--o{ agent_validation_reports : validated_by
    agents {
        uuid id PK
        uuid organization_id
        varchar ownership_type
        varchar code
        varchar visibility
        uuid owner_membership_id
        varchar status
        uuid current_draft_version_id FK
        uuid latest_stable_version_id FK
        jsonb metadata
        integer version
        timestamptz purge_requested_at
    }
    agent_versions {
        uuid id PK
        uuid agent_id FK
        uuid organization_id
        varchar status
        integer version_number
        char content_hash
        char validated_content_hash
        uuid validation_report_id FK
        integer content_revision
        timestamptz published_at
        timestamptz retired_at
    }
    agent_version_instructions {
        uuid id PK
        uuid agent_version_id FK
        varchar layer
        char text_hash
        jsonb variables
    }
    agent_version_capabilities {
        uuid agent_version_id PK
        varchar capability_code PK
        integer catalog_version
    }
    agent_version_tool_bindings {
        uuid id PK
        uuid agent_version_id FK
        uuid tool_definition_id
        uuid tool_definition_version_id
        varchar side_effect_class
    }
    agent_version_knowledge_bindings {
        uuid id PK
        uuid agent_version_id FK
        uuid knowledge_source_id
        uuid source_version_id
    }
    agent_version_model_bindings {
        uuid agent_version_id PK
        uuid model_profile_id
        uuid model_profile_version_id
        uuid embedding_model_profile_version_id
        boolean local_only
        boolean allow_unavailable_at_publish
    }
    agent_version_model_fallbacks {
        uuid agent_version_id PK
        smallint fallback_order PK
        uuid model_profile_version_id
        boolean must_be_local
    }
    agent_version_execution_policies {
        uuid agent_version_id PK
        integer max_iterations
        integer max_tool_calls
        integer max_execution_seconds
        bigint max_total_tokens
        smallint max_delegation_depth
    }
    agent_validation_reports {
        uuid id PK
        uuid agent_version_id FK
        integer content_revision
        char content_hash
        varchar status
        jsonb findings
        varchar validator_version
    }
    agent_shares {
        uuid id PK
        uuid agent_id FK
        uuid grantee_membership_id
        varchar granted_permission_code
        uuid governance_grant_id
        varchar status
    }
    agent_change_log {
        uuid id PK
        uuid agent_id
        varchar operation
        uuid decision_id
        timestamptz occurred_at
    }
```

`outbox_messages` is omitted from the diagram: it is an infrastructure table with no domain relationship.

## 10. Tenant isolation

`organization_id` is present on every organization-scoped record (`agents`, `agent_versions`, `agent_shares`, `agent_change_log`, `outbox_messages`) and is **never trusted merely because it exists**.

- Scope consistency — a version's organization equals its agent's, a share's equals its agent's, every binding's organization matches — is enforced by application commands and by CP-01 / CP-02 / CP-03 / CP-15 authorization.
- Queries always carry an explicit `organization_id` predicate; no repository method reads `agents` without one.
- PostgreSQL Row-Level Security is **Proposed** as defence in depth only, and only if the connection/session context can be set and reset safely under pooling. RLS must never replace module-level authorization or the explicit predicate.
## 11. Aggregate and invariant mapping

Left-hand identifiers refer to [agents/domain-model.md](../agents/domain-model.md) section 5 (invariants) and [agents/versioning-and-publishing.md](../agents/versioning-and-publishing.md) section 10 (enforcement).

| Aggregate / invariant | Source | Enforced by |
|---|---|---|
| `Agent` root: identity, ownership, visibility, lifecycle | domain-model 4.2 | `agents` table |
| `OwnershipType = Platform` iff `OrganizationId IS NULL` (5.1.1) | domain-model 5.1 | `ck_agents_ownership_scope` |
| `OwnershipType` / `OrganizationId` immutable (5.1.2) | domain-model 5.1 | Application: no command exposes them as update fields; **Proposed** trigger P-1 |
| `Visibility = Private` implies `OwnerMembershipId IS NOT NULL` (5.1.3) | domain-model 5.1 | `ck_agents_private_owner`; the "active membership in this organization" half is application-enforced through Organizations |
| Platform agent never writable by an organization actor (5.1.4) | domain-model 5.1 | CP-03 / CP-15 authorization — not a schema rule, because the row is shared state and the authority is Governance's |
| `Code` unique per ownership scope, case-insensitive (5.4.15) | domain-model 5.4 | `ux_agents_code_platform`, `ux_agents_code_organization`, `ck_agents_code_shape` |
| At most one `Draft`, matched by `CurrentDraftVersionId` (5.2.10) | domain-model 5.2 | `ux_agent_versions_single_draft` and `fk_agents_current_draft_version`; the "pointer equals the draft row" half is application-enforced |
| `AgentVersion` root: content, hash, lifecycle | domain-model 4.2 | `agent_versions` and its children |
| Non-draft rows never change content (5.2.5) | domain-model 5.2 | Application check; **Proposed** trigger P-2 |
| `ContentHash` = SHA-256 of canonical JSON (5.2.6) | domain-model 5.2 | `content_hash`, `content_schema_version`, `ck_agent_versions_hash_shape`; canonicalisation is application code |
| Publishing requires `ContentHash = ValidatedContentHash` (5.2.7) | domain-model 5.2 | `ck_agent_versions_published_hash` (both present) plus the equality check inside the publish transaction; deferred `CHECK` P-3 would make the equality itself a database fact |
| `(AgentId, VersionNumber)` unique (5.2.8) | domain-model 5.2 | `ux_agent_versions_number` |
| `LatestStableVersionId` references a `Published` or `Deprecated` version of the same agent, never `Retired` (5.2.9) | domain-model 5.2 | `fk_agents_latest_stable_version` proves "a version exists"; same-agent and status are application-enforced in `PublishAgent` / `RollbackAgent`, because a `CHECK` cannot read another row's status |
| Every `Published` version has exactly one model binding and a positive token budget (5.3.11) | domain-model 5.3 | `agent_version_model_bindings` primary key `(agent_version_id)`; `ck_agent_version_execution_policies_positive`; publish-time check that both rows exist |
| Declared capabilities are inside the catalogue (5.3.13) | domain-model 5.3 | `ck_agent_version_capabilities_prefix` (shape); catalogue membership is application-enforced |
| Execution policy cannot exceed the platform maximum (5.3.14) | domain-model 5.3 | `ck_agent_version_execution_policies_*` for static bounds; platform introspection at publish is application-enforced |
| Duplicate `ContentHash` across versions allowed with a warning (5.4.16) | domain-model 5.4 | No blocking index — `ux_agent_versions_published_hash` is documented as **not created** (P-6) |
| `AgentShare` root, one active intent per grantee | domain-model 4.3 | `agent_shares` and `ux_agent_shares_active`; the Governance grant is the authority and is stored as a scalar id |
| `AgentValidationReport` append-only per attempt | versioning 5.3 | `agent_validation_reports` has no `updated_*` columns; only `agent_versions.validation_report_id` moves |
| Publish concurrency gives `409 publish_conflict` / `409 draft_modified` / `409 concurrency_conflict` | versioning 6 | `ux_agent_versions_number` (SQLSTATE `23505`), `content_revision`, `agents.version` |
| Rollback is a pointer move; no version row changes | versioning 8 | `agents.latest_stable_version_id` and `agents.version`; the `ck_agent_versions_*` stamps make any version status change require real lifecycle metadata |
| Version never deleted while referenced (orchestration I-15) | orchestration domain-model 7 | Application check through `IExecutionReferenceQuery`; `ON DELETE RESTRICT` wherever a same-schema reference exists; no cross-schema FK by design |
| Instruction layers 1 and 2 are references, not copies | domain-model 4.4 | `agent_version_instructions.policy_binding_ids` holds ids only; no text column can hold them |

## 12. Decisions taken without upstream text (all **Proposed**)

| Id | Decision | Rationale | Reversal cost |
|---|---|---|---|
| P-1 | `BEFORE UPDATE` trigger rejecting changes to `ownership_type` / `organization_id` | Domain invariant 5.1.2 currently rests on command discipline alone | Small |
| P-2 | `BEFORE UPDATE` trigger for version content immutability | Already Proposed as P1 in [versioning-and-publishing.md](../agents/versioning-and-publishing.md) section 10; this schema adopts it | Small |
| P-3 | Deferred `CHECK (status = 'Draft' OR content_hash = validated_content_hash)` | Turns invariant 5.2.7 into a database fact that a malformed transaction cannot bypass | Small |
| P-4 | No `version` integer on `agent_versions`; `content_revision` plus the parent `version` are the only tokens | Avoids a third token that can disagree with the two the domain documents fix | None once implemented |
| P-5 | `ck_agents_public_platform_only`: an organization-owned agent cannot be `Public` in V1 | Cross-organization sharing is deferred; `Public` on an organization agent would be its only path | Small (drop the check) |
| P-6 | `ux_agent_versions_published_hash` documented but **not created** while ADR-016's duplicate-hash question is open | Honours "warn, do not block" without hiding the option | Small (create the index) |
| P-7 | Fallback chain as `agent_version_model_fallbacks` rows instead of JSON inside the model binding | Makes the local-only rule and the "no duplicate target" rule database constraints | Small |
| P-8 | `agent_change_log.agent_id` has no FK, so the purge record survives the purge | An audit table that cascades would delete its own evidence | Small |
| P-9 | Instruction text stored as plain `text`; envelope encryption is **not** applied to it | Instruction text is Confidential at most by product rule and is protected by CP-02 plus the instruction-read permission; a second key-management surface for content that must be hash-verified buys little and costs a lot. Revisit if instruction text may ever carry Restricted content | Medium |
| P-10 | `policy_binding_ids` as `uuid[]` and `required_model_capabilities` as `text[]` | Flat lists with one element type; `@>` lookups and no per-element structure | None |
| P-11 | `ix_agent_version_instructions_version` is redundant with `ux_agent_version_instructions_layer`; drop it if the planner never needs the narrower form | Avoids an unexplained index; kept until an EXPLAIN shows it is needed | None (drop) |
| P-12 | Ordering of version children inside the canonical content document is fixed by the application, not by a stored ordinal column | Ordinal columns would need rewriting on every draft edit and would make the hash depend on row order | Small |

## 13. Related documents

- [Agents domain model](../agents/domain-model.md) — aggregates, invariants, lifecycle states
- [Versioning and publishing](../agents/versioning-and-publishing.md) — publish transaction, hashes, rollback
- [Prompt management](../agents/prompt-management.md) — instruction layers and template grammar
- [Capabilities and permissions](../agents/capabilities-and-permissions.md) — capability catalogue and the `cap:` rule
- [Model binding](../agents/model-binding.md) — binding contract and validation
- [Ownership and visibility](../agents/ownership-and-visibility.md) — archive, purge, reference check
- [Authorization checkpoints](../security/authorization-checkpoints.md) — CP-01, CP-02, CP-03, CP-15
- [Orchestration schema](orchestration-schema.md) — sibling schema and the executions that pin versions
- [Governance persistence schema](../../governance/persistence-schema.md) — conventions this document follows
- [Module boundaries](../../../architecture/module-boundaries.md), [ADR-0004](../../../architecture/adr/0004-database-and-module-ownership.md)
- [ADR-015](../../../architecture/adr/ADR-015-agent-ownership-and-visibility.md), [ADR-016](../../../architecture/adr/ADR-016-immutable-agent-versioning.md), [ADR-017](../../../architecture/adr/ADR-017-session-snapshot-semantics.md), [ADR-027](../../../architecture/adr/ADR-027-agent-capability-model.md)
