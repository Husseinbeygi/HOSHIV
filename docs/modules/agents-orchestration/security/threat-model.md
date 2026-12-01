# Agents & Orchestration Threat Model

Status: normative for the Agents & Orchestration work package. This document is **scoped to the agent and orchestration surfaces**. It deliberately does not repeat the platform threat model; it extends it.

| Platform document | Covers | Relationship to this document |
|---|---|---|
| [Platform threat model](../../../security/threat-model.md) | Assets, trust boundaries, cross-cutting threats (OIDC confusion, credential leakage, document parsing, SSRF baseline, offline dependency) | Parent. Threats already controlled there are referenced, not restated |
| [Security architecture](../../../security/security-architecture.md) | Security objectives, identity, classification, egress, invariants | Parent. This document adds execution-specific attack surface |
| This document | Threats that exist **because** the platform plans, delegates, retrieves and calls tools autonomously | Child |

Reading order for a reviewer: section 2 (attack surface), section 3 (STRIDE register), section 4 (controls to ADRs), section 5 (residual risk), section 6 (testing).

## 1. Scope, assets and actors

### 1.1 In scope

The Agents module (definition, versions, capabilities, publish), the Orchestration module (execution state machine, ReAct loop, tool coordination, delegation, approval, recovery, trace) and the Conversations module to the extent that it carries untrusted content into an execution.

### 1.2 Out of scope (owned elsewhere)

Model runtime internals, provider SDK trust, tool adapter network egress implementation, document parsing, authentication protocol handling, PostgreSQL hardening, and the Governance PDP's internal policy algorithm. Those are referenced by ID from the platform threat model or from the owning module.

### 1.3 Assets specific to this surface

| # | Asset | Why an agent platform makes it distinctive |
|---|---|---|
| A1 | Agent version integrity (instructions, bindings, capabilities) | A version is the unit of reproducibility; tampering silently changes what every future execution does |
| A2 | Effective user authority at execution time | The agent acts for a human; the mapping must not be forgeable |
| A3 | Tool execution authority and destination reach | Tool calls are side effects on external systems |
| A4 | Retrieved content entering the model context | The model context is a disclosure boundary |
| A5 | Permission decisions and their evidence | Accountability for autonomous action |
| A6 | Execution budgets (tokens, cost, iterations, duration) | Runaway execution is a denial of service against the operator's wallet and capacity |
| A7 | Execution state durability (lease, fencing, checkpoints) | Crash recovery must not duplicate side effects |
| A8 | Delegation graph and depth | Fan-out amplification |
| A9 | Approval evidence and fingerprint binding | Human decision integrity |
| A10 | Secure execution records and trace payloads | Secondary breach if over-exposed |
| A11 | Conversation history | Confidentiality and cross-user leakage |

### 1.4 Actors

| Actor | Trust | Capability |
|---|---|---|
| Anonymous network client | Untrusted | Can reach public endpoints only |
| Authenticated user (any organization) | Untrusted for cross-organization purposes | Holds a valid session for organization X |
| Organization member with `agent.create` | Partially trusted | Can author agents |
| Organization administrator | Trusted for configuration, **not** for business data | Can publish, share, administer |
| Platform administrator | Trusted for platform configuration, **not** for organization business data | Platform-scoped |
| Worker process (Split Host) | Infrastructure | Can perform leased work only |
| Model runtime / external provider | **Untrusted** | Produces content; cannot authorize |
| Tool endpoint / third-party service | **Untrusted** | Returns content; may be attacker-controlled |
| Retrieved document author | **Untrusted** | Fully controls document content |
| Malicious or careless agent author | Untrusted for intent | Can write instructions and select tools |
| Operator with database access | Partially trusted | Bypasses application controls (residual risk) |

## 2. Trust boundaries and attack surface

