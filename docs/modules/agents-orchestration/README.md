# Agents and Orchestration — Architecture

> Status: **Proposed**. This package is implementation-ready architecture documentation, not an approved decision. Nothing here authorizes building application code.
>
> Scope: the Agents module, the Orchestration module, and their integration with Governance, Conversations, Models, Knowledge, Retrieval, Tools and Observability.

## 1. Purpose

This package answers three questions precisely and consistently:

1. **What is an agent allowed and configured to do?** — the Agents module.
2. **How does an agent execution actually run, safely and durably?** — the Orchestration module.
3. **How do both integrate with the rest of the platform without violating module ownership or the Governance authorization model?** — the integration, persistence, API, security and testing packages.

It is a dependency of the existing design, not a replacement for any part of it: [module boundaries](../../architecture/module-boundaries.md), [Governance](../../modules/governance/domain-model.md), [security architecture](../../security/security-architecture.md) and the accepted ADRs remain authoritative.

## 2. How to read this package

Start here, then follow the path that matches your role.

| If you are | Read in this order |
|---|---|
| An architect reviewing the design | This README, [domain model (Agents)](agents/domain-model.md), [domain model (Orchestration)](orchestration/domain-model.md), [module contracts](integration/module-contracts.md), [ARCHITECTURE-REVIEW](ARCHITECTURE-REVIEW.md) |
| A backend developer implementing the slice | [Agents domain model](agents/domain-model.md), [versioning](agents/versioning-and-publishing.md), [execution lifecycle](orchestration/execution-lifecycle.md), [ReAct engine](orchestration/react-engine.md), [schemas](persistence/agents-schema.md) |
| A security reviewer | [execution identity](security/execution-identity.md), [authorization checkpoints](security/authorization-checkpoints.md), [governance integration](integration/governance-integration.md), [prompt-injection defense](security/prompt-injection-defense.md) |
| An SRE or operator | [recovery and checkpointing](orchestration/recovery-and-checkpointing.md), [execution tracing](orchestration/execution-tracing.md), [deployment model](../../operations/deployment-model.md) |
| A QA engineer | [test strategy](testing/test-strategy.md), [test scenarios](testing/test-scenarios.md) |

## 3. Document map

### Agents

| Document | Contents |
|---|---|
| [agents/domain-model.md](agents/domain-model.md) | Agent aggregate boundaries, entities, value objects, invariants, and the distinction between definition, configuration and version |
| [agents/ownership-and-visibility.md](agents/ownership-and-visibility.md) | Platform and organization ownership, visibility, sharing, transfer, deactivation, archiving and deletion |
| [agents/versioning-and-publishing.md](agents/versioning-and-publishing.md) | Immutable versioning, content hash, publishing workflow, validation, rollback, deprecation and retirement |
| [agents/prompt-management.md](agents/prompt-management.md) | Instruction layers and precedence, closed template grammar, variable validation, untrusted-data delimiting |
| [agents/capabilities-and-permissions.md](agents/capabilities-and-permissions.md) | Declared capability versus Governance permission, capability catalog, publish-time validation and runtime enforcement |
| [agents/model-binding.md](agents/model-binding.md) | Model profile version binding, capability requirements, fallback chains, local-only restrictions and retirement behaviour |

### Orchestration

| Document | Contents |
|---|---|
| [orchestration/domain-model.md](orchestration/domain-model.md) | Execution aggregates, value objects, aggregate boundaries, state and history persistence model |
| [orchestration/execution-lifecycle.md](orchestration/execution-lifecycle.md) | The eleven execution states, valid transitions, transition actors and terminal states |
| [orchestration/react-engine.md](orchestration/react-engine.md) | The controlled ReAct loop, its fourteen stages, hard limits and failure handling |
| [orchestration/tool-invocation.md](orchestration/tool-invocation.md) | Orchestration-to-Tools contract, validation, authorization, idempotency and output handling |
| [orchestration/multi-agent-coordination.md](orchestration/multi-agent-coordination.md) | Delegation, attenuation, depth and cycle limits, shared budgets and failure propagation |
| [orchestration/human-approval.md](orchestration/human-approval.md) | Approval requests, approver authorization, expiration, revocation and idempotent resumption |
| [orchestration/recovery-and-checkpointing.md](orchestration/recovery-and-checkpointing.md) | Leases, heartbeats, fencing tokens, checkpoints, retries, dead letters and restart recovery |
| [orchestration/execution-tracing.md](orchestration/execution-tracing.md) | Trace catalogue, redaction, and the split between secure execution records and operational telemetry |

