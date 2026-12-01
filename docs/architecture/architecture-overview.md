# Architecture Overview

## 1. Architectural style

- Modular Monolith.
- Single .NET Solution.
- One deployable application initially (`ProjectName.Host`).
- Optional separate `ProjectName.Worker` process later, built from the same Solution and using the same module implementations/contracts.
- PostgreSQL as the primary transactional store.
- Separate schema and DbContext per data-owning module.
- Blazor Web App for the administrative and user experience.
- REST API for external clients and automation.
- Background jobs initially hosted in-process; move to a separate Worker only when operationally justified.

This is not a microservice architecture. Splitting the Host and Worker is a deployment decision, not a domain-boundary decision.

## 2. Logical architecture

```mermaid
flowchart TB
    U[Business Users] --> UI[Blazor Web App]
    D[Developers / External Clients] --> API[REST API]
    UI --> APP[Application Use Cases]
    API --> APP

    subgraph Core[ProjectName Modular Monolith]
      APP --> ID[Identity]
      APP --> ORG[Organizations]
      APP --> GOV[Governance]
      APP --> AG[Agents]
      APP --> CONV[Conversations]
      APP --> ORCH[Orchestration]
      APP --> KNOW[Knowledge]
      APP --> RET[Retrieval]
      APP --> MODEL[Model Gateway]
      APP --> TOOL[Tools]
      APP --> OBS[Observability]
      GOV -. policy decisions .-> ORCH
      ORCH --> RET
      ORCH --> MODEL
      ORCH --> TOOL
      KNOW --> RET
      ORCH --> OBS
    end

    ID --> PG[(PostgreSQL)]
    ORG --> PG
    GOV --> PG
    AG --> PG
    CONV --> PG
    KNOW --> PG
    RET --> PG
    OBS --> PG

    MODEL --> RUNTIME[Local or Approved Remote Model Runtime]
    TOOL --> EXT[Approved External Systems]
    KNOW --> OBJ[(Local Object Storage)]
```

## 3. Request execution sequence

```mermaid
sequenceDiagram
    actor User
    participant Edge as Host/API
    participant Identity
    participant Agent as Agents
    participant Gov as Governance
    participant Orch as Orchestration
    participant Ret as Retrieval
    participant Model as Model Gateway
    participant Tool as Tool Adapter
    participant Obs as Observability

    User->>Edge: Request + session
    Edge->>Identity: Authenticate / resolve principal
    Identity-->>Edge: Principal + organization scope
    Edge->>Agent: Resolve published agent version
    Agent-->>Edge: Agent config snapshot
    Edge->>Gov: Authorize request and resource scope
    Gov-->>Edge: Allow / deny + obligations
    Edge->>Orch: Execute with bounded context
    Orch->>Ret: Retrieve authorized knowledge
    Ret->>Gov: Enforce resource/chunk access
    Gov-->>Ret: Allowed resource set
    Ret-->>Orch: Chunks + provenance + scores
    Orch->>Model: Generate with approved context
    opt Tool required and permitted
      Orch->>Gov: Authorize tool + destination + arguments
      Gov-->>Orch: Allow / deny + constraints
      Orch->>Tool: Execute authorized tool
      Tool-->>Orch: Result
      Orch->>Model: Continue generation
    end
    Orch->>Obs: Persist execution events/trace metadata
    Orch-->>Edge: Answer + citations
    Edge-->>User: Response
```

## 4. Core design rules

1. Domain projects do not reference EF Core, ASP.NET Core, provider SDKs, or UI packages.
2. Application projects own use-case interfaces and depend on domain plus module contracts.
3. Infrastructure implements application/domain ports.
4. Cross-module references target published Contracts only.
5. A module owns its schema, DbContext, migrations, and persistence mapping.
6. No cross-module foreign keys, EF navigation properties, or direct table access.
7. Cross-module reads use contracts, explicit application queries, or integration projections.
8. Do not use lazy loading.
9. Prefer projection to DTO and `AsNoTracking` for read paths.
10. Use CQRS only where read/write needs justify it.
11. Authorization is synchronous, deterministic, and fail-closed for protected operations.
12. Events are not a substitute for synchronous authorization.
13. Use transactional outbox for reliable post-commit integration events.
14. Avoid generic abstractions until at least two real implementations or a clear extension boundary exist.
15. No provider-specific behavior leaks beyond adapter implementations and capability metadata.

## 5. Authentication and authorization

Authentication mechanisms:
- Local Identity: username/email + password initially; MFA and password recovery require a security design before production.
- OIDC: external Identity Provider integration using Authorization Code Flow with PKCE where applicable.
- Both mechanisms resolve to one internal principal and organization membership model.
- External claims are mapped through explicit, configurable claim mapping; never treat arbitrary incoming claims as application permissions.

Authorization:
- RBAC for roles and broad permissions.
- ABAC/resource policies for organization scope, classification, ownership, purpose, and action.
- Policy Decision Point (PDP) in Governance.
- Policy Enforcement Points (PEPs) at every protected boundary: API/use case, retrieval, tool execution, and egress.
- Deny by default when policy evaluation fails or required attributes are missing.

## 6. Agent execution model

An Agent is a versioned configuration, not an autonomous security principal.
An execution is bounded by:
- Authenticated user principal.
- Organization scope.
- Published agent version.
- Model profile version.
- Current governance policy.
- Allowed knowledge sources and tools.
- Token/time/iteration/tool-call budgets.
- Cancellation and timeout rules.

Persist version references for reproducibility. Re-evaluate current permissions at execution time and immediately before sensitive tool side effects.

## 7. Model Gateway

Use capability-based interfaces rather than one oversized universal interface:
- `IChatCompletionClient`
- `IEmbeddingClient`
- `IRerankingClient` (deferred until needed)
- `IModelCatalog` / capability discovery
- `IModelRuntimeHealthCheck`

Model profile describes intended model identity, task suitability, limits, and adapter configuration reference. It must not store plaintext secrets.

The gateway owns:
- Adapter selection.
- Capability validation.
- Request normalization.
- Timeout/cancellation.
- Retry policy for safe operations.
- Token/cost metadata where available.
- Egress policy enforcement before remote transfer.

The gateway does not own agent planning or authorization policy.

## 8. Knowledge and Retrieval

Keep ingestion and retrieval as separate responsibilities:
- Knowledge owns source registration, document lifecycle, extraction pipeline coordination, and source provenance.
- Retrieval owns chunk search, vector/index operations, ranking, and citation assembly.
- A source/document/chunk carries classification and access metadata.
- ACL filtering must occur before content is passed to the model. Post-filtering generated answers is insufficient.
- Live transactional facts (orders, inventory, account balances) must be fetched through live tools/connectors, not treated as authoritative from stale embeddings.

## 9. Observability

A trace should correlate:
- Request and principal identifiers (privacy-minimized).
- Organization and agent version.
- Model profile and adapter identifiers.
- Governance decisions and policy version.
- Retrieval source/chunk IDs, scores, and citation references.
- Tool name, authorized destination, duration, and outcome.
- Token/cost/latency metadata when available.
- Retry, timeout, cancellation, and error categories.

Do not place raw secrets, full prompts, documents, or tool payloads in standard logs. Sensitive payload capture, if ever enabled, requires encrypted storage, explicit access control, retention, and audit.