```mermaid
flowchart LR
    subgraph "Untrusted zone"
        U["Browser client"]
        D["Uploaded documents"]
        M["Model runtime or provider"]
        T["Tool endpoints"]
    end
    subgraph "Platform trust boundary"
        API["REST API and Blazor UI"]
        AG["Agents module"]
        CO["Conversations module"]
        OR["Orchestration module"]
        GO["Governance PDP"]
        TO["Tools module"]
        RE["Retrieval module"]
    end
    subgraph "Data boundary"
        PG["PostgreSQL schemas"]
        TE["Telemetry and secure trace"]
    end
    U -->|"TB-1"| API
    D -->|"TB-2"| RE
    API --> AG
    API --> CO
    CO --> OR
    AG --> OR
    OR -->|"TB-3"| GO
    OR -->|"TB-4"| RE
    RE -->|"TB-5"| M
    OR -->|"TB-6"| M
    OR -->|"TB-7"| TO
    TO -->|"TB-8"| T
    OR --> PG
    OR --> TE
```

| Id | Boundary | Crossing content | Primary control |
|---|---|---|---|
| TB-1 | Client to API | Credentials, DTOs, `Idempotency-Key`, cursors | Authentication, server-resolved identity, input validation |
| TB-2 | Document ingest to Retrieval | Untrusted text and metadata | Classification, ACL metadata, parser isolation (Knowledge) |
| TB-3 | Orchestration to Governance | Authorization requests and decisions | Trusted contract; PEP only; fail closed |
| TB-4 | Orchestration to Retrieval | Query intent and candidate scope | Per-candidate authorization before context (CP-10) |
| TB-5 | Retrieval to model | Authorized chunks only | ACL filtering before assembly |
| TB-6 | Orchestration to model | Full prompt assembly, including untrusted parts | Egress classification (CP-09, CP-12), part model |
| TB-7 | Orchestration to Tools | Validated arguments | Schema validation, CP-11, destination policy |
| TB-8 | Tools to external endpoint | Outbound request with data | `data.external.transmit`, SSRF checks |

## 3. STRIDE register

Each row is a threat specific to autonomous agent execution. "Existing platform control" names the parent document's control; the remaining rows are new to this package.

Severity is assessed for the platform's MVP scope: **H** = cross-organization disclosure, unauthorized external side effect, or execution forgery; **M** = within-organization disclosure, availability, or cost; **L** = limited impact.

### 3.1 Spoofing

| Id | Threat | Sev | Attack path | New control | Owner | CP | ADR | Scenario |
|---|---|---|---|---|---|---|---|---|
| S-1 | An execution runs as a different user than the initiator | H | Forge a `UserId`/`MembershipId` in the start request so the agent acts with broader authority | `ExecutionIdentity` components are server-resolved only; body-supplied identity fields are ignored; request builder rejects worker/agent as subject | Orchestration | CP-04 | [ADR-018](../../../architecture/adr/ADR-018-execution-identity-and-on-behalf-of-authorization.md) | TS-02, TS-03 |
| S-2 | The worker impersonates a user to authorize side effects | H | Worker credential used to fill `UserId` | Request builder structurally excludes the worker identity; worker holds no business permissions | Orchestration | CP-09, CP-11 | [ADR-018](../../../architecture/adr/ADR-018-execution-identity-and-on-behalf-of-authorization.md) | TS-13 |
| S-3 | An agent executes under its creator's authority | H | Publish an agent whose execution inherits creator rights | No creator inheritance; execution authorized for the *runner*; capability gate at publish | Agents, Orchestration | CP-04 | [ADR-027](../../../architecture/adr/ADR-027-agent-capability-model.md) | TS-11 |
| S-4 | A child execution claims a different identity than its parent | H | Delegation rebinds the effective user | Child inherits parent `ExecutionIdentity` unchanged (D-1) | Orchestration | Delegation step | [ADR-022](../../../architecture/adr/ADR-022-multi-agent-delegation-with-attenuation.md) | TS-11 |
| S-5 | Approval decision attributed to the wrong human | H | Replay or forge an approval | Approval bound to approver session, execution, step and argument fingerprint; model and initiator excluded | Orchestration | CP-13 | [ADR-023](../../../architecture/adr/ADR-023-human-approval.md) | TS-18, TS-21 |
| S-6 | Duplicate start request creates a second execution | M | Retry without idempotency | `Idempotency-Key` required on execution start and message send | Orchestration | CP-04 | [ADR-026](../../../architecture/adr/ADR-026-streaming-strategy.md) | TS-09 |