### Integration

| Document | Contents |
|---|---|
| [integration/conversations-integration.md](integration/conversations-integration.md) | Session pins, turn ownership, message and execution relationship, and migration |
| [integration/models-integration.md](integration/models-integration.md) | Model profile version resolution, capability negotiation, routing, fallback and unavailability |
| [integration/knowledge-integration.md](integration/knowledge-integration.md) | Knowledge snapshot scope, retrieval authorization before context construction, citations |
| [integration/tools-integration.md](integration/tools-integration.md) | Tool catalog, schema resolution, invocation contract and security metadata consumption |
| [integration/governance-integration.md](integration/governance-integration.md) | Every enforcement point mapped to the existing Governance contracts; on-behalf-of evaluation; fail-closed behaviour |
| [integration/module-contracts.md](integration/module-contracts.md) | Consolidated contract catalogue across all modules: interfaces, DTOs, events and direction |

### Persistence

| Document | Contents |
|---|---|
| [persistence/agents-schema.md](persistence/agents-schema.md) | PostgreSQL `agents` schema: tables, keys, constraints, indexes, retention and deletion |
| [persistence/orchestration-schema.md](persistence/orchestration-schema.md) | PostgreSQL `orchestration` schema: tables, keys, constraints, indexes, retention and deletion |

### API

| Document | Contents |
|---|---|
| [api/agents-api.md](api/agents-api.md) | Agent REST endpoints with DTOs, validation, authorization, idempotency and errors |
| [api/orchestration-api.md](api/orchestration-api.md) | Execution REST endpoints, approval endpoints and the SSE event stream |
| [api/conversations-api.md](api/conversations-api.md) | Session REST endpoints, message submission and streaming |

### Security

| Document | Contents |
|---|---|
| [security/threat-model.md](security/threat-model.md) | Agent- and orchestration-specific threats and controls, complementing the platform threat model |
| [security/authorization-checkpoints.md](security/authorization-checkpoints.md) | CP-01 to CP-16 enforcement points, timing, decision handling and fail-closed behaviour |
| [security/prompt-injection-defense.md](security/prompt-injection-defense.md) | Instruction-versus-data boundary, delimiting, capability-scoped exposure and exfiltration channels |
| [security/execution-identity.md](security/execution-identity.md) | The six identity kinds, the execution identity tuple and on-behalf-of authorization |

### Package conventions and review

| Document | Contents |
|---|---|
| [PACKAGE-CONVENTIONS](PACKAGE-CONVENTIONS.md) | Canonical enumerations, defaults, naming rules and the authority order used when documents disagree |
| [ARCHITECTURE-REVIEW](ARCHITECTURE-REVIEW.md) | Summary, decisions needing approval, conflicts and their resolutions, open questions, risks, dependencies, implementation order, assumptions |

### Testing

| Document | Contents |
|---|---|
| [testing/test-strategy.md](testing/test-strategy.md) | Test layers, doubles policy, fixtures and CI stages |
| [testing/test-scenarios.md](testing/test-scenarios.md) | The fourteen mandatory scenarios plus additional high-value scenarios |

## 4. The ten concepts that must never be collapsed

The architecture depends on keeping these distinct. Collapsing any pair of them is the single most common cause of privilege escalation and unreproducible behavior in agent platforms.

| # | Concept | Owner | Why it is separate |
|---|---|---|---|
| 1 | **Agent** | Agents | Stable identity and ownership container. Mutable metadata only. |
| 2 | **Agent Version** | Agents | Immutable published definition. Executions pin to it. |
| 3 | **Agent Configuration** | Agents | The content of a draft version; editable only while draft. |
| 4 | **Agent Execution** | Orchestration | One run of one version. Never mutates its version pin. |
| 5 | **Conversation Session** | Conversations | Owns messages and history; contains many executions. |
| 6 | **Model Profile Version** | Models | Immutable provider/runtime configuration referenced by a version. |
| 7 | **Tool Definition** | Tools | Immutable, versioned tool schema and adapter metadata. |
| 8 | **Tool Execution** | Orchestration | An invocation record referencing a tool definition version. |
| 9 | **Knowledge Snapshot** | Knowledge / Conversations | A retrieval *scope* for a session, never an authorization grant. |
| 10 | **Authorization Decision** | Governance | Ephemeral; referenced by id, never recreated or cached by consumers. |

