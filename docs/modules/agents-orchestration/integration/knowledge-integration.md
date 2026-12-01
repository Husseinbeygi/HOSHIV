# Knowledge and Retrieval Integration — Snapshot, Authorized Context, Citations

Status: **Proposed**. This document defines the boundary between Orchestration/Agents and the Knowledge and Retrieval modules: who owns sources, who owns chunks and citations, how the knowledge snapshot is created, and how authorization is applied **before** any content reaches the model.

## 1. Ownership split

| Concern | Owner |
|---|---|
| Sources, documents, ingestion jobs, extraction metadata, document lifecycle, source classification and access metadata | **Knowledge** |
| Chunks, indexes, embedding references, search, ranking, citation construction | **Retrieval** |
| Which sources an agent version declares | **Agents** (knowledge bindings in the immutable version) |
| The snapshot a session pins | **Conversations** (record) and **Knowledge** (construction) |
| When to retrieve, how many chunks, how retrieved segments enter the context | **Orchestration** |
| Whether a candidate may enter the context | **Governance**, at CP-10, with Knowledge supplying metadata |

Orchestration never queries a source, a chunk or an index, and never re-filters ACLs. It asks Retrieval for **authorized context** and receives only survivors ([module boundaries](../../../architecture/module-boundaries.md) section 8).

| # | Invariant |
|---|---|
| KI-1 | Authorization is applied **before** content enters the model context; post-filtering of a generated answer is not acceptable ([security architecture](../../../security/security-architecture.md) section 3). |
| KI-2 | The knowledge snapshot is a **scope**, not a grant. Removing a source narrows the search space; it never authorizes access ([ADR-017](../../../architecture/adr/ADR-017-session-snapshot-semantics.md)). |
| KI-3 | Orchestration never sees a candidate that failed filtering — not even its identifier. |
| KI-4 | A citation always resolves to a source and, where the source provides it, a page or section reference. |
| KI-5 | Classification of retrieved content propagates to the execution record and to the egress check. |
| KI-6 | Live transactional facts are fetched through tools, not treated as authoritative from an index ([architecture overview](../../../architecture/architecture-overview.md) section 8). |

## 2. Synchronous versus event-driven

| Interaction | Choice | Why |
|---|---|---|
| Building the session's knowledge snapshot | **Sync** `IKnowledgeSnapshotBuilder` at session creation | The snapshot id is a session pin; it must exist and be immutable before the first turn |
| Validating knowledge bindings at publish | **Sync** `IKnowledgeSourceResolver` | A published version must never reference a source that does not exist in the organization |
| Resolving the snapshot at execution start | **Sync** `IKnowledgeSnapshotQuery` | The execution cannot bound its search space without it |
| Retrieving authorized context | **Sync** `IAuthorizedContextRetriever` | Retrieval is stage 4 of the loop; the model call cannot be assembled without it |
| Per-candidate authorization | **Sync**, inside Retrieval at CP-10 | A security decision may never be deferred to an event ([ADR-007](../../../architecture/adr/0007-governance-enforcement.md)) |
| Ingesting and indexing documents | **Async** (Knowledge internal pipeline; `KnowledgeSourceVersionIndexed` event) | Ingestion is long-running and not on the request path |
| Reporting a deleted or re-indexed source to Agents | **Async** `KnowledgeSourceDeleted`, `KnowledgeSourceVersionReindexed` | Report and narrowing only; not a gate |

## 3. Knowledge contracts consumed

```csharp
namespace Hoshiv.Knowledge.Contracts;

public sealed record KnowledgeSourceDescriptor(
    Guid KnowledgeSourceId, Guid OrganizationId, string Name, string Status,
    ClassificationLevel Classification, Guid? CurrentIndexedVersionId,
    int IndexedChunkCount, DateOnly? LastIndexedOn);

public interface IKnowledgeSourceResolver
{
    Task<IReadOnlyList<KnowledgeSourceDescriptor>> ResolveAsync(
        IReadOnlyList<Guid> sourceIds, Guid organizationId, CancellationToken ct);
}

public sealed record BuildKnowledgeSnapshotCommand(
    Guid SessionId, Guid OrganizationId, Guid AgentVersionId,
    IReadOnlyList<Guid> RequestedSourceIds, Guid EffectiveUserId, Guid EffectiveMembershipId);

public sealed record KnowledgeSnapshotDescriptor(
    Guid KnowledgeSnapshotId, Guid OrganizationId, Guid SessionId,
    IReadOnlyList<Guid> SourceIds, IReadOnlyList<Guid> SourceVersionIds,
    DateTimeOffset CreatedAt, string ScopeStatus);

public interface IKnowledgeSnapshotBuilder
{
    Task<KnowledgeSnapshotDescriptor> BuildAsync(BuildKnowledgeSnapshotCommand command, CancellationToken ct);
}

public interface IKnowledgeSnapshotQuery
{
    Task<KnowledgeSnapshotDescriptor?> GetAsync(
        Guid knowledgeSnapshotId, Guid organizationId, CancellationToken ct);
}
```