### 3.2 Tampering

| Id | Threat | Sev | Attack path | New control | Owner | CP | ADR | Scenario |
|---|---|---|---|---|---|---|---|---|
| T-1 | A published agent version is modified | H | Direct update of a published row or a bypass through the API | Immutability enforced in application **and** a trigger rejecting content-column updates on non-draft rows; content hash verified at publish | Agents | CP-15 | [ADR-016](../../../architecture/adr/ADR-016-immutable-agent-versioning.md) | TS-01 |
| T-2 | A running execution switches version mid-flight | H | Update the agent while a session is active | Version pinned at execution start; pin mismatch is a failure, not a silent fallback | Orchestration | CP-04 | [ADR-017](../../../architecture/adr/ADR-017-session-snapshot-semantics.md) | TS-01, TS-30 |
| T-3 | Tool arguments substituted after approval | H | Change arguments between approval and execution | Argument fingerprint bound to the approval; mismatch invalidates it | Orchestration | CP-13 | [ADR-023](../../../architecture/adr/ADR-023-human-approval.md) | TS-21 |
| T-4 | Untrusted content merged into instruction layers | H | Injected document text becomes an instruction segment | Closed set of instruction-capable segments; structural part model | Orchestration | — | [ADR-019](../../../architecture/adr/ADR-019-react-engine.md) | TS-27 |
| T-5 | Delimiter escape | M | Document contains closing delimiter and appends text | Deterministic escaping of delimiter-like sequences in data parts | Orchestration | — | [ADR-019](../../../architecture/adr/ADR-019-react-engine.md) | TS-07 |
| T-6 | Lease hijack / stale worker write | H | A worker whose lease expired writes a step result | Fencing token predicate on every step write | Orchestration | — | [ADR-020](../../../architecture/adr/ADR-020-durable-execution-leasing-and-checkpointing.md) | TS-08 |
| T-7 | Step duplication on retry | M | Retry writes the same step twice with side effects | Unique `(execution_id, step_sequence)` and deterministic `InvocationKey`; non-idempotent tools not auto-retried | Orchestration | CP-11 | [ADR-021](../../../architecture/adr/ADR-021-tool-invocation-and-idempotency.md) | TS-17 |
| T-8 | Idempotency record reuse across principals | M | Reusing a key to read another user's execution result | Idempotency scoped by subject, route and request hash | Orchestration | — | Proposed, see section 7 | TS-09 |
| T-9 | Trace records are mutated after the fact | M | Update a secure record to hide a denial | Append-only steps; references to Governance decisions; write-time redaction | Orchestration | CP-14 | [ADR-024](../../../architecture/adr/ADR-024-execution-trace-storage.md) | TS-24 |
| T-10 | Budget ledger tampering to bypass limits | M | Delete or edit ledger rows | Append-only ledger; authoritative summary on the execution row; corrections are compensating entries | Orchestration | — | [ADR-019](../../../architecture/adr/ADR-019-react-engine.md) | TS-12 |

### 3.3 Repudiation

