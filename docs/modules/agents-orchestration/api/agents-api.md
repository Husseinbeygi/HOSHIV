# Agents REST API

Status: **Proposed**. Versioned REST API for the Agents module, `v1`. The Blazor UI does **not** consume these endpoints; it calls the same application use cases in-process (section 2.2).

This document specifies endpoints, DTO contracts, validation, authorization, idempotency, concurrency and errors for agent definitions and their immutable versions. Conventions shared by all three API documents are defined once in section 3 and cross-referenced from [orchestration-api.md](orchestration-api.md) and [conversations-api.md](conversations-api.md).

## 1. Scope and boundaries

| Concern | Owner | Provided here as |
|---|---|---|
| Agent identity, ownership, visibility, lifecycle | Agents | CRUD and lifecycle endpoints |
| Immutable version content, validation, publish | Agents | Draft, validate, publish, deprecate, retire endpoints |
| Share intent and lifecycle state | Agents | Share endpoints |
| Authorization decision | Governance | Enforced at CP-01, CP-02, CP-03, CP-15 |
| Execution of an agent | Orchestration | Not here: [orchestration-api.md](orchestration-api.md) |
| Permission codes, roles, policies, grants | Governance | Not here: [Governance contracts](../../governance/contracts.md) |

**Non-goals.** This API never executes an agent, never evaluates a policy, and never returns a permission decision beyond its own endpoints' outcomes. A successful `publish` is **not** a permission to execute ([versioning and publishing](../agents/versioning-and-publishing.md) section 5.4).

### 1.1 Fixed state sets

| Set | Values | Source |
|---|---|---|
| `AgentStatus` | `Active`, `Deactivated`, `Archived` | Baseline section 4, [ADR-015](../../../architecture/adr/ADR-015-agent-ownership-and-visibility.md) |
| `AgentVersionStatus` | `Draft`, `Published`, `Deprecated`, `Retired` | [ADR-016](../../../architecture/adr/ADR-016-immutable-agent-versioning.md) |
| `AgentVisibility` | `Private`, `Organization`, `Public` | [ADR-015](../../../architecture/adr/ADR-015-agent-ownership-and-visibility.md) |
| `AgentOwnershipType` | `Platform`, `Organization` | [ADR-015](../../../architecture/adr/ADR-015-agent-ownership-and-visibility.md) |
| `AgentValidationStatus` | `Passed`, `PassedWithWarnings`, `Failed`, `DependencyUnavailable` | [versioning and publishing](../agents/versioning-and-publishing.md) section 5.3 |

**Status set authority.** These four state sets are the single published contract for this module. Any internal-only state must collapse to one of these values before it is persisted or returned.

## 2. Resource model and identity

### 2.1 URL structure

```text
/api/v1/agents
/api/v1/agents/{agentId}
/api/v1/agents/{agentId}/draft
/api/v1/agents/{agentId}/draft/validate
/api/v1/agents/{agentId}/publish
/api/v1/agents/{agentId}/versions
/api/v1/agents/{agentId}/versions/{versionNumber}
/api/v1/agents/{agentId}/versions/{versionNumber}/deprecate
/api/v1/agents/{agentId}/versions/{versionNumber}/retire
/api/v1/agents/{agentId}/shares
/api/v1/agents/{agentId}/shares/{membershipId}
/api/v1/agents/{agentId}/clone
```

Versions are addressed by **`versionNumber`** in the path (monotonic integer, human-usable), while `agentVersionId` is the durable identifier in payloads. A `Retired` version remains addressable for history reads; it is never removed.

### 2.2 Why the Blazor UI does not call this API

The UI is a Blazor Web App with server interactivity ([ADR-0006](../../../architecture/adr/0006-blazor-ui.md)) in the same process as the Host. It resolves the application contracts in-process:

```csharp
namespace Hoshiv.Agents.Contracts;

public interface IAgentCommandService
{
    Task<AgentDto> CreateAsync(CreateAgentCommand command, CancellationToken ct);
    Task<DraftDto> UpdateDraftAsync(UpdateDraftCommand command, CancellationToken ct);
    Task<ValidationReportDto> ValidateDraftAsync(ValidateDraftCommand command, CancellationToken ct);
    Task<PublishedVersionDto> PublishAsync(PublishVersionCommand command, CancellationToken ct);
    Task DeprecateAsync(DeprecateVersionCommand command, CancellationToken ct);
    Task RetireAsync(RetireVersionCommand command, CancellationToken ct);
    Task<AgentDto> CloneAsync(CloneAgentCommand command, CancellationToken ct);
    Task<ShareDto> ShareAsync(ShareAgentCommand command, CancellationToken ct);
    Task RevokeShareAsync(RevokeShareCommand command, CancellationToken ct);
}

public interface IAgentQueryService
{
    Task<AgentDto?> GetAsync(Guid agentId, CancellationToken ct);
    Task<CursorPage<AgentSummaryDto>> ListAsync(ListAgentsQuery query, CancellationToken ct);
    Task<CursorPage<AgentVersionDto>> GetVersionHistoryAsync(Guid agentId, CursorQuery query, CancellationToken ct);
}
```