Three time phases follow from this: **configuration time** (draft editing), **publishing time** (immutability and validation), **execution time** (live authorization and budget enforcement).

## 5. Module responsibility split

```mermaid
flowchart LR
    subgraph WHAT["Agents — WHAT is allowed and configured"]
        A1[Agent definition<br/>ownership + visibility]
        A2[Agent Version<br/>immutable content]
        A3[Capability declaration]
        A4[Tool / knowledge / model bindings]
        A5[Execution policy<br/>limits]
    end

    subgraph HOW["Orchestration — HOW it executes"]
        O1[Execution lifecycle]
        O2[ReAct loop]
        O3[Model invocation coordination]
        O4[Tool call coordination]
        O5[Delegation and approval]
        O6[Budget, trace, recovery]
    end

    subgraph DECIDE["Governance — WHO may do it NOW"]
        G1[IAuthorizationService<br/>PDP]
    end

    A1 --> A2 --> A3
    A2 --> A4
    A2 --> A5
    A2 -. pinned by .-> O1
    A5 -. limits enforced by .-> O6
    O2 --> O3
    O2 --> O4
    O2 --> O5
    O1 --> G1
    O3 --> G1
    O4 --> G1
    O5 --> G1
```

**Ownership rules, stated as invariants:**

- Agents never executes anything. It exposes immutable versions and a validation contract.
- Orchestration never defines what an agent is allowed to attempt; it enforces the declared policy and obtains every decision from Governance.
- Governance never executes and never owns agent state; it returns decisions and obligations.
- Conversations never stores execution state; Orchestration never stores conversation messages.

## 6. Security position in one page

- **The agent is never a subject.** Every authorization during execution is evaluated on behalf of the effective human principal. See [execution identity](security/execution-identity.md) and [ADR-018](../../architecture/adr/ADR-018-execution-identity-and-on-behalf-of-authorization.md).
- **A capability is not a permission.** Declared capabilities narrow what may be attempted; Governance authorizes what is permitted. See [ADR-027](../../architecture/adr/ADR-027-agent-capability-model.md).
- **The model is never an authority.** A model response can request a tool call; it cannot authorize one, approve one, or raise a limit.
- **Untrusted content stays untrusted.** User input, retrieved documents and tool output are delimited data, never instruction layers.
- **Fail closed.** If Governance cannot produce a decision, the protected operation is denied.
- **Delegation only narrows.** A delegated execution's effective permissions are the intersection of the parent's effective set and the declared allowlist.

## 7. Deployment modes

Both modes run identical module code and identical execution code paths.

| Mode | Topology | Execution pump | Notes |
|---|---|---|---|
| **All-in-One** | Single `Hoshiv.Host` process | Hosted service inside the Host | Default for self-hosted and small deployments |
| **Split Host** | `Hoshiv.Host` (web/API) plus `Hoshiv.Worker` (pump) | Worker hosted service | Same solution, same contracts; useful for long-running work isolation |

See [recovery and checkpointing](orchestration/recovery-and-checkpointing.md) for how lease ownership behaves across both modes and [deployment model](../../operations/deployment-model.md) for operational details.

## 8. Solution layout

The documentation maps onto the existing solution:

```text
src/
  Hosts/Hoshiv.Host/            All-in-One host: modules, REST API, Blazor UI, background pump
  Hosts/Hoshiv.Worker/          Optional split-host worker: pump, outbox dispatch, recovery
  UI/Hoshiv.UI/                 Blazor Web App (calls application contracts in-process)
  BuildingBlocks/
    Hoshiv.Primitives/
    Hoshiv.Messaging/
  Modules/
    Agents/        Hoshiv.Agents.{Domain,Application,Contracts,Infrastructure}
    Orchestration/ Hoshiv.Orchestration.{Domain,Application,Contracts,Infrastructure}
    Conversations/ Hoshiv.Conversations.{Domain,Application,Contracts,Infrastructure}
    Models/ Knowledge/ Retrieval/ Tools/ Governance/ Identity/ Organizations/ Observability/
tests/
  Hoshiv.UnitTests/  Hoshiv.IntegrationTests/  Hoshiv.ArchitectureTests/  Hoshiv.EndToEndTests/
```

Layer rules are fixed by [module boundaries §4](../../architecture/module-boundaries.md): Domain references primitives only; Application depends on its own Domain plus other modules' Contracts; only Infrastructure may reference EF Core or provider SDKs; Contracts never expose EF Core, `DbContext` or `IQueryable`.