| Id | Threat | Sev | Attack path | New control | Owner | CP | ADR | Scenario |
|---|---|---|---|---|---|---|---|---|
| R-1 | An execution denies that a denied action was attempted | M | No record of a blocked tool call | Denials persisted as steps with `DecisionId` and reason code | Orchestration | CP-11 | [ADR-024](../../../architecture/adr/ADR-024-execution-trace-storage.md) | TS-05 |
| R-2 | A human claims they never approved | M | No approver identity recorded | Approver identity, timestamp, decision id, preview hash stored | Orchestration | CP-13 | [ADR-023](../../../architecture/adr/ADR-023-human-approval.md) | TS-18 |
| R-3 | The SAP can honestly say "the model decided" | H | Autonomous action with no accountable human | `ScheduledAutomation` requires `ResponsibleUserId`; policy purpose recorded | Orchestration | CP-04 | [ADR-018](../../../architecture/adr/ADR-018-execution-identity-and-on-behalf-of-authorization.md) | TS-03 |
| R-4 | Publish or share claimed by a different actor | M | Authorship ambiguity across versions | Lifecycle events record actor, timestamp, content hash; shares reference grant ids | Agents | CP-15 | [ADR-016](../../../architecture/adr/ADR-016-immutable-agent-versioning.md) | TS-01 |

### 3.4 Information disclosure

| Id | Threat | Sev | Attack path | New control | Owner | CP | ADR | Scenario |
|---|---|---|---|---|---|---|---|---|
| I-1 | Unauthorized chunk enters the model context | H | Retrieval returns a chunk from another organization or above clearance | Per-candidate authorization before assembly; tests assert the **actual** model input | Retrieval, Orchestration | CP-10 | ADR-0007(../../../architecture/adr/0007-governance-enforcement.md) | TS-25 |
| I-2 | Injection exfiltrates data through a tool argument | H | Injected instruction causes a call with internal data to an attacker endpoint | `tool.invoke` + `data.external.transmit` per call; destination allow-list | Governance, Tools | CP-11, CP-12 | [ADR-021](../../../architecture/adr/ADR-021-tool-invocation-and-idempotency.md) | TS-07, TS-14 |
| I-3 | Internal data sent to a remote model | H | Aggregate classification above route permission | Egress pre-check on aggregate classification before any byte leaves | Governance | CP-09, CP-12 | ADR-0007(../../../architecture/adr/0007-governance-enforcement.md) | TS-14 |
| I-4 | Cross-organization access via a shared or public agent | H | Public agent resolves resources in another organization | `Public` visibility never implies public knowledge or tools; every resource re-authorized in its own organization | Agents, Orchestration | CP-10, CP-11 | [ADR-015](../../../architecture/adr/ADR-015-agent-ownership-and-visibility.md) | TS-22 |
| I-5 | Trace payload over-exposure | M | Operator with telemetry access reads prompts | Secure records separate from telemetry; payload read requires `orchestration.trace.read` | Orchestration | CP-14 | [ADR-024](../../../architecture/adr/ADR-024-execution-trace-storage.md) | TS-24 |
| I-6 | Streaming frame leaks content the final state redacts | M | Frames generated from unredacted in-memory state | Frames are projections of redacted persisted state | Orchestration | CP-06 | [ADR-026](../../../architecture/adr/ADR-026-streaming-strategy.md) | TS-24 |
| I-7 | Error messages echo secrets into logs | M | Tool error contains a token | Redaction at write time applies to error text, not only to output | Orchestration | CP-14 | [ADR-024](../../../architecture/adr/ADR-024-execution-trace-storage.md) | TS-24 |
| I-8 | Existence probing via differentiated errors | L | Timing or status differences reveal foreign resources | Non-enumerating deny responses; uniform timing on the PEP path | All PEPs | CP-02, CP-05 | — | TS-22 |
| I-9 | Private agent readable by a non-owner | H | Visibility ignored by a module-side filter | Visibility is a PDP input; module never filters | Agents | CP-02 | [ADR-015](../../../architecture/adr/ADR-015-agent-ownership-and-visibility.md) | TS-23 |
| I-10 | Conversation history read by a non-participant | H | Direct session id guessing | History permission; non-enumerating denials | Conversations | CP-16 | [ADR-017](../../../architecture/adr/ADR-017-session-snapshot-semantics.md) | TS-22 |

