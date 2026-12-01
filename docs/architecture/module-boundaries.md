# Module Boundaries and Data Ownership

## 1. Module map

| Module | Owns | Does not own |
|---|---|---|
| Identity | Local accounts, external identity links, principals, authentication sessions, claim mapping | Business resource authorization policy |
| Organizations | Organizations, memberships, organization settings | User credentials |
| Governance | Roles/permissions, policies, classification taxonomy, PDP decisions, DLP/egress policy | Agent execution |
| Agents | Agent definitions, immutable versions, model/tool/knowledge references, budgets | Runtime execution state |
| Conversations | Sessions, messages, session-to-version references, conversation lifecycle | Agent planning |
| Orchestration | Execution state machine, planning loop, tool-call coordination, budgets, cancellation | Authentication or policy ownership |
| Models | Model profiles, provider/runtime adapters, capability catalog, inference invocation | Agent selection and policy decisions |
| Knowledge | Sources, documents, ingestion jobs, extraction metadata, document lifecycle | Vector search implementation |
| Retrieval | Chunks/indexes, embeddings references, search, ranking, citation construction | Source lifecycle and source authorization policy |
| Tools | Tool definitions, schemas, adapters, invocation records | Permission decisions |
| Observability | Trace metadata, execution events, operational telemetry and audit projections | Authoritative business state |

## 2. Data ownership rules

- Every module owns its database schema and EF Core DbContext.
- A module may store another module's stable identifier as a scalar reference, but must not create a cross-module FK or EF navigation.
- Module contracts expose identifiers and DTOs, not persistence entities.
- No module queries another module's tables directly.
- Cross-module consistency is handled through explicit use cases, synchronous contracts when required, and integration events/outbox for asynchronous propagation.
- Do not duplicate sensitive data in read models without a documented purpose, access model, and retention rule.

## 3. Recommended project shape

Start with projects only for implemented modules. A reasonable initial layout:

```text
src/
  Hosts/
    ProjectName.Host/
    ProjectName.Worker/              # add when operationally needed
  UI/
    ProjectName.UI/
  BuildingBlocks/
    ProjectName.Primitives/
    ProjectName.Messaging/
    ProjectName.Persistence/
    ProjectName.Security.Abstractions/
    ProjectName.Observability.Abstractions/
  Modules/
    Identity/
      ProjectName.Identity.Domain/
      ProjectName.Identity.Application/
      ProjectName.Identity.Infrastructure/
      ProjectName.Identity.Contracts/
    Organizations/
    Governance/
    Agents/
    Conversations/
    Orchestration/
    Models/
    Knowledge/
    Retrieval/
    Tools/
    Observability/
tests/
  ProjectName.UnitTests/
  ProjectName.IntegrationTests/
  ProjectName.ArchitectureTests/
  ProjectName.EndToEndTests/
deploy/
docs/
```

Do not create all these projects as empty shells on day one. For the first vertical slice, implement only the modules needed for identity, organizations, governance, agents, conversations, orchestration, models, knowledge, retrieval, tools, and observability; defer advanced subfeatures inside each.

## 4. Dependency direction

```mermaid
flowchart TD
    Host[Host / UI / API] --> App[Module Application]
    App --> Domain[Module Domain]
    App --> Contracts[Other Module Contracts]
    Infra[Module Infrastructure] --> App
    Infra --> Domain
    Infra --> Contracts
    Domain --> Primitive[Primitives only]
```

Additional constraints:
- `Domain` must not reference `Application`, `Infrastructure`, `Host`, or UI.
- `Contracts` should be small, stable, and independent of EF Core and ASP.NET Core.
- `Infrastructure` is the only layer allowed to reference database/provider SDK packages.
- UI may call application use cases through in-process interfaces; it must not call its own REST API over HTTP.
- External clients use the REST API.

## 5. Events

Distinguish:
- Domain Event: fact meaningful inside an aggregate/domain boundary.
- Application Event: use-case coordination within the application.
- Integration Event: durable message crossing module or process boundaries.

Use outbox for integration events that must survive process failure after a database commit. Consumers must be idempotent. Do not use asynchronous events for decisions that must be made before returning or before a side effect.