Rationale: a second HTTP hop per keystroke and per Blazor circuit cycle would add latency, duplicate the authorization checks, and create two divergent error models. The constraints in section 3 are therefore **application-layer invariants**, not merely HTTP middleware: the REST surface and the UI share one implementation of validation, conflict detection and checkpoint enforcement.

```mermaid
flowchart LR
    B["Browser client"] -->|"HTTPS, JSON"| API["REST API v1"]
    UI["Blazor server components"] -->|"in-process call"| APP["Agents application use cases"]
    API -->|"maps to command"| APP
    APP --> PEP["Checkpoint PEP, CP-01 or CP-02 or CP-03 or CP-15"]
    PEP --> PDP["Governance IAuthorizationService"]
    PDP --> DEC["Allow or Deny"]
```

### 2.3 Organization resolution

The organization is **never** taken from the request body or query string. The Host resolves it from the authenticated principal's validated membership ([security architecture](../../../security/security-architecture.md) section 2). An agent in another organization is reported as absent (404), never as forbidden (403), to prevent existence probing ([ownership and visibility](../agents/ownership-and-visibility.md) section 7).

## 3. API conventions (shared by all three API documents)

### 3.1 Error model: RFC 9457 `application/problem+json`

All errors use [RFC 9457](https://www.rfc-editor.org/rfc/rfc9457) Problem Details with fixed extension members.

```json
{
  "type": "https://hoshiv.io/problems/permission-denied",
  "title": "Permission denied",
  "status": 403,
  "detail": "The caller is not authorized to update this agent.",
  "instance": "/api/v1/agents/8f2c.../draft",
  "code": "authorization_denied",
  "correlationId": "6a1f5c1e-6c0e-4d4e-a8a9-2f0f0d5a2c11",
  "decisionId": "0d9f3b1a-4c8e-4f0a-9d7e-1b2c3d4e5f60",
  "reasonCode": "permission_absent"
}
```

| Member | Presence | Meaning |
|---|---|---|
| `type` | Always | Stable URI identifying the problem class |
| `title` | Always | Short human-readable summary |
| `status` | Always | Duplicated HTTP status for clients that lose the envelope |
| `detail` | Usually | Human-readable, non-sensitive explanation |
| `instance` | Always | Request path |
| `code` | Always | Stable machine-readable code, lower_snake_case (section 3.6) |
| `correlationId` | Always | Correlates with logs and traces |
| `decisionId` | Denials only | Governance `AuthorizationDecision.DecisionId` |
| `reasonCode` | Denials only | Governance `AuthorizationDecision.ReasonCode`, never policy internals |
| `errors` | 400/422 only | Array of `{ "path": string, "code": string, "message": string }` |

Rules: `detail` never contains policy expressions, attribute values, secrets, or another subject's data. `decisionId` is returned for denials so a user can raise an audit query; it is not returned for 404 existence concealment.

### 3.2 Status code semantics

| Code | Used for |
|---|---|
| 200 | Successful read or mutation returning a body |
| 201 | Resource created; `Location` header present |
| 202 | Accepted for asynchronous processing (cancel request) |
| 204 | Success without a body (revoke share) |
| 400 | Malformed request, invalid filter value, missing required header |
| 401 | No or invalid credential |
| 403 | Authorized caller shape but the PDP denied; or a publicly stated immutability policy |
| 404 | Not found **or** concealed from this caller |
| 409 | State conflict: concurrency, draft not open, turn in progress, duplicate resource |
| 412 | `If-Match` precondition failed |
| 422 | Semantically invalid request that passes syntax (validation failure, unsupported combination) |
| 429 | Rate limit (Host middleware) |
| 503 | A required dependency is unavailable (fail closed) |

### 3.3 Cursor pagination

All collection endpoints use opaque cursor pagination.

```text
GET /api/v1/agents?limit=25&cursor=eyJrIjoiMjAyNi0xMi0wMVQxOTowMDowMFoiLCJpIjoiOGYyYyJ9&status=Active&visibility=Organization&sort=name
```

| Parameter | Rules |
|---|---|
| `limit` | Integer 1..100, default 25. Values outside the range are 400 `invalid_limit` |
| `cursor` | Opaque, base64url of `{ sort key, tiebreaker id }`. Invalid or foreign-shaped cursor is 400 `invalid_cursor` |
| `sort` | `name`, `createdAt`, `updatedAt`; default `name` and stable tiebreak on `agentId` |
| `status`, `visibility`, `ownershipType` | Optional filters over the fixed state sets; an unknown value is 400 `invalid_filter` |

```csharp
public sealed record CursorPage<T>(
    IReadOnlyList<T> Items,
    string? NextCursor,      // null when the last page is reached
    bool HasMore,
    int Limit);

public sealed record CursorQuery(int Limit = 25, string? Cursor = null);
```

Rules: cursors are **subset-stable** — inserts and deletes between pages must not duplicate or skip items relative to the sort key. Cursors are opaque and never encode SQL, filters, or identifiers of other organizations. A cursor is bound to the caller's organization and filter shape; reusing it with a different filter is 400 `cursor_scope_mismatch`. There is no total count in the body (it would require a second scan); UI count displays use a separate cheap aggregate endpoint if needed.

### 3.4 Idempotency

`Idempotency-Key` is **required** on the endpoints the baseline mandates (`POST /executions`, `POST /sessions/{id}/messages`) and is **supported** on all `POST` mutating endpoints in this API.

| Aspect | Rule |
|---|---|
| Format | Client-generated opaque string, 16..128 characters, `[A-Za-z0-9_-]`; otherwise 400 `invalid_idempotency_key` |
| Scope | `(subject, route template, key)`; never global ([threat model](../security/threat-model.md) T-8) |
| Retention | 24 h, then the record is purged; a retry after that creates a new effect |
| Replay | Same key, same request hash: returns the **original status and body**, with header `Idempotent-Replay: true` |
| Conflict | Same key, **different** request hash: 422 `idempotency_key_reuse` |
| In-flight | Same key while the first request is executing: 409 `idempotency_in_progress` with `Retry-After: 1` |
| Failed first attempt | A 4xx/5xx is stored too; the retry replays it, so a transient 503 is not silently retried into a duplicate |

Idempotency is **not** a substitute for optimistic concurrency or for the unique constraints in the domain (single open draft, unique version number): those remain the authoritative conflict controls.

### 3.5 Optimistic concurrency

Mutating requests carry the resource's current `version` (integer, from the last read) either as `If-Match: "17"` or as `expectedVersion` in the body; providing both with different values is 400 `concurrency_header_conflict`.

| Outcome | Response |
|---|---|
| Match | Mutation proceeds; response returns the new `version` |
| Mismatch | 409 `concurrency_conflict` with `currentVersion` in the problem body |
| Missing | 400 `version_required` for state-changing operations |

Rules: the version is compared and incremented in the same transaction as the write. A conflict is never resolved automatically by retry inside the server; the client re-reads and re-submits (agent configuration is user-authored, so a blind retry could overwrite a concurrent edit). `ETag` is the quoted version string on all single-resource reads.

### 3.6 Error codes used by this API

| Code | Status | Meaning |
|---|---|---|
| `unauthenticated` | 401 | No valid credential |
| `membership_inactive` | 403 | Membership is not active |
| `authorization_denied` | 403 | PDP Deny on a resource the caller may know about |
| `platform_agent_immutable` | 403 | Organization actor attempted to modify a platform-owned agent |
| `agent_not_found` | 404 | Absent, or concealed (cross-organization) |
| `version_not_found` | 404 | No such `versionNumber` |
| `concurrency_conflict` | 409 | `expectedVersion` mismatch |
| `draft_not_open` | 409 | No open draft, or the draft is no longer current |
| `content_hash_mismatch` | 409 | Draft content changed after validation |
| `publish_conflict` | 409 | Concurrent publish lost the version-number race |
| `agent_code_conflict` | 409 | `(organizationId, code)` already exists |
| `share_exists` | 409 | An active share for that membership already exists |
| `validation_required` | 422 | Publishing a draft whose content changed since the last passing validation |
| `validation_failed` | 422 | The draft has validation errors; body lists findings |
| `validation_dependency_unavailable` | 422 | Tools, Knowledge or Models unavailable during validation |
| `unsupported_ownership_type` | 422 | `ownerType=User` requested (deferred in V1) |
| `invalid_visibility` | 422 | Combination not permitted (e.g. Platform + Organization) |
| `public_visibility_not_supported` | 422 | Organization-owned `Public` agent (deferred) |
| `unshareable_permission` | 422 | A permission outside `{agent.read, agent.execute}` in a share |
| `validation_errors` | 422 | Request-body field errors (`errors` array) |
| `governance_unavailable` | 503 | Fail closed: PDP unreachable |

## 4. Authorization model for this API

Every endpoint names its checkpoint in the [checkpoint register](../security/authorization-checkpoints.md). The permission codes are **Proposed** until registered in the platform catalog ([ADR-014](../../../architecture/adr/ADR-014-permission-catalog.md)).

| Operation | Checkpoint | Permission code | Resource reference supplied |
|---|---|---|---|
| Create / clone | CP-01 | `agent.create` | `(Organization, organizationId)`; clone also supplies the source `Agent` |
| Read / list / history | CP-02 | `agent.read` | `(Agent, agentId, orgId, version)` + `Visibility` attribute |
| Update draft / visibility / share / archive | CP-03 | `agent.update`, `agent.share`, `agent.delete` | `(Agent, agentId, orgId, version)` |
| Validate draft | CP-03 | `agent.update` | `(Agent, agentId, orgId)` |
| Publish / deprecate / retire / rollback | CP-15 | `agent.publish` | `(AgentVersion, agentVersionId, orgId)` |

**Invariant A-1.** `Visibility` is an **attribute** supplied to the PDP, never an authorization decision taken by this module. The module does not filter by visibility in SQL; it relies on the PDP outcome.

**Invariant A-2.** A platform-owned agent is rejected for organization-scope mutation by the module *before* the PDP call (defence in depth) and denied by the PDP (authoritative), returning 403 `platform_agent_immutable`.

**Invariant A-3.** Cross-organization reads and writes return 404 `agent_not_found`, identical to a random identifier, and never disclose that the resource exists.

## 5. Endpoints

All request and response bodies are `application/json`. Timestamps are RFC 3339 UTC. Identifiers are UUID v7-shaped strings.

### 5.1 Create agent — `POST /api/v1/agents`

```csharp
public sealed record CreateAgentRequest(
    string Code,
    string Name,
    string? Description,
    AgentOwnershipType OwnerType,      // Organization in V1
    AgentVisibility Visibility,
    string? OwnerMembershipId,         // required when Visibility = Private
    string? IdempotencyKey);           // header preferred

public sealed record AgentDto(
    Guid AgentId,
    Guid OrganizationId,
    AgentOwnershipType OwnerType,
    string Code,
    string Name,
    string? Description,
    AgentVisibility Visibility,
    AgentStatus Status,
    Guid CreatedByUserId,
    Guid? OwnerMembershipId,
    Guid? CurrentDraftVersionId,
    Guid? LatestStableVersionId,
    int Version,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt);
```

**Validation.**

| Field | Rule | Error code |
|---|---|---|
| `code` | 2..64 chars, `^[a-z][a-z0-9_-]*$`, unique per organization | `validation_errors`, or 409 `agent_code_conflict` |
| `name` | 1..200 chars, non-blank, trimmed | `validation_errors` |
| `description` | ≤ 2000 chars | `validation_errors` |
| `ownerType` | Must be `Organization`; `User` is deferred; `Platform` requires platform administration | 422 `unsupported_ownership_type` |
| `visibility` | `Private` requires `ownerMembershipId` naming an active membership of the same organization; `Public` is rejected in V1 | 422 `invalid_visibility` / `public_visibility_not_supported` |
| `ownerMembershipId` | Must equal the caller's membership unless the caller holds `agent.create` for the organization | 422 `validation_errors` |

**Authorization:** CP-01, `agent.create`.
**Idempotency:** supported; a replay returns the original `AgentDto` with 201 and `Idempotent-Replay: true`.
**Concurrency:** not applicable (create has no prior version).
**Responses:** `201` with `Location: /api/v1/agents/{agentId}` and `ETag`; `400`; `401`; `403` `authorization_denied`; `409` `agent_code_conflict`; `422`; `503` `governance_unavailable`.

### 5.2 Get agent — `GET /api/v1/agents/{agentId}`

```csharp
public sealed record AgentDetailDto(
    AgentDto Agent,
    DraftSummaryDto? OpenDraft,
    AgentVersionSummaryDto? LatestStable,
    IReadOnlyList<string> EffectiveCapabilities,   // cap:-prefixed
    bool CanExecute);                              // advisory only, never authoritative
```

**Authorization:** CP-02, `agent.read`, with the agent's `Visibility` supplied as an attribute.
**Idempotency:** not applicable (safe, idempotent by definition).
**Concurrency:** response carries `ETag` of `Agent.Version`.
**Responses:** `200`; `401`; `403` (may know of the resource); `404` `agent_not_found` (absent or concealed); `503`.

**Rule.** `CanExecute` is a *convenience hint* evaluated for the calling user against the latest stable version; it is not a permission and must never be used to bypass the execution endpoint's own CP-04 check.

### 5.3 List agents — `GET /api/v1/agents`

Filters: `status`, `visibility`, `ownershipType`, `code`, `q` (name/description prefix), `sort`, `limit`, `cursor`.

```csharp
public sealed record AgentSummaryDto(
    Guid AgentId,
    string Code,
    string Name,
    AgentVisibility Visibility,
    AgentStatus Status,
    AgentOwnershipType OwnerType,
    int? LatestStableVersionNumber,
    DateTimeOffset UpdatedAt);
```

**Authorization:** CP-02 per item is expensive; the endpoint authorizes the **listing query** once (`agent.read` on the organization scope) and then must exclude items the PDP would deny. **Proposed** refinement: a single PDP evaluation per page is acceptable only because `agent.read` at organization scope plus visibility attributes are the sole predicates; if a future policy binds per-agent conditions, per-item evaluation becomes mandatory.
**Idempotency:** not applicable.
**Responses:** `200` with `CursorPage<AgentSummaryDto>`; `400` `invalid_filter`/`invalid_limit`/`invalid_cursor`; `401`; `403`; `503`.

**Rule.** A page never contains an item the caller cannot read; an empty page is returned rather than a partial page with holes.

### 5.4 Update draft — `PUT /api/v1/agents/{agentId}/draft`

Draft editing is a full replacement of the draft's content children, atomically, preserving the draft's `ContentRevision`.

```csharp
public sealed record UpdateDraftRequest(
    int ExpectedVersion,                       // Agent.Version guard
    AgentDraftContent Content);

public sealed record AgentDraftContent(
    IReadOnlyList<InstructionLayerDto> InstructionLayers,
    IReadOnlyList<string> DeclaredCapabilities,      // cap:-prefixed codes
    IReadOnlyList<ToolBindingDto> ToolBindings,
    IReadOnlyList<KnowledgeBindingDto> KnowledgeBindings,
    IReadOnlyList<DelegationBindingDto> DelegationBindings,
    ModelBindingDto ModelBinding,
    ExecutionPolicyDto ExecutionPolicy);

public sealed record InstructionLayerDto(string LayerCode, string? Content, string? PolicyBindingRef);
public sealed record ToolBindingDto(Guid ToolDefinitionVersionId, bool RequiresApproval);
public sealed record KnowledgeBindingDto(Guid KnowledgeSourceId, bool Required);
public sealed record DelegationBindingDto(Guid TargetAgentId);
public sealed record ModelBindingDto(Guid ModelProfileVersionId, Guid? EmbeddingModelProfileVersionId, IReadOnlyList<Guid> FallbackChain);
public sealed record ExecutionPolicyDto(int? MaxIterations, int? MaxToolCalls, int? MaxExecutionSeconds, int? MaxTotalTokens, decimal? MaxEstimatedCost);

public sealed record DraftDto(
    Guid AgentVersionId,
    Guid AgentId,
    int ContentRevision,          // optimistic guard for draft content
    string ContentHash,
    bool Validated,               // ContentHash == ValidatedContentHash
    DateTimeOffset UpdatedAt);
```

**Validation.**

| Rule | Error |
|---|---|
| `contentRevision` mismatch | 409 `concurrency_conflict` |
| Instruction layer text exceeds the platform maximum | 422 `validation_errors` |
| Capability code not in the platform capability catalogue, or missing the `cap:` prefix | 422 `validation_errors` |
| A `ToolBinding` without `cap:tool.invoke`, or `cap:tool.invoke` without a binding | 422 `validation_errors` |
| A binding referencing a resource owned by another organization | 422 `validation_errors` (`cross_organization_reference`) |
| `ExecutionPolicy` ceiling above the platform maximum | 422 `validation_errors` |
| `ModelProfileVersionId` unknown or unavailable to this organization | 422 `validation_errors` |

A successful update **clears** `ValidatedContentHash`; the draft is then `Validated = false` and cannot be published until re-validated.

**Authorization:** CP-03, `agent.update`.
**Idempotency:** supported. A replayed identical body returns the same `DraftDto`.
**Concurrency:** `ExpectedVersion` on the Agent plus `ContentRevision` on the draft; both are compared in the same transaction.
**Responses:** `200`; `400`; `401`; `403`; `404`; `409` (`concurrency_conflict`, `draft_not_open`); `422`; `503`.

**Rule.** If no draft exists, the operation fails with 409 `draft_not_open`; a draft is opened implicitly only by the first update after a publish through the explicit `POST /agents/{id}/draft` form documented in [versioning and publishing](../agents/versioning-and-publishing.md) section 3.

### 5.5 Validate draft — `POST /api/v1/agents/{agentId}/draft/validate`

```csharp
public sealed record ValidateDraftRequest(
    int ContentRevision,
    string? ExpectedContentHash);   // optional: validate only if content is still what the client saw

public sealed record ValidationFindingDto(
    string Code,
    ValidationSeverity Severity,     // Error, Warning
    string Path,                     // JSON path inside AgentDraftContent
    string Message,
    IReadOnlyList<string>? References);

public sealed record ValidationReportDto(
    Guid ValidationReportId,
    Guid AgentVersionId,
    int ContentRevision,
    string ContentHash,
    AgentValidationStatus Status,
    IReadOnlyList<ValidationFindingDto> Findings,
    string ValidatorVersion,
    DateTimeOffset ValidatedAt);

public enum ValidationSeverity { Error, Warning }
```

**Validation:** `contentRevision` must match the open draft, else 409 `concurrency_conflict`. `ExpectedContentHash`, when supplied and different, is 409 `content_hash_mismatch`.
**Authorization:** CP-03, `agent.update`.
**Idempotency:** supported; validation is a pure function of content and rule set, so a replay may be served from the stored report for the same `(contentRevision, ValidatedContentHash, validatorVersion)`.
**Concurrency:** none beyond the revision guard.
**Responses:** `200` with the report (including `Failed` and `DependencyUnavailable` — **validation outcome is not an HTTP error**, because the report is the useful result); `409`; `401`; `403`; `404`; `422` only for malformed requests.

**Rule.** Reports are append-only. `DependencyUnavailable` must never be cached as passed; a retry re-runs validation.

### 5.6 Publish version — `POST /api/v1/agents/{agentId}/publish`

```csharp
public sealed record PublishRequest(
    int ExpectedVersion,             // Agent.Version
    string ExpectedContentHash);     // the hash the caller believes is being published

public sealed record PublishedVersionDto(
    Guid AgentId,
    Guid AgentVersionId,
    int VersionNumber,
    string ContentHash,
    AgentVersionStatus Status,
    Guid PublishedByUserId,
    DateTimeOffset PublishedAt,
    Guid AgentLatestStableVersionId);
```

**Preconditions (all inside one transaction).**

| Precondition | Failure |
|---|---|
| `Agent.Version` equals `ExpectedVersion` | 409 `concurrency_conflict` |
| An open draft exists and is current | 409 `draft_not_open` |
| `ExpectedContentHash` equals the draft's current hash | 409 `content_hash_mismatch` |
| Draft hash equals `ValidatedContentHash` | 422 `validation_required` |
| Latest validation report status is `Passed` or `PassedWithWarnings` | 422 `validation_failed` with findings |
| Latest report is `DependencyUnavailable` | 422 `validation_dependency_unavailable` |
| Agent status is `Active` or `Deactivated` | 409 `agent_not_publishable` |
| `(agent_id, version_number)` free | 409 `publish_conflict` |

**Authorization:** CP-15, `agent.publish`.
**Idempotency:** supported and **required in practice** — a replay after a crash returns the same `PublishedVersionDto`; without a key a retry receives 409 `draft_not_open` plus current agent state ([versioning and publishing](../agents/versioning-and-publishing.md) section 13).
**Concurrency:** `SELECT ... FOR UPDATE` on the Agent row; the unique index `(agent_id, version_number)` is the final guard.
**Responses:** `201` with `Location` of the version and `ETag`; `400`; `401`; `403`; `404`; `409`; `422`; `503`.

**Rule.** Publishing never executes the agent and never grants execution rights.

### 5.7 Deprecate version — `POST /api/v1/agents/{agentId}/versions/{versionNumber}/deprecate`

```csharp
public sealed record DeprecateVersionRequest(string Reason, Guid? ReplacementVersionId);

public sealed record AgentVersionDto(
    Guid AgentVersionId,
    Guid AgentId,
    int VersionNumber,
    AgentVersionStatus Status,
    string ContentHash,
    Guid? PublishedByUserId,
    DateTimeOffset? PublishedAt,
    DateTimeOffset? DeprecatedAt,
    string? DeprecationReason,
    DateTimeOffset? RetiredAt,
    string? RetirementReason,
    Guid? ReplacementAgentVersionId);
```

**Validation:** `Reason` 1..500 chars. Source status must be `Published`; otherwise 409 `invalid_version_transition`. `ReplacementVersionId`, when present, must be a `Published` version of the same agent.
**Authorization:** CP-15, `agent.publish`.
**Idempotency:** supported; a repeat on an already `Deprecated` version is 409 `invalid_version_transition` (not a silent success), so a mistaken double-click is visible.
**Concurrency:** version row guarded by its own `version`.
**Responses:** `200` with `AgentVersionDto`; `400`; `401`; `403`; `404` `version_not_found`; `409`; `422`; `503`.

**Effect.** A deprecated version remains executable; it is hidden from new-session selection and pinned sessions receive a warning.

### 5.8 Retire version — `POST /api/v1/agents/{agentId}/versions/{versionNumber}/retire`

```csharp
public sealed record RetireVersionRequest(string Reason, Guid? ReplacementVersionId);
```

**Validation:** `Reason` 1..500 chars mandatory. Source status `Published` or `Deprecated`, else 409 `invalid_version_transition`.
**Authorization:** CP-15, `agent.publish`.
**Idempotency:** supported; repeat is 409 `invalid_version_transition`.
**Concurrency:** version `version` guard.
**Responses:** `200`; `400`; `401`; `403`; `404`; `409`; `422`; `503`.

**Effect.** No **new** execution may start on a retired version; in-flight executions continue; sessions pinned to it must migrate or be blocked ([ADR-017](../../../architecture/adr/ADR-017-session-snapshot-semantics.md)).

### 5.9 Version history — `GET /api/v1/agents/{agentId}/versions`

Query: `limit`, `cursor`, `status` (`Draft`| `Published`| `Deprecated`| `Retired`), `includeContent` (boolean, default `false`).

```csharp
public sealed record AgentVersionListDto(
    int VersionNumber,             // null for the draft, exposed as DraftMarker = true
    bool IsDraft,
    Guid AgentVersionId,
    AgentVersionStatus Status,
    string ContentHash,
    string? ValidatedContentHash,
    DateTimeOffset CreatedAt,
    DateTimeOffset? PublishedAt);
```

**Authorization:** CP-02, `agent.read`. Reading **content** (`includeContent=true`) additionally requires `agent.instructions.read` (**Proposed** in [ownership and visibility](../agents/ownership-and-visibility.md) P1) and is subject to the instruction-text obligation check; without it, metadata is returned and `content` is omitted rather than the whole request failing.
**Idempotency:** not applicable.
**Responses:** `200`; `400`; `401`; `403`; `404`; `503`.

### 5.10 Clone agent — `POST /api/v1/agents/{agentId}/clone`

```csharp
public sealed record CloneAgentRequest(
    string Code,
    string Name,
    Guid? SourceVersionNumber,        // default: latest stable
    AgentVisibility? Visibility,      // default: Private
    bool CopyDraft = false);
```

**Validation:** the clone target `code` must be unique per organization (409 `agent_code_conflict`). The source must be readable by the caller (`Public` platform agents are cloneable by any organization; cross-organization clones produce a **new** agent owned by the caller's organization — never a reference). `Public` visibility on the clone is rejected in V1.
**Authorization:** CP-01, `agent.create` (on the target organization) — **and** CP-02, `agent.read` on the source.
**Idempotency:** supported; the replay returns the same created agent.
**Concurrency:** not applicable.
**Responses:** `201`; `400`; `401`; `403`; `404` (source concealed); `409` `agent_code_conflict`; `422`; `503`.

**Rule.** A clone copies configuration content only. It does **not** copy shares, and it does **not** copy grants: the new agent starts with the creator's authority only.

### 5.11 Share agent — `POST /api/v1/agents/{agentId}/shares`

```csharp
public sealed record CreateShareRequest(
    Guid GranteeMembershipId,
    IReadOnlyList<string> Permissions);   // subset of { agent.read, agent.execute }

public sealed record ShareDto(
    Guid AgentShareId,
    Guid AgentId,
    Guid GranteeMembershipId,
    IReadOnlyList<string> Permissions,
    Guid GovernanceGrantId,
    ShareStatus Status,           // Active, Revoked
    Guid CreatedByUserId,
    DateTimeOffset CreatedAt,
    DateTimeOffset? RevokedAt);
```

**Validation.**

| Rule | Error |
|---|---|
| `permissions` ⊆ `{agent.read, agent.execute}` and non-empty | 422 `unshareable_permission` |
| Grantee membership active in the **agent's** organization | 422 `validation_errors` |
| No active share for the grantee | 409 `share_exists` |
| The caller may not share more than they hold ([ADR-009](../../../architecture/adr/ADR-009-rbac-abac-acl.md) no-escalation) | 403 `authorization_denied` |

**Authorization:** CP-03, `agent.share`.
**Persistence:** the authoritative record is the Governance `ResourceGrant` (`SubjectType = Membership`, `SubjectId = MembershipId`, `ResourceType = agent`, `ResourceVersion = null`). Agents writes `AgentShare` with `GovernanceGrantId`. The two schemas cannot share a transaction; on Grant failure the share intent is not committed; on Agents failure after a Grant, a compensating revoke runs and, failing that, the hourly reconciler marks the orphan share `Revoked` (safe failure is deny).
**Idempotency:** supported.
**Responses:** `201`; `400`; `401`; `403`; `404`; `409`; `422`; `503`.

### 5.12 Revoke share — `DELETE /api/v1/agents/{agentId}/shares/{granteeMembershipId}`

```csharp
public sealed record RevokeShareRequest(string? Reason);
```

**Authorization:** CP-03, `agent.share`.
**Idempotency:** inherently idempotent; revoking an already revoked share returns `204`.
**Responses:** `204`; `401`; `403`; `404` `share_not_found`; `503`.

**Effect.** Revocation is effective on the next protected request; no cached decision may survive it.

### 5.13 Archive agent — `DELETE /api/v1/agents/{agentId}`

```csharp
public sealed record ArchiveAgentRequest(string Reason);
```

**Behaviour.** This is a **soft delete**: `Status` becomes `Archived`. No version rows are deleted. Hard purge is a separate platform operation requiring `agent.purge` (**Proposed**) and is refused while `LiveExecutionCount > 0` (409 `execution_references_present`).
**Authorization:** CP-03, `agent.delete`.
**Idempotency:** inherently idempotent; re-archiving an archived agent is `200`.
**Responses:** `200` with `AgentDto`; `401`; `403`; `404`; `409` `execution_references_present`; `503`.

## 6. Aggregated endpoint matrix

| # | Method | Path | CP | Permission (Proposed) | Idempotency-Key | Concurrency | Success |
|---|---|---|---|---|---|---|---|
| 1 | POST | `/agents` | CP-01 | `agent.create` | supported | — | 201 |
| 2 | GET | `/agents/{agentId}` | CP-02 | `agent.read` | — | ETag | 200 |
| 3 | GET | `/agents` | CP-02 | `agent.read` | — | — | 200 |
| 4 | PUT | `/agents/{agentId}/draft` | CP-03 | `agent.update` | supported | version + revision | 200 |
| 5 | POST | `/agents/{agentId}/draft/validate` | CP-03 | `agent.update` | supported | revision | 200 |
| 6 | POST | `/agents/{agentId}/publish` | CP-15 | `agent.publish` | supported | version + hash | 201 |
| 7 | POST | `/agents/{agentId}/versions/{n}/deprecate` | CP-15 | `agent.publish` | supported | version row | 200 |
| 8 | POST | `/agents/{agentId}/versions/{n}/retire` | CP-15 | `agent.publish` | supported | version row | 200 |
| 9 | GET | `/agents/{agentId}/versions` | CP-02 | `agent.read` | — | — | 200 |
| 10 | POST | `/agents/{agentId}/clone` | CP-01 + CP-02 | `agent.create` + `agent.read` | supported | — | 201 |
| 11 | POST | `/agents/{agentId}/shares` | CP-03 | `agent.share` | supported | — | 201 |
| 12 | DELETE | `/agents/{agentId}/shares/{membershipId}` | CP-03 | `agent.share` | — | — | 204 |
| 13 | DELETE | `/agents/{agentId}` | CP-03 | `agent.delete` | — | version | 200 |

## 7. Testing

| Id | Test | Type |
|---|---|---|
| T-API-A1 | Every route in section 6 maps to a checkpoint; an unmapped route fails the architecture test | Architecture |
| T-API-A2 | Organization actor writing a platform agent receives 403 `platform_agent_immutable` and no row changes | Integration |
| T-API-A3 | Cross-organization read returns 404 identical to a random UUID | Integration |
| T-API-A4 | Publish with a stale `ExpectedContentHash` returns 409 `content_hash_mismatch` | Integration |
| T-API-A5 | Publish without a passing validation returns 422 `validation_required` | Integration |
| T-API-A6 | Eight parallel publishes yield exactly one success and N-1 `publish_conflict` | Integration |
| T-API-A7 | Replayed `Idempotency-Key` returns the original body with `Idempotent-Replay: true` | Integration |
| T-API-A8 | Same key with a different body returns 422 `idempotency_key_reuse` | Integration |
| T-API-A9 | `limit=101` and an unknown `status` value return 400 with the documented codes | Integration |
| T-API-A10 | Cursor reuse with a different filter returns 400 `cursor_scope_mismatch` | Integration |
| T-API-A11 | Share permissions outside `{agent.read, agent.execute}` return 422 `unshareable_permission` | Integration |
| T-API-A12 | Revoking a share is effective on the next protected request | Integration |
| T-API-A13 | Clone copies content but never shares or grants | Integration |
| T-API-A14 | `If-Match` and body `expectedVersion` disagreeing return 400 `concurrency_header_conflict` | Integration |
| T-API-A15 | Archive leaves version rows intact; purge with a live execution returns 409 | Integration |
| T-API-A16 | All error bodies validate against the problem+json schema with required members | Integration (schema validation) |
| T-API-A17 | No error body contains policy expressions or another subject's data | Integration |

Behavioral scenarios referenced: TS-01, TS-22, TS-23, TS-29 ([test scenarios](../testing/test-scenarios.md)).

## 8. Related documents

- [Orchestration API](orchestration-api.md), [Conversations API](conversations-api.md).
- [Authorization checkpoints](../security/authorization-checkpoints.md), [execution identity](../security/execution-identity.md), [threat model](../security/threat-model.md).
- [Agents domain model](../agents/domain-model.md), [ownership and visibility](../agents/ownership-and-visibility.md), [versioning and publishing](../agents/versioning-and-publishing.md), [capabilities and permissions](../agents/capabilities-and-permissions.md).
- [Governance contracts](../../governance/contracts.md), [ADR-014](../../../architecture/adr/ADR-014-permission-catalog.md), [ADR-015](../../../architecture/adr/ADR-015-agent-ownership-and-visibility.md), [ADR-016](../../../architecture/adr/ADR-016-immutable-agent-versioning.md), ADR-0007(../../../architecture/adr/0006-blazor-ui.md).
