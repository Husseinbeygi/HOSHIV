# ADR-016: Immutable Agent Versioning with Monotonic Numbers and Content Hash

- Status: Proposed
- Related: [ADR-015](ADR-015-agent-ownership-and-visibility.md), [ADR-017](ADR-017-session-snapshot-semantics.md), [versioning-and-publishing](../../modules/agents-orchestration/agents/versioning-and-publishing.md), [agents-schema](../../modules/agents-orchestration/persistence/agents-schema.md)

## Context

An Agent Version is the unit of reproducibility for every execution. Orchestration pins executions to a version and must be able to reconstruct exactly what an agent was configured to do, years later. Existing Governance precedent ([ADR-012](../adr/ADR-012-policy-versioning.md)) already decided that published versions are immutable, drafts are editable, and rollback selects a prior version rather than mutating history. The Agent Version model should follow the same rule rather than invent a parallel one.

Two questions must be settled: how versions are identified and ordered, and what happens when an agent is edited while sessions are active.

## Decision

1. **Monotonic integer `VersionNumber` per Agent**, starting at 1, allocated at publish time. No semantic-version string, no date-based label. Ordering is `VersionNumber` only.
2. **`ContentHash`** is SHA-256 over a canonical JSON serialization of the version content (instructions, capability codes, tool bindings, knowledge bindings, model binding, execution policy), with keys sorted and no nulls. Two versions with equal content are still distinct versions but share a hash; the hash is used for duplicate detection, audit integrity and cache keys, never for identity.
3. **Draft version is mutable; published version is immutable.** Editing a published agent creates or reuses the single open draft. A second concurrent edit to the same draft is rejected by optimistic concurrency (`version` column).
4. **Publishing is a compare-and-transition** on the Agent row. `publish` verifies that the draft's content hash equals the hash that was validated, then inserts the version row with `VersionNumber = max + 1`, sets `LatestStableVersionId`, and clears `CurrentDraftVersionId` inside one transaction in the `agents` schema. Unique `(agent_id, version_number)` makes a concurrent double publish fail with 409 `publish_conflict`.
5. **Rollback is a pointer move.** `LatestStableVersionId` is set to an earlier published version. No version is modified.
6. **Deprecation and retirement are per version.** `Deprecated` versions stay executable and are hidden from new-session selection. `Retired` versions accept no new executions; in-flight executions continue under the policy recorded at execution start, and sessions pinned to a retired version must be migrated by the Conversations `SessionMigration` command or blocked.
7. **Active sessions are never silently moved.** A session keeps its `AgentVersionId` pin for its lifetime ([ADR-017](ADR-017-session-snapshot-semantics.md)).

## Alternatives

1. **Semantic version strings authored by users.** Rejected: introduces unbounded format validation, ambiguous ordering, and a second source of ordering truth.
2. **Mutable "draft pointer" published by flipping a flag on the same row.** Rejected: destroys the immutable record that executions depend on.
3. **Auto-upgrade sessions to the newest version on each turn.** Rejected: makes an execution's behavior depend on publish timing and defeats reproducibility.
4. **Content-addressed identity (version is its hash).** Rejected: two intentional identical contents must still be distinct auditable versions, and monotonic numbers are simpler for operators and for cursor pagination.

## Consequences

Positive:
- Reproducible executions; unambiguous ordering; cheap rollback.
- Consistent with the Governance policy-versioning precedent.

Negative:
- Storage grows monotonically per agent.
- Draft/publish is a two-step workflow the UI must make obvious.

## Security implications

- Immutability is a security property: a published version cannot be changed after authorization was granted for it.
- Content hash is recorded on every execution, so tampering with version content is detectable by re-hashing.
- Publishing requires `agent.publish` (proposed), distinct from `agent.update`.

## Operational implications

- Version rows are retained while any execution references them; retention follows execution retention.
- Backup and restore must include published versions and hashes.

## Open questions

- Whether a content-hash equality check should block publishing an identical version. Proposal: warn, do not block.