### 3.5 Denial of service

| Id | Threat | Sev | Attack path | New control | Owner | CP | ADR | Scenario |
|---|---|---|---|---|---|---|---|---|
| D-1 | Runaway ReAct loop | M | Model keeps proposing tool calls | Code-enforced `MaxIterations` 12, `MaxToolCalls` 24, `MaxExecutionDuration` 300 s | Orchestration | — | [ADR-019](../../../architecture/adr/ADR-019-react-engine.md) | TS-12 |
| D-2 | Cost exhaustion via a compromised or looped agent | M | Metered model usage drained | Token and cost budgets, reservation before the call | Orchestration | CP-09 | [ADR-019](../../../architecture/adr/ADR-019-react-engine.md) | TS-12 |
| D-3 | Delegation fan-out amplification | M | Chain of child executions | Declared targets only, `MaxDelegationDepth` 3 (hard cap 5), shared budget pool | Orchestration | Delegation step | [ADR-022](../../../architecture/adr/ADR-022-multi-agent-delegation-with-attenuation.md) | TS-11 |
| D-4 | Context stampede | M | Oversized tool output floods the window | Output size caps, truncation with classification recorded | Orchestration, Tools | CP-11 | [ADR-021](../../../architecture/adr/ADR-021-tool-invocation-and-idempotency.md) | TS-28 |
| D-5 | Approval-queue flooding stalls executions | M | Many high-impact calls awaiting approval | Approval expiry 24 h; backlog visible as an operational metric | Orchestration | CP-13 | [ADR-023](../../../architecture/adr/ADR-023-human-approval.md) | TS-21 |
| D-6 | Lease starvation / worker monopoly | L | One worker claims all leases | Lease duration and heartbeat; fair claiming | Orchestration | — | [ADR-020](../../../architecture/adr/ADR-020-durable-execution-leasing-and-checkpointing.md) | TS-08 |
| D-7 | PDP latency amplified per stage | M | Many checkpoints per iteration | Bounded PDP timeout, fail closed | Orchestration | All X | ADR-0007(../../../architecture/adr/0007-governance-enforcement.md) | TS-13 |

### 3.6 Elevation of privilege