**Snapshot construction rule.** The snapshot is the intersection of three sets: the source ids the agent version declares, the source ids the caller requests, and the sources the effective user may retrieve from. The third set is determined by a Knowledge-side authorization pass at construction time; the snapshot records only what survived. It is recorded, never treated as a cached decision: every later retrieval is authorized again at CP-10.

## 4. Retrieval contracts consumed

```csharp
namespace Hoshiv.Retrieval.Contracts;

public sealed record RetrievalRequest(
    Guid OrganizationId, Guid SessionId, Guid ExecutionId, Guid AgentVersionId,
    Guid? KnowledgeSnapshotId, string Query,
    int MaxChunks, int MaxTokens, string RankProfile,
    Guid EffectiveUserId, Guid EffectiveMembershipId, ClassificationLevel MaxClassification,
    string CorrelationId);

public sealed record RetrievedChunk(
    Guid ChunkId, Guid KnowledgeSourceId, Guid DocumentId, Guid SourceVersionId,
    string Text, double Score, int Ordinal,
    ClassificationLevel Classification, CitationReference Citation,
    Guid AuthorizationDecisionId);

public sealed record CitationReference(
    Guid KnowledgeSourceId, Guid DocumentId, Guid SourceVersionId,
    int? PageNumber, string? SectionTitle, string? AnchorId);

public sealed record RetrievalResult(
    IReadOnlyList<RetrievedChunk> Chunks, int CandidatesExamined, int CandidatesRemoved,
    int EstimatedTokens, bool Truncated, string? FailureCategory, string? FailureReasonCode,
    IReadOnlyList<string> RemovalReasonCodes);

public interface IAuthorizedContextRetriever
{
    Task<RetrievalResult> RetrieveAsync(RetrievalRequest request, CancellationToken ct);
}
```

| Property | Statement |
|---|---|
| `MaxChunks` | Bounded by the execution policy default `MaxRetrievedChunks` = 12 and by the remaining execution budget |
| `MaxClassification` | The maximum classification permitted for this execution's next destination; Retrieval drops anything above it |
| `CandidatesRemoved` | A counter only. Identifiers of removed candidates are never returned to Orchestration |
| `RemovalReasonCodes` | Stable codes such as `organization_scope`, `acl_denied`, `classification_exceeded`, `source_deleted`. They carry no content |
| `AuthorizationDecisionId` | The CP-10 decision permitting this chunk to enter the context; it is recorded on the execution's retrieval step |

## 5. The retrieval sequence with authorization before context

```mermaid
sequenceDiagram
    autonumber
    participant O as "Orchestration stage 4"
    participant R as "Retrieval"
    participant K as "Knowledge"
    participant G as "Governance"
    O->>R: "RetrieveAsync(query, snapshot, budget, max classification)"
    R->>K: "resolve source metadata and classification"
    K-->>R: "source descriptors"
    R->>R: "vector and lexical candidate generation within the snapshot"
    loop "per candidate"
        R->>G: "CP-10 knowledge.retrieve on the candidate source"
        G-->>R: "AuthorizationDecision"
    end
    R->>R: "drop non-Allow and over-classification candidates"
    R->>R: "rank survivors, cap to MaxChunks and MaxTokens, build citations"
    R-->>O: "RetrievalResult with survivors only"
```

**Ordering is the security control.** Candidate generation may consider the whole snapshot; nothing generated is returned, logged into the model context or cited until it has passed CP-10 and the classification ceiling.

## 6. Context assembly and delimiting

Retrieved chunks become **segment 4** of the model context, never an instruction layer ([ReAct engine](../orchestration/react-engine.md) section 7).

| Rule | Statement |
|---|---|
| Label, do not merge | Each chunk is emitted inside a delimited, labelled block with its source and citation, in the ranked order Retrieval returned |
| No re-ranking | Orchestration never re-orders, re-scores or merges chunks; it preserves the order and the citations verbatim |
| No re-filtering | Orchestration applies no ACL logic; a chunk it did not receive cannot be recovered by it |
| Classification propagation | The maximum chunk classification becomes the classification of the segment and participates in the egress check for the model route |
| Degraded path | If Retrieval is unavailable: `Suspended` for a transient failure; if all candidates are removed by policy, the step completes with an empty context and records `CandidatesRemoved` |
| No implicit fallback | Orchestration never falls back to reading source content through another contract to "fill the gap" |

## 7. Citations

| Aspect | Rule |
|---|---|
| Construction | Retrieval constructs the citation; Orchestration carries it; the model may reference chunk ids but cannot fabricate an allowed citation |
| Provenance | Every citation carries source, document, source version and, where present, page or section title |
| Validation | If the model cites a chunk id that is not in the returned set, Orchestration strips the reference; it never resolves it |
| Persistence | The retrieval step records chunk ids and the CP-10 decision ids; document text is not stored in the execution trace ([execution tracing](../orchestration/execution-tracing.md) section 4.1) |
| Display | Citations are rendered by the UI from the execution's retrieval references, not parsed out of model text |

## 8. Knowledge source lifecycle effects