The solution skeleton and its inter-project references are in place (`Hoshiv.sln`, 53 projects, builds clean). Per [phase-zero-plan](../../phase-zero-plan.md) P0.6 this skeleton is a **structural scaffold only**: it contains no feature code, no EF Core mappings and no migrations. The first implementation work is sequenced in [ARCHITECTURE-REVIEW](ARCHITECTURE-REVIEW.md) §9.

## 9. What is fixed and what is proposed

| Item | Status | Source |
|---|---|---|
| Module ownership split | **Fixed** | Project brief and [module boundaries](../../architecture/module-boundaries.md) |
| Governance is the only decision-maker | **Fixed** | [Governance contracts](../../modules/governance/contracts.md) |
| No cross-module FKs, one DbContext per module | **Fixed** | [ADR-0004](../../architecture/adr/0004-database-and-module-ownership.md) |
| Local-first, provider-independent models | **Fixed** | [ADR-0003](../../architecture/adr/0003-runtime-abstraction.md), [ADR-0005](../../architecture/adr/0005-local-first-and-offline.md) |
| Ownership and visibility model | Proposed | [ADR-015](../../architecture/adr/ADR-015-agent-ownership-and-visibility.md) |
| Immutable integer versioning with content hash | Proposed | [ADR-016](../../architecture/adr/ADR-016-immutable-agent-versioning.md) |
| Session pins configuration, never permissions | Proposed | [ADR-017](../../architecture/adr/ADR-017-session-snapshot-semantics.md) |
| On-behalf-of execution identity | Proposed | [ADR-018](../../architecture/adr/ADR-018-execution-identity-and-on-behalf-of-authorization.md) |
| Controlled ReAct engine | Proposed | [ADR-019](../../architecture/adr/ADR-019-react-engine.md) |
| Durable leasing and checkpointing | Proposed | [ADR-020](../../architecture/adr/ADR-020-durable-execution-leasing-and-checkpointing.md) |
| Tool invocation and idempotency | Proposed | [ADR-021](../../architecture/adr/ADR-021-tool-invocation-and-idempotency.md) |
| Delegation with attenuation | Proposed | [ADR-022](../../architecture/adr/ADR-022-multi-agent-delegation-with-attenuation.md) |
| Human approval | Proposed | [ADR-023](../../architecture/adr/ADR-023-human-approval.md) |
| Split trace storage | Proposed | [ADR-024](../../architecture/adr/ADR-024-execution-trace-storage.md) |
| One active turn per session | Proposed | [ADR-025](../../architecture/adr/ADR-025-conversation-turn-concurrency.md) |
| SSE as durable-state projection | Proposed | [ADR-026](../../architecture/adr/ADR-026-streaming-strategy.md) |
| Capabilities are not permissions | Proposed | [ADR-027](../../architecture/adr/ADR-027-agent-capability-model.md) |

Open questions and conflicts are collected in [ARCHITECTURE-REVIEW.md](ARCHITECTURE-REVIEW.md).

## 10. Terminology

The following terms are used with exactly these meanings across every document in this package.

| Term | Definition |
|---|---|
| **Organization** | The tenant boundary. Never called a tenant in code or documentation. |
| **Agent Version** | Immutable published snapshot of agent configuration, identified by `AgentId` plus `VersionNumber`. |
| **Draft** | The single editable version under construction for an agent. |
| **Session** | A Conversations aggregate representing one conversation; owns messages and pins an agent version. |
| **Execution** | One Orchestration run of one agent version, optionally bound to a session. |
| **Turn** | One user message and the executions it produces. At most one active turn per session. |
| **Step** | One persisted unit of work within an execution (model call, tool call, retrieval, delegation, checkpoint). |
| **Capability** | A platform-owned declarative code stating what an agent is configured to attempt. Not a permission. |
| **Permission** | A platform-owned Governance permission code authorizing an action for a subject. |
| **Decision** | A Governance authorization result, referenced by `DecisionId`. |
| **Checkpoint** | An enforcement point identified CP-01 to CP-16 where a decision is required. |
| **Execution identity** | The effective human principal plus agent, version and execution context of a run. |
| **Lease** | Time-bounded ownership of an execution by a worker, guarded by a fencing token. |
| **Knowledge snapshot** | The retrieval scope pinned at session creation. Not a grant. |
| **Untrusted data** | User input, retrieved content and tool output, always delimited and never merged into instructions. |