| Id | Threat | Sev | Attack path | New control | Owner | CP | ADR | Scenario |
|---|---|---|---|---|---|---|---|---|
| E-1 | Capability treated as permission | H | Agent declares `cap:data.query.live` and is believed to hold the underlying permission | Capabilities are a narrowing gate only; PDP remains the only Allow | Orchestration | CP-11 | [ADR-027](../../../architecture/adr/ADR-027-agent-capability-model.md) | TS-26 |
| E-2 | Delegation escalation | H | Child agent with broader authority invoked by a narrow parent | Authority intersection; per-delegation authorization | Orchestration | Delegation step | [ADR-022](../../../architecture/adr/ADR-022-multi-agent-delegation-with-attenuation.md) | TS-11 |
| E-3 | Injection-driven tool escalation | H | Injected content requests a tool the user cannot use | Tool exposure restricted to the pinned version; per-call PDP | Orchestration | CP-11 | [ADR-021](../../../architecture/adr/ADR-021-tool-invocation-and-idempotency.md) | TS-06, TS-07 |
| E-4 | Self-approval | H | Initiator approves their own high-impact call | Approver must differ from initiator unless policy permits | Orchestration | CP-13 | [ADR-023](../../../architecture/adr/ADR-023-human-approval.md) | TS-18 |
| E-5 | Stale permission reused after revocation | H | Long execution keeps acting after role removal | No decision cache; revalidation per checkpoint; authorization epoch detector | Orchestration | All X | [ADR-018](../../../architecture/adr/ADR-018-execution-identity-and-on-behalf-of-authorization.md) | TS-02, TS-03 |
| E-6 | Share used as an ACL bypass | H | Share grants more than read/execute | Only `agent.read` and `agent.execute` are shareable; grants cannot bypass membership or mandatory policies | Agents, Governance | CP-03 | [ADR-015](../../../architecture/adr/ADR-015-agent-ownership-and-visibility.md), [ADR-013](../../../architecture/adr/ADR-013-role-assignment-scopes.md) | TS-22 |
| E-7 | Organization actor modifies a platform-owned agent | H | Organization-scope permission applied to a platform resource | Agents rejects before the PDP (defense in depth); PDP is authoritative | Agents | CP-03 | [ADR-015](../../../architecture/adr/ADR-015-agent-ownership-and-visibility.md) | TS-22 |
| E-8 | Model-generated code executed in the host | H | A "code tool" runs model output | No code-execution tool exists in V1; rejected by design | Orchestration | — | ADR-0007(../../../architecture/adr/0007-governance-enforcement.md) | TS-15 |
| E-9 | Retired version still executable | M | Session pinned to a retired version keeps starting executions | New executions rejected for `Retired` versions; in-flight continue | Agents, Orchestration | CP-04 | [ADR-016](../../../architecture/adr/ADR-016-immutable-agent-versioning.md) | TS-29 |
| E-10 | Fail-open on PDP outage | H | Governance unavailable, code proceeds | No offline allow cache; deny with typed reason | All PEPs | All | ADR-0007(../../../architecture/adr/0007-governance-enforcement.md) | TS-13 |

## 4. Control-to-ADR cross-reference

| Control family | Defined in | Enforced at |
|---|---|---|
| Execution identity and on-behalf-of evaluation | [ADR-018](../../../architecture/adr/ADR-018-execution-identity-and-on-behalf-of-authorization.md), [execution-identity.md](execution-identity.md) | CP-04, CP-07..CP-14 |
| Immutable versioning and publish gate | [ADR-016](../../../architecture/adr/ADR-016-immutable-agent-versioning.md) | CP-15 |
| Ownership and visibility | [ADR-015](../../../architecture/adr/ADR-015-agent-ownership-and-visibility.md) | CP-01, CP-02, CP-03 |
| Session snapshot semantics (pin, never freeze permission) | [ADR-017](../../../architecture/adr/ADR-017-session-snapshot-semantics.md) | CP-04, CP-16 |
| Code-driven ReAct loop and limits | [ADR-019](../../../architecture/adr/ADR-019-react-engine.md) | Stages 1..14 |
| Durability, lease and fencing | [ADR-020](../../../architecture/adr/ADR-020-durable-execution-leasing-and-checkpointing.md) | Step writes |
| Tool invocation contract and idempotency | [ADR-021](../../../architecture/adr/ADR-021-tool-invocation-and-idempotency.md) | CP-11, CP-12 |
| Delegation with attenuation | [ADR-022](../../../architecture/adr/ADR-022-multi-agent-delegation-with-attenuation.md) | Delegation step |
| Human approval | [ADR-023](../../../architecture/adr/ADR-023-human-approval.md) | CP-13 |
| Trace separation and redaction | [ADR-024](../../../architecture/adr/ADR-024-execution-trace-storage.md) | CP-14 |
| One active turn per session | [ADR-025](../../../architecture/adr/ADR-025-conversation-turn-concurrency.md) | CP-16 |
| SSE as a projection of durable state | [ADR-026](../../../architecture/adr/ADR-026-streaming-strategy.md) | CP-05, CP-06 |
| Capabilities are not permissions | [ADR-027](../../../architecture/adr/ADR-027-agent-capability-model.md) | Publish, stage 9 |
| Deterministic enforcement at every boundary | ADR-0007(../../../architecture/adr/0007-governance-enforcement.md) | All checkpoints |
| Deny-overrides and default deny | [ADR-010](../../../architecture/adr/ADR-010-deny-overrides.md) | PDP |