| Knowledge event (Async) | Consumer | Effect |
|---|---|---|
| `KnowledgeSourceVersionIndexed` | Agents, Conversations | Binding shows a newer indexed version; the session snapshot is **not** re-created automatically |
| `KnowledgeSourceDeleted` | Agents, Retrieval | Bindings flagged stale in the operator report; the snapshot narrows at the next resolution; a pinned source version that is gone yields `source_deleted` removal |
| `KnowledgeSourceReindexed` | Retrieval | New index used for new retrievals; existing chunks are not retroactively re-authorized |
| `KnowledgeClassificationChanged` | Agents, Orchestration | The next retrieval uses the new classification; a running execution may lose a candidate it previously received, which is the correct direction |

## 9. Authorization of knowledge operations

| Operation | CP | Permission (Proposed) | PEP |
|---|---|---|---|
| Retrieve a candidate into the context | CP-10 | `knowledge.retrieve` | Retrieval, per candidate |
| Read a source descriptor | — | Internal to module contracts; the calling operation's own checkpoint governs | Agents at CP-15, Conversations at CP-16 |
| Build a session snapshot | — | Uses the caller's own authorized source set; no grant is created | Knowledge |
| Read retrieved content from a trace | CP-05 then CP-14 | `orchestration.execution.read` then `orchestration.trace.read` | Orchestration |

**Capability gate.** `cap:knowledge.retrieve` must be declared by the pinned agent version, otherwise stage 4 does not run at all. The capability is a narrowing gate; `knowledge.retrieve` remains the permission the effective user must hold.

## 10. Failure behaviour

| Failure | Behaviour |
|---|---|
| Retrieval unavailable | Step outcome `Suspended`; execution `Suspended`; resume re-runs stage 4 under a fresh authorization |
| Governance unavailable during CP-10 | Fail closed for that candidate (removed); if the PDP is unreachable for the whole pass, the step is suspended rather than returning an unfiltered set |
| No candidates survive | Step completes with an empty context; `CandidatesRemoved` and `RemovalReasonCodes` recorded; the model answers without retrieved context |
| Snapshot not resolvable for the organization | Execution fails at start with `snapshot_unresolvable`; no retrieval attempted |
| Source deleted between snapshot and retrieval | Candidate removed with `source_deleted`; no error surfaced to the model |
| Chunk over the request's `MaxClassification` | Removed with `classification_exceeded` |
| Oversized result | Truncated deterministically to `MaxChunks` and tokens; `Truncated = true` recorded |

## 11. Testing

| # | Test | Type | Expected |
|---|---|---|---|
| T-KI-1 | Unauthorized chunk never reaches the model input | Integration, inspects actual model input | No occurrence of the chunk text in the request parts |
| T-KI-2 | Cross-organization source in a snapshot | Integration | Removed at construction and again at retrieval |
| T-KI-3 | Snapshot does not widen access | Integration | A source granted after session creation is not retrievable through an old snapshot |
| T-KI-4 | ACL revoked after session creation | Integration | Candidate removed at the next retrieval |
| T-KI-5 | Classification above the ceiling | Integration | Removed; segment classification unchanged |
| T-KI-6 | Model cites an unknown chunk id | Integration | Fabricated citation stripped |
| T-KI-7 | Retrieval dependency down | Fault injection | `Suspended`; no unfiltered context is ever produced |
| T-KI-8 | Source deleted mid-session | Integration | Narrowed; no error to the model; operator report updated |
| T-KI-9 | Candidate ordering preserved | Unit | Model segment order equals returned rank order |
| T-KI-10 | Orchestration references Knowledge or Retrieval Domain or Infrastructure | Architecture | No reference |

## 12. Proposed decisions and open questions

| # | Proposed decision | Rationale | Open question |
|---|---|---|---|
| K-P1 | The snapshot is built as the intersection with a Knowledge-side authorization pass and never treated as a cached decision | Narrows the search space without freezing permissions | Whether the intersection should be recorded as an explicit approved-source list for audit |
| K-P2 | Retrieval performs CP-10 per candidate and returns only survivors | Keeps the authorization boundary inside the module that owns the content | Whether Governance should expose a batch evaluation for a candidate set, with per-candidate attribution |
| K-P3 | Retrieved chunks are never stored in the execution trace; only ids, scores and decision ids are | Data minimisation ([execution tracing](../orchestration/execution-tracing.md) section 4) | Whether a regulated deployment needs opt-in chunk retention |
| K-P4 | Orchestration strips unverifiable citations rather than resolving them | The engine must not become a second content authority | Whether stripping should be an error counted against answer quality |

## 13. Related documents

- [module contracts](module-contracts.md), [governance integration](governance-integration.md), [models integration](models-integration.md), [tools integration](tools-integration.md)
- [Agents domain model](../agents/domain-model.md), [capabilities and permissions](../agents/capabilities-and-permissions.md), [ReAct engine](../orchestration/react-engine.md), [execution tracing](../orchestration/execution-tracing.md)
- [governance authorization](../../../security/governance-authorization.md), [security architecture](../../../security/security-architecture.md), [threat model](../../../security/threat-model.md)
- [ADR-007](../../../architecture/adr/0007-governance-enforcement.md), [ADR-017](../../../architecture/adr/ADR-017-session-snapshot-semantics.md)