## 5. Threats accepted or deferred

| Id | Threat | Decision | Rationale | Re-evaluation trigger |
|---|---|---|---|---|
| X-1 | Compromised host or database operator bypasses application controls | Accepted | Documented platform residual risk; application-level controls cannot defend against a fully compromised host | Any move to multi-tenant hosting |
| X-2 | Agent author writes malicious trusted instructions | Accepted with controls | Instructions are trusted by provenance; publish authorization, immutable versions and diff review are the controls | A validated requirement for third-party agent marketplaces |
| X-3 | Injection produces a *permitted but undesirable* action | Accepted with controls | Authorization answers authority, not desirability; approval gates, budgets and audit are the mitigations | A validated requirement for semantic intent checks |
| X-4 | Classifier-based injection detection | Deferred | Probabilistic; cannot be a security boundary | Only as an advisory signal, never as a control |
| X-5 | Code-execution tool | Deferred, out of V1 | Sandboxing is a separate security domain | A validated requirement plus an isolation design |
| X-6 | Cross-organization agent sharing | Deferred | Governance defers cross-org sharing | Governance adds a sharing subject type |

## 6. Testing of this threat model

Every threat row names at least one scenario. The mandatory set is `TS-01`..`TS-14`; additional allocated scenarios are cited by id. Each scenario must assert a code-enforced outcome: a denial, a status transition, a persisted record, or the **actual model input** — never an observed model behaviour.

| Test class | Threats covered | Layer |
|---|---|---|
| Architecture tests over call sites (no worker/agent as subject) | S-1, S-2, E-10 | Architecture |
| Governance integration with fault injection | S-1, E-5, E-10 | Integration |
| Publish and immutability | T-1, T-2, E-9 | Integration |
| Lease and crash injection | T-6, T-7, D-6 | Integration |
| Captured model input assertions | I-1, T-4, T-5 | Integration |
| Recording tool adapter | I-2, E-3, D-4 | Integration |
| Egress recorder | I-3 | Integration |
| Approval state machine | S-5, T-3, E-4 | Integration |
| Delegation attenuation | S-4, E-2, D-3 | Integration |
| Redaction at write time | I-5, I-6, I-7, R-1 | Integration |
| Cross-organization negative matrix | I-4, I-9, I-10, E-6, E-7, I-8 | Integration |

## 7. Proposed decisions

| # | Decision | Rationale | Open question |
|---|---|---|---|
| TM-P1 | Idempotency records scoped by `(subject, route, key)` and the request body hash | Prevents cross-principal replay of a stored response | Whether the scope should include the organization only, or subject and organization both |
| TM-P2 | Non-enumerating denials: uniform 404 for resources that exist but are not readable | Prevents existence probing across organizations | Whether administrators receive a distinguishable 403 for supportability |
| TM-P3 | The authorization epoch is a detector, not a bypass | Catching revocation that a permission evaluation alone would miss | Whether epoch checks add an extra PDP round trip or rely on cached subject version |
| TM-P4 | Secure records retained 90 days, trace index 30 days | Balances forensic need against exposure | Whether high-criticality executions need a longer retention class |

## 8. Related documents

- [Execution identity](execution-identity.md), [authorization checkpoints](authorization-checkpoints.md), [prompt injection defence](prompt-injection-defense.md).
- [Platform threat model](../../../security/threat-model.md), [security architecture](../../../security/security-architecture.md), [governance authorization](../../../security/governance-authorization.md).
- [Governance policy model](../../governance/policy-model.md), [Governance contracts](../../governance/contracts.md).
- [Test scenarios](../testing/test-scenarios.md), [test strategy](../testing/test-strategy.md).
- [Deployment model](../../../operations/deployment-model.md), [MVP scope](../../../product/mvp-scope.md).
