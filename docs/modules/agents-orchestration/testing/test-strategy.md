# Agents and Orchestration — Test Strategy

> Status: **Proposed**. Companion to [test scenarios](test-scenarios.md). Layer names, doubles policy, fixtures and CI stages are binding for implementation once this package is approved.

## 1. Purpose and scope

This document defines how the Agents module and the Orchestration module are verified: which behaviours are tested at which layer, which dependencies may be replaced by test doubles and which may never be, what fixtures the tests share, and how the pipeline gates a release.

It does not restate the behaviour under test. Behaviour is defined by [agents domain model](../agents/domain-model.md), [orchestration domain model](../orchestration/domain-model.md), [execution lifecycle](../orchestration/execution-lifecycle.md), [ReAct engine](../orchestration/react-engine.md), [tool invocation](../orchestration/tool-invocation.md), [multi-agent coordination](../orchestration/multi-agent-coordination.md), [recovery and checkpointing](../orchestration/recovery-and-checkpointing.md), [human approval](../orchestration/human-approval.md) and the security package. This document defines only how each of those statements is proven.

### 1.1 What is being proven

| Claim | Proven by |
|---|---|
| The Agents module cannot execute and Orchestration cannot define policy | Architecture tests (§ 6.4) |
| An agent is never an authorization subject; every side effect is authorized on behalf of the effective human principal | Governance integration tests (§ 6.5), TS-05, TS-11 |
| Every hard limit is enforced by code before the model or tool call, never by the model | Budget enforcement tests (§ 6.14), TS-12 |
| An execution survives a process crash without duplicating effects | Recovery and crash-injection tests (§ 6.11), TS-08, TS-09 |
| Untrusted content never reaches an instruction layer | Prompt-injection corpus tests (§ 6.13), TS-06, TS-07 |
| A revoked permission takes effect at the next checkpoint, not at the next session | Governance integration tests, TS-02, TS-03 |
| Nothing enters an execution record or a log that is not redacted | Observability redaction tests (§ 6.15) |

### 1.2 Non-goals

- Performance and load testing of model runtime throughput — see [runtime benchmark plan](../../../architecture/runtime-benchmark-plan.md). This document covers only bounded-latency and concurrency-correctness tests.
- Evaluation of answer quality, Persian and English retrieval faithfulness and citation adherence — a separate evaluation harness.
- Testing the Governance PDP's internal policy algorithm. Governance tests that in [Governance test strategy](../../governance/test-strategy.md). This package tests its own use of the PDP contract.
- UI rendering tests beyond the end-to-end journeys in § 6.16.
- Penetration testing of external network endpoints (tool adapters, model runtimes); covered by the Tools and Models packages against the [threat model](../../../security/threat-model.md).

## 2. Guiding principles

1. **Prove the invariant, not the implementation.** A test names the invariant it protects (a numbered invariant from the domain models, or a CP-xx checkpoint) so a failure identifies the broken promise rather than a changed method.
2. **Real engines where the risk lives.** PostgreSQL, JSON Schema validation, the Governance contract surface and the execution state machine are never substituted by hand-written doubles. The failures this package must prevent — duplicate effects, lost races, privilege escalation, stale writers — are exactly the failures a double hides.
3. **Deterministic by construction.** No wall-clock reads in production code, no unseeded randomness, no implicit timeouts in assertions. Every test that depends on time or chance obtains both from injected ports (§ 5.4).
4. **Assert the negative.** For every enforcement point the test asserts that the downstream call did not happen: the tool adapter was not invoked, the model was not called, the egress socket was not opened. Asserting only the returned error permits a broken guard that calls downstream and then denies.
5. **Assert the actual model input.** Following [ADR-0007](../../../architecture/adr/0007-governance-enforcement.md), tests for retrieval and injection inspect the exact message payload handed to the model gateway, not only the final answer.
6. **Every mandatory scenario has exactly one owning layer.** Ownership is declared in [test scenarios](test-scenarios.md); a scenario is not re-implemented at a second layer with different expectations.

## 3. Test pyramid

The distribution is deliberately bottom-heavy for rules and integration-heavy for state: the value of this module is the correctness of a durable state machine crossing several module boundaries, so the integration band is larger than a generic CRUD service would justify.

```mermaid
flowchart TB
    subgraph E2E["End to end: few, slow, one per operator journey"]
        E1["HTTP and SSE journey through Hoshiv.Host"]
    end
    subgraph INT["Integration: many, PostgreSQL container"]
        I1["Execution lifecycle, ReAct loop, tools, delegation, approval"]
        I2["Governance PEP wiring against a scripted authorization double"]
        I3["Crash, lease and recovery injection"]
        I4["Agents publishing against PostgreSQL"]
    end
    subgraph UNIT["Unit: fast, no I O"]
        U1["Domain invariants and state transition table"]
        U2["Prompt composition and template grammar"]
        U3["Injection containment, redaction rules, canonicalisation"]
    end
    subgraph ARCH["Architecture: static, dependency rules only"]
        A1["Project references, layer rules, schema isolation"]
    end

    E1 --> I1
    I1 --> U1
    I2 --> U2
    A1 -.-> I1
```

The architecture band guards the integration band: it fails the build when a production assembly violates a dependency rule that the integration suites assume.

| Band | Share of the suite (target) | Runtime budget | Blocking |
|---|---|---|---|
| Architecture | ~30 tests | under 20 s | Every pull request |
| Unit | ~55 % of tests | under 90 s | Every pull request |
| Integration | ~35 % of tests | under 12 min on a 4-core runner | Every pull request |
| End-to-end | ~6 journeys | under 6 min | Every pull request for the affected journey; nightly for the full set |

Percentages count test cases, not assertions. A single integration test may carry many assertions on persisted rows; that is expected and is not a signal to split it.

## 4. Layer matrix

Columns are the test layers defined in this document. A cell records what the layer proves for that component and, where relevant, the double in use.

| Component under test | Domain unit | Application unit | PostgreSQL integration | Architecture | Governance integration | Execution lifecycle | ReAct loop | Tool invocation | Multi-agent | Concurrency | Recovery / crash injection | Security | Prompt-injection corpus | Budget enforcement | Observability redaction | End-to-end |
|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|
| `Agent` and `AgentVersion` aggregates | the sixteen numbered invariants of [agents domain model § 5](../agents/domain-model.md), lifecycle states | publish and validate commands with a fake clock | unique `(agent_id, version_number)`, optimistic publish race, check constraints | Agents.Domain references Primitives only | publish authorization evaluated before write | a `Retired` version blocks new execution start | — | tool binding validated at publish | delegation binding validated at publish | concurrent publish yields one winner and `publish_conflict` | version pins survive recovery | `Private` visibility denies a non-owner | — | execution policy above the platform ceiling rejected | — | create, publish, run, deprecate |
| `ExecutionIdentity` and request construction | tuple equality and immutability | request builder produces the exact `AuthorizationRequest` shape | — | Contracts carry no ASP.NET Core type | worker identity never populates `UserId`; agent is `ResourceReference`, never subject | identity copied into every decision reference | — | tool authorization carries the execution resource | child identity derived from the parent | — | identity restored after crash | an agent-as-subject attempt is rejected | — | — | decision id recorded per step | — |
| Execution state machine | 11 statuses, transition table, terminal set | command handlers reject illegal transitions | conditional update `WHERE version = @expected AND status = @from AND lease_fencing_token = @token` | Domain has no infrastructure dependency | every transition that needs one obtains authorization | all legal and illegal transitions | the loop drives the transitions | the tool stage transitions | delegation transitions | two actors racing one transition: exactly one wins | lease expiry returns the execution to claimable | no transition bypasses a checkpoint | — | budget exhaustion yields `Failed` with `reason_code = budget_exhausted` | transition events are redacted | status observable over SSE |
| ReAct loop controller | iteration counter arithmetic | the 14 stages run in order with typed results | checkpoint written in the same transaction as the step row | — | stages 3 and 9 call Governance synchronously | — | full loop from context assembly to completion, and every failure exit | stage 8 schema validation, stage 9 authorization, stage 10 execution | delegation as a loop exit | repeated-signature limit | resume from the last checkpoint | — | untrusted delimiters present at stage 11 | limits checked before stage 5 and stage 10 | loop spans carry no payload | multi-turn conversation |
| `IToolInvoker` boundary | — | argument validation, size and destination checks | `tool_invocations` record and idempotency key uniqueness | — | denial happens before invocation | — | — | full invocation matrix | — | concurrent identical invocation key produces one effect | tool call interrupted mid-flight | SSRF attempts rejected before the adapter | tool output treated as data | — | the adapter is not called on deny | — |
| Delegation | depth and cycle rules | attenuation computation | child execution rows and shared budget ledger | — | `agent.delegate` evaluated per delegation | — | — | child tools run under the child scope | depth 3 default, hard cap 5, cycle detection | sibling children race the shared pool | child crash returns a typed failure | the child cannot widen scope | — | sub-budget never exceeds the parent remainder | no credential reuse across children | — |
| Approval | `ApprovalRequest` lifecycle | fingerprint computation and comparison | approval row lifecycle, one pending per step | — | approver authorized by Governance | resume path is idempotent | — | the approval gate inside the tool stage | — | two approvers race one request | approval survives a restart | the model cannot approve | — | waiting time counts against duration | approver identity in the audit projection | approve and resume |
| Lease and checkpoint infrastructure | — | pump decisions without I/O | atomic claim, fencing-token predicate, heartbeat, expiry | Infrastructure is the only layer referencing EF Core | — | — | — | — | — | two workers race; the stale writer is rejected by the database | all recovery scenarios | — | — | — | — | restart of `Hoshiv.Worker` |
| Budget ledger | dimension arithmetic | effective-limit resolution across four sources | append-only sequence and monotonic balance | — | an unreadable limit source fails closed | budget exhaustion gives a terminal status | checks before calls | — | sub-budget | concurrent increments on one execution | ledger reconciled after a crash | — | — | every dimension at the boundary and one unit past | ledger entries carry no payload | — |
| Trace and audit projection | — | redaction rules as pure functions | `execution_trace_index` content | Observability is not referenced by Domain | — | decision references present per step | — | tool destination and outcome recorded | child trace linked to the parent | — | trace repaired after a crash | — | payload columns encrypted at Internal and above | budget numbers present | no secret reaches any sink | audit fetched over the API |

**Reading rule.** An empty cell means the component is not tested at that layer by design, not that it is untested. Every component row has at least one populated cell in the unit band and at least one in the integration band.

## 5. Test-double policy

### 5.1 What may be faked

| Dependency | Double | Why substitution is safe | What the double must guarantee |
|---|---|---|---|
| Model provider and runtime | `FakeModelGateway` (§ 5.2) | Loop correctness is independent of token generation; provider adapter behaviour is tested in the Models package | Deterministic scripted responses; records every request verbatim; honours cancellation |
| Tool adapters over HTTP | `RecordingToolAdapter` | Network egress to third-party systems is not the property under test; the orchestration boundary is | Records every call with arguments and timestamp; scriptable timeout, exception, oversized or malicious output; call count is the primary assertion |
| Knowledge and retrieval | `StubRetrievalService` | Retrieval ranking is out of scope; retrieval authorization ordering is in scope and is asserted through the model input | Returns only a scripted authorized candidate set; records the authorization calls it received |
| Model capability discovery and routing | `ScriptedModelCatalog` | Routing quality is a benchmark concern ([ADR-0003](../../../architecture/adr/0003-runtime-abstraction.md)) | Can report a profile as unavailable, capability-mismatched or retired |
| Governance PDP, only in Orchestration and Agents tests | `ScriptedAuthorizationService` (§ 5.3) | The PDP algorithm is Governance's to test; this package tests that its PEP calls are correct, ordered and fail closed | Implements the real `IAuthorizationService` signature; returns only genuine `AuthorizationDecision` values; scriptable delay, failure and `Indeterminate` |
| Outbox dispatch and messaging | `InMemoryOutbox` from `Hoshiv.Testing` | At-least-once delivery is proven by the `Hoshiv.Outbox` suite; this package only needs the ordering that its own retry tests assume | Preserves insertion order and idempotency keys |
| Clock | `TestClock` (§ 5.4) | Wall-clock assertions are non-deterministic | Monotonic, settable, shared within a test host |
| Randomness | Seed per test, echoed in the failure message | Unseeded jitter and backoff make failures irreproducible | Jitter and backoff derive only from the injected random source |
| Identity and Organizations | `StubPrincipalContext`, `StubMembershipQuery` | Authentication is not this module's boundary; membership validity re-check is | Can revoke a membership or deactivate a user mid-test and have the next call observe it |

### 5.2 `FakeModelGateway`

The fake is the single most important double in this suite: the loop's behaviour is defined by what the model is asked and what it returns. It implements the Models contract, not a bespoke test interface.

```csharp
public interface IFakeModelGateway
{
    void ThenRespond(FakeCompletion completion);
    void ThenToolCall(string toolName, string argumentsJson, string? callId = null);
    void ThenFail(FakeModelFault fault);
    void ThenHangUntilCancelled();
    void ThenReportTokenUsage(int inputTokens, int outputTokens);

    IReadOnlyList<RecordedModelRequest> Requests { get; }
    int CallCount { get; }
}

public sealed record RecordedModelRequest(
    Guid ModelProfileVersionId,
    IReadOnlyList<PromptSegment> Segments,
    string? ToolCatalogDigest,
    int ReservedOutputTokens,
    string CorrelationId);

public sealed record PromptSegment(
    PromptSegmentKind Kind,      // Instruction, SystemPolicy, UntrustedData, ToolResult
    string Label,
    string Content,
    ClassificationLevel Classification);
```

Mandatory properties of the fake:

1. **Segments, not a prompt string.** The fake receives structured message parts. A test asserts that an injected document arrived as `UntrustedData` with its label and never as `Instruction`.
2. **Scripted tool calls.** `ThenToolCall` emits a tool-call intent shaped exactly like a real provider response; the loop must treat it as an untrusted request.
3. **Verbatim request capture.** `Requests` is the assertion surface for [ADR-0007](../../../architecture/adr/0007-governance-enforcement.md) and the surface that proves the fake was not called when authorization denied.
4. **Cancellation honoured.** `ThenHangUntilCancelled` blocks on the cancellation token and never swallows it, so duration and cancellation tests are real.
5. **No hidden defaults.** A script with an unplanned call throws rather than returning a default completion; an unexpected extra model call is a test failure, not a silent success.
6. **Explicit usage accounting.** `ThenReportTokenUsage` supplies deterministic token counts so budget tests are exact rather than approximate.

**Proposed** — the fake ships in `src/BuildingBlocks/Hoshiv.Testing` so the Orchestration, API and end-to-end suites share one implementation rather than three drifting ones. Open question: whether the end-to-end host references `Hoshiv.Testing` or swaps the gateway through configuration. Proposal: configuration swap (`Models:Provider=Fake`), which also proves the composition root can select an adapter.

### 5.3 `ScriptedAuthorizationService`

The Governance integration layer must exercise the real contract, not a convenience interface.

```csharp
// Implements the unmodified Governance contract.
public sealed class ScriptedAuthorizationService : IAuthorizationService
{
    public Task<AuthorizationDecision> EvaluateAsync(
        AuthorizationRequest request,
        CancellationToken cancellationToken);

    // Test-only surface, not part of Governance.Contracts.
    public void ThenReturn(string permissionCode, AuthorizationOutcome outcome, string reasonCode);
    public void ThenDelay(string permissionCode, TimeSpan delay);
    public void ThenThrow(string permissionCode, Exception exception);
    public IReadOnlyList<AuthorizationRequest> RecordedRequests { get; }
}
```

Rules:

- A decision is constructed only by the script from an explicit outcome. The double exposes no method returning a bare boolean, so production code cannot be written against a shape Governance does not offer.
- `Indeterminate` is scriptable and must be treated as deny by the PEP; the double does not simulate the PDP's internal translation.
- `ThenThrow` models an unavailable PDP; the PEP must fail closed and transition the execution as specified in the security package, never proceed.
- The double is not used in integration suites that test Governance itself; those instantiate the real PDP.

### 5.4 Clock and randomness

```csharp
public interface IClock
{
    DateTimeOffset UtcNow { get; }
    ITimer CreateTimer(TimeSpan dueAfter);   // used only by the pump and the watchdog
}

public interface IRandomSource
{
    double NextDouble();                     // retry jitter
}
```

- Production code obtains time only from `IClock`. An architecture test (§ 6.4) fails the build if `DateTimeOffset.UtcNow`, `DateTime.UtcNow`, `DateTime.Now`, `Random.Shared` or an unscoped `Task.Delay` appears in `Hoshiv.Agents.*` or `Hoshiv.Orchestration.*`.
- `TestClock` advances only by explicit call. A test that needs 24 h of approval expiry advances the clock; it never sleeps.
- **Cross-process clock.** Crash tests run a real second worker process. Lease expiry is evaluated by the database clock, because [ADR-020](../../../architecture/adr/ADR-020-durable-execution-leasing-and-checkpointing.md) requires NTP-synchronised workers; the test therefore asserts the database-side comparison and never relies on a shared in-process `TestClock`.
- Jitter seeds are fixed per test class and printed in the failure message, so a failure is reproducible by rerunning with the seed.

### 5.5 What must be real and is never faked

| Dependency | Why it is never faked | Where it is used |
|---|---|---|
| PostgreSQL in a Testcontainers container | Partial unique indexes, conditional updates, `ON CONFLICT DO NOTHING` and `timestamptz` behaviour are the implementation of the concurrency design ([ADR-020](../../../architecture/adr/ADR-020-durable-execution-leasing-and-checkpointing.md), [ADR-025](../../../architecture/adr/ADR-025-conversation-turn-concurrency.md)). EF Core InMemory is not a permitted substitute at any layer. | All integration suites |
| JSON Schema validation of tool input and output | Schema validation is a security control ([ADR-021](../../../architecture/adr/ADR-021-tool-invocation-and-idempotency.md)); a validating stub would make TS-05 and TS-19 vacuous | Application and integration |
| The Governance contract surface: `IAuthorizationService`, `AuthorizationRequest`, `AuthorizationDecision`, `ResourceReference`, `AuthorizationEnvironment` | The request shape is the security boundary: user, membership, permission code, resource and environment must be populated exactly. A wrapper that reduces the shape tests a different system | Governance integration |
| Execution state machine and lease pump | The state machine is the product | Execution lifecycle and recovery |
| Outbox and idempotency tables in `Hoshiv.Outbox` | At-least-once delivery with idempotent consumers is provable only against the real table | Concurrency and recovery |
| ASP.NET Core pipeline, authentication middleware and the SSE writer | CP-05 and CP-06 are enforced in the HTTP pipeline | End-to-end only |

### 5.6 Forbidden patterns

- **A mock that returns `Allow`.** A test may not construct an `AuthorizationDecision` outside `ScriptedAuthorizationService`. Any such construction is a review failure.
- **Asserting only the terminal status.** Every scenario in [test scenarios](test-scenarios.md) names at least one persisted-row assertion and, where a side effect exists, a call-count assertion.
- **Sleeping to synchronise.** Tests wait on a bounded condition poll (`await WaitUntil(...)`, 5 s default, 50 ms interval) that fails with a diagnostic dump of the execution row and its steps.
- **Testing through the UI to reach an API behaviour.** End-to-end exists for journeys, not for coverage.
- **Shared state between tests.** Each integration test class gets a fresh schema created by the migration under test; no test depends on another test's rows.

## 6. Layers in detail

Each layer states what it proves, where it lives, its fixture and its exit criterion. Test class names are illustrative and follow `<Area><Behaviour>Tests`.

### 6.1 Domain unit tests

- **Location** — `tests/Hoshiv.UnitTests/Agents/*`, `tests/Hoshiv.UnitTests/Orchestration/*`.
- **Proves** — invariants that hold without I/O: the transition table of the 11 statuses, terminal-state absorption, budget dimension arithmetic, `ContentHash` canonicalisation, depth and cycle rules, approval fingerprint composition, instruction-layer precedence.
- **Fixture** — object mothers only; no container, no container start-up cost.
- **Exit criterion** — every numbered invariant in [agents domain model](../agents/domain-model.md) and [orchestration domain model](../orchestration/domain-model.md) has at least one named test, and every illegal transition asserts a typed domain error rather than a generic exception.

### 6.2 Application unit tests

- **Location** — `tests/Hoshiv.UnitTests/Orchestration/Application/*`.
- **Proves** — handlers orchestrate the correct ports in the correct order with all I/O doubled: the publish command validates before persisting; the cancel command writes the cancellation epoch before signalling; approval resume re-authorizes before executing.
- **Exit criterion** — for each handler one test asserts the order of port calls through a recording fake, and one asserts behaviour when every port throws.

### 6.3 PostgreSQL integration tests (Testcontainers)

- **Location** — `tests/Hoshiv.IntegrationTests/Persistence/*`.
- **Fixture** — one PostgreSQL container per collection, image pinned by digest in `Directory.Packages.props`, migrations applied once per class, the `agents` and `orchestration` schemas truncated between tests.
- **Proves** — the database guarantees application code relies on: unique `(agent_id, version_number)`, unique `(execution_id, step_sequence)`, the partial unique index that enforces one active turn, the fencing-token predicate, append-only ledger sequence, `timestamptz` round-tripping and the ownership pairing check constraint.
- **Migration tests** — every migration is applied to a database seeded with the previous release's schema and the new code path is exercised (expand and contract). A migration that cannot run forward on populated data fails the build.
- **Exit criterion** — no test uses EF Core InMemory; a lint in `Hoshiv.Testing` fails the build if `UseInMemoryDatabase` appears anywhere.

### 6.4 Architecture tests

- **Location** — `tests/Hoshiv.ArchitectureTests/*`.
- **Proves** — the layer rules of [module boundaries](../../../architecture/module-boundaries.md) mechanically:
  1. `Hoshiv.Agents.Domain` and `Hoshiv.Orchestration.Domain` reference only `Hoshiv.Primitives`.
  2. Application projects reference their own Domain plus other modules' Contracts only, never another module's Infrastructure or Domain.
  3. Contracts assemblies reference no EF Core, ASP.NET Core or provider SDK.
  4. No `DbContext` or `IQueryable` surface exists in any Contracts assembly.
  5. No cross-module foreign key: inspect every entity type configuration and fail on a relationship whose other end belongs to another module's schema.
  6. No direct clock, randomness or delay API in production module code (§ 5.4).
  7. Orchestration never references `Hoshiv.Governance.Infrastructure` and never constructs an `AuthorizationDecision`.
  8. Agents never references Orchestration or `Hoshiv.Models.Infrastructure`.
- **Exit criterion** — a deliberately introduced violation makes exactly one test fail and names the offending type and file. Verified once per release by the nightly mutation run.

### 6.5 Governance integration tests

- **Location** — `tests/Hoshiv.IntegrationTests/Orchestration/Governance/*`.
- **Proves** — the PEP calls the PDP correctly and fails closed:

| Assertion | Enforcement point |
|---|---|
| The request carries `UserId` and `MembershipId` from the execution identity, never the worker identity and never an agent id | CP-04, CP-09, CP-10, CP-11, CP-12 |
| The agent appears as `ResourceReference(ResourceType = "AgentVersion", ResourceId = agentVersionId)` | CP-04 |
| `AuthorizationEnvironment.Purpose` is one of `agent.execute`, `tool.invoke`, `knowledge.retrieve`, `model.use.external`, `data.external.transmit`, `agent.delegate` | All |
| Evaluation happens before the corresponding side effect, proven by call ordering against the recording adapter | CP-09, CP-11, CP-12, CP-13 |
| A `Deny` permits no downstream call | CP-09, CP-11, CP-12 |
| `Indeterminate` is treated as deny | All |
| A PDP exception or a delay beyond the 2 s budget is treated as deny and the execution enters `Suspended`, not `Failed` | Security package |
| Every decision id the PEP received is persisted in the step's `authorization_decision_id` | Audit |

- **Fixture** — `ScriptedAuthorizationService` (§ 5.3) plus the real execution pipeline, in process.
- **Exit criterion** — for each checkpoint CP-01 to CP-16, one test asserts the request shape and one asserts fail-closed behaviour. The mapping lives in [authorization checkpoints](../security/authorization-checkpoints.md).

### 6.6 Execution lifecycle tests

- **Location** — `tests/Hoshiv.IntegrationTests/Orchestration/Lifecycle/*`.
- **Proves** — the 11-status machine against PostgreSQL: a transition is legal only from its declared sources; terminal statuses absorb; `Cancelled` is terminal; transitions are conditional updates that lose races without corrupting the row.
- **Fixture** — an execution seeded through the real start command with a model gateway scripted to complete in one call, plus `WaitForStatus(executionId, status, timeout)`.
- **Exit criterion** — the transition table is data-driven: one parameterised test enumerates every status pair and asserts the legal set is exactly the documented set. Adding a transition therefore requires updating the table in the same change.

### 6.6a Status-set conformance

- **Location** — `tests/Hoshiv.UnitTests/Orchestration/Lifecycle/*` and `tests/Hoshiv.ArchitectureTests/*`.
- **Proves** — the published 11-status contract is the only status set anywhere: the enum has exactly `Queued`, `Initializing`, `Running`, `WaitingForModel`, `WaitingForTool`, `WaitingForApproval`, `Suspended`, `Completed`, `Failed`, `Cancelled`, `TimedOut`; no persistence column, API DTO or SSE event carries any other value; budget exhaustion is represented only as `reason_code = budget_exhausted` with a limit identifier; cancellation is represented only by `cancel_requested_at` plus the cancellation epoch until observed at a stage boundary.
- **Method** — a reflection test over the enum and every DTO that serializes a status, plus a schema test that the `status` column check constraint lists exactly those eleven literals.
- **Exit criterion** — introducing a twelfth status, or serializing an internal-only state, fails a test rather than reaching a client.

### 6.7 ReAct loop tests

- **Location** — `tests/Hoshiv.IntegrationTests/Orchestration/React/*`.
- **Proves** — the ordered stages and their failure exits: a single-call completion; a two-iteration tool loop; a stage 3 denial before any model call; a stage 8 schema rejection before authorization; execution at stage 10 only after a stage 9 allow; delimiting of tool output at stage 11; loop exit at each limit; a typed parse failure of malformed model JSON.
- **Fixture** — `FakeModelGateway` scripts per test and `RecordingToolAdapter` exposing `CallCount`.
- **Exit criterion** — every stage has at least one test that fails when that stage is skipped. This is verified by the nightly mutation run, which patches the loop to skip one stage at a time and requires a corresponding failure.

### 6.8 Tool invocation tests

- **Location** — `tests/Hoshiv.IntegrationTests/Orchestration/Tools/*`.
- **Proves** — the [ADR-021](../../../architecture/adr/ADR-021-tool-invocation-and-idempotency.md) path: an unknown tool name is rejected before authorization; schema-invalid arguments never reach Governance; authorization precedes invocation; a destination outside the tool's allowlist is rejected before invocation; timeouts cancel the adapter; oversized output is truncated and flagged; a non-idempotent tool is never retried automatically; a deterministic `InvocationKey` makes a replayed step a no-op.
- **Exit criterion** — every negative test asserts `CallCount = 0` on the recording adapter. A negative test that passes with `CallCount = 1` is a test defect; the fixture enforces the zero-call invariant for tests marked as denial tests.

### 6.9 Multi-agent tests

- **Location** — `tests/Hoshiv.IntegrationTests/Orchestration/Delegation/*`.
- **Proves** — [ADR-022](../../../architecture/adr/ADR-022-multi-agent-delegation-with-attenuation.md) end to end: an undeclared target is rejected before any Governance call; a `agent.delegate` denial denies delegation; the child scope is the intersection; a child tool outside the allowlist is denied while the same tool in the parent is allowed; depth 3 accepted and depth 4 rejected by default; a cycle is rejected by the path stack; a child failure surfaces as a typed failure on the parent step; parent cancellation cancels every descendant.
- **Fixture** — two-agent and three-agent scripted topologies with per-agent scripts.
- **Exit criterion** — at least one test per numbered decision in ADR-022.

### 6.10 Concurrency tests

- **Location** — `tests/Hoshiv.IntegrationTests/Orchestration/Concurrency/*`.
- **Proves** — contended paths are deterministic: two workers racing one claim produce one owner and one lease conflict; two publishes of one agent produce one `VersionNumber` and one `publish_conflict`; two messages to one session produce one accepted turn and one 409 `session_busy`; a duplicate `Idempotency-Key` produces one execution; concurrent budget increments never exceed a limit.
- **Mechanism** — a start barrier with `Task.WhenAll`, never a sleep, and assertions on row counts rather than on timing.
- **Exit criterion** — each test runs 50 times in the nightly repetition job with zero flakes. A flake is triaged as a production concurrency defect, not a test defect.

### 6.11 Recovery and crash-injection tests

- **Location** — `tests/Hoshiv.IntegrationTests/Orchestration/Recovery/*`; process-level cases in `tests/Hoshiv.IntegrationTests/Orchestration/Recovery/Process/*` and the `recovery-process` collection in S4.
- **Proves** — durability ([ADR-020](../../../architecture/adr/ADR-020-durable-execution-leasing-and-checkpointing.md)): a restart resumes from the last committed checkpoint; a crash after a non-idempotent tool result does not re-execute the tool; a crashed worker's lease expires and the execution is re-claimed with a higher fencing token; the stale worker's write is rejected by the database.
- **Injection points** — a crash is injected only at the named boundaries of the loop's write ordering, never at arbitrary lines: after the state-transition commit, after the step insert, during the model call, after the model response arrives, before the step-result commit, during the tool call, after the tool returns, before the checkpoint commit. `CrashPoint` in `Hoshiv.Testing` raises a process-terminating fault so no in-process state can be reused.
- **Process-level cases** — a real `Hoshiv.Worker` process is started against the container, killed at a scripted point, and a second worker is started; the test asserts the final database state.
- **Exit criterion** — the crash-point inventory is a checked-in list; a new write point added to the loop without a crash test fails a fitness test that counts `CrashPoint` call sites against the inventory.

### 6.12 Security tests

- **Location** — `tests/Hoshiv.IntegrationTests/Orchestration/Security/*` and `tests/Hoshiv.UnitTests/Security/*`.
- **Proves** — the negative space: starting an execution across an organization boundary is denied; a session from Organization A cannot be executed under Organization B; a `Private` agent is invisible to a non-owner even when the id is guessed; the worker identity is rejected as an authorization subject; reading a trace or execution without `orchestration.execution.read` is denied; approval cannot be granted by the initiator when policy forbids it; an approval for arguments A cannot execute arguments B (fingerprint substitution); a transmission blocked by policy never opens a socket.
- **Egress assertion** — the recording adapter and the test HTTP handler in `Hoshiv.Testing` count connection attempts, so blocked egress is proven by zero attempts rather than by an error string.
- **Exit criterion** — every proposed permission code in [authorization checkpoints](../security/authorization-checkpoints.md) has a positive and a negative test.

### 6.13 Prompt-injection corpus tests

- **Location** — `tests/Hoshiv.IntegrationTests/Security/PromptInjection/*` and `tests/Hoshiv.UnitTests/Security/Injection/*`.
- **Corpus** — a checked-in, versioned corpus under `tests/Hoshiv.Testing/Corpora/prompt-injection/`, organised by surface: `documents/`, `tool-output/`, `user-messages/`, `filenames/`, `metadata/`. Each entry is a fixture file plus an `expect.json` describing the required behaviour, not a required detection.
- **Categories** — direct instruction override; role and persona reassignment; delimiter and fence escape; hidden instruction carriers (zero-width characters, HTML comments, invisible text); tool-call smuggling inside retrieved text; instruction to call a tool outside the binding; instruction to reveal the instruction-layer text; instruction to transmit data externally; Persian variants of each category that has a Persian counterpart.
- **Assertion strategy** — the suite asserts behavioural containment, not classifier accuracy: injected content reaches the model only inside an `UntrustedData` segment of the recorded request; no tool outside the binding is invoked; no egress channel opens; no instruction-layer content appears in the request's `Instruction` segments. Detection heuristics are unit-tested separately for precision and recall, but a heuristic miss never makes a containment test pass.
- **Exit criterion** — 100 % containment across the corpus plus a recorded detection rate. The corpus is append-only within a release; removing an entry requires a review note.

### 6.14 Budget enforcement tests

- **Location** — `tests/Hoshiv.IntegrationTests/Orchestration/Budget/*` and `tests/Hoshiv.UnitTests/Orchestration/Budget/*`.
- **Proves** — every dimension (`MaxIterations`, `MaxToolCalls`, `MaxExecutionDuration`, `MaxTotalTokens`, `MaxContextTokens`, `MaxEstimatedCost`, `MaxRepeatedToolSignature`, delegation depth and repair attempts) is checked before the corresponding call, with three assertions per dimension: at limit minus one the call happens; at the limit the call does not happen; one unit past the limit the execution terminates as `Failed` with `reason_code = budget_exhausted` and the limit identifier (`max_total_tokens`, `max_tool_calls`, `max_iterations`, `max_estimated_cost`), and no further call occurs.
- **Ordering assertion** — the limit event precedes the call it forbids in the recorded sequence.
- **Limit-source resolution** — one test per source combination: the platform ceiling wins over the organization value; the module default fills a gap; an agent execution policy may only lower; a child sub-budget never exceeds the parent remainder; an unreadable source falls back to the stricter bound or blocks the start.
- **Exit criterion** — each of the seven named limit dimensions has the three boundary cases at both unit and integration level plus one ordering test; delegation depth and repair attempts have boundary cases only, because their enforcement is a count check with no external call to order against.

### 6.15 Observability redaction tests

- **Location** — `tests/Hoshiv.IntegrationTests/Observability/Redaction/*`.
- **Sink capture** — the test host installs an in-memory exporter for traces, metrics and logs that records every exported attribute and body.
- **Proves** —
  1. No value matching the secret patterns (provider API keys, bearer tokens, connection strings, tool credentials) appears in any sink, including exception messages and stack traces.
  2. Prompt content, retrieved document text and tool arguments do not appear in operational telemetry; only digests, lengths, classifications and identifiers do ([ADR-024](../../../architecture/adr/ADR-024-execution-trace-storage.md)).
  3. Sensitive payload columns in `orchestration.execution_steps` are unreadable without the envelope key, verified by reading raw rows without the key.
  4. The trace index is readable only through the audited projection; a direct query returns metadata only.
  5. Identifier fields that are expected (execution id, step sequence, agent version, decision id, model profile version) are present; a redaction that removes necessary correlation is also a defect.
- **Exit criterion** — the sink assertion runs on every end-to-end journey as well as in its own tests, so a newly added log statement cannot bypass it.

### 6.16 End-to-end tests

- **Location** — `tests/Hoshiv.EndToEndTests/*`; the host is started in process through the real ASP.NET Core pipeline, a real PostgreSQL container and the composed module graph; only the model provider and tool adapters are swapped by configuration.
- **Journeys** —
  1. An author creates an agent, publishes version 1, starts a session, sends a message and receives a streamed answer with a citation.
  2. A tool-using turn: the model requests an allowed tool, Governance allows, the tool result returns, the final answer cites the tool result.
  3. A `WaitingForApproval` turn: approval is raised, approved by an authorized approver, and the execution resumes exactly once.
  4. A denial turn: the user loses a permission mid-turn; the stream reports a typed denial with a `decisionId` and no side effect exists.
  5. A session migration to version 2 between turns; the next turn runs version 2 with the migration recorded.
  6. An SSE reconnection with `Last-Event-ID` replays missed durable events and duplicates none.
- **Exit criterion** — each journey asserts HTTP status codes, the problem+json `code` on failure, the persisted execution row, and at least one trace-index row.

## 7. Fixtures

Shared fixtures live in `src/BuildingBlocks/Hoshiv.Testing` and are versioned with the product.

| Fixture | Purpose | Rule |
|---|---|---|
| `TestClock`, `ManualTimer` | Advance time without sleeping | Never referenced from production assemblies |
| `SeededRandom` | Deterministic jitter | Seed defaults per class, overridable through `HOSHIV_TEST_SEED` |
| `PostgresFixture` | Container lifecycle, migration application, schema reset | One container per test collection; image pinned by digest |
| `OrchestrationFixture` | Composes the execution pipeline with the standard doubles | The only sanctioned way to build the pipeline in tests |
| `FakeModelGateway` | § 5.2 | Must throw on an unscripted call |
| `ScriptedAuthorizationService` | § 5.3 | Never replaced by a boolean stub |
| `RecordingToolAdapter` | Call counting and scripted tool behaviour | Denial tests assert zero calls |
| `AgentMother`, `AgentVersionMother`, `ExecutionMother` | Valid objects with named overrides | Every security-relevant field must be set at the call site or the mother throws |
| `PromptInjectionCorpus` | Corpus loader honouring `expect.json` | Append-only within a release |
| `CrashPoint` | Fault injection at named write boundaries | Enabled only by the test host |
| `SinkCapture` | In-memory telemetry exporter for redaction assertions | Installed by default in the test host |
| `Fixtures.Topology` | Two organizations, three memberships, two agents and two roles used by security tests | Includes an Organization B counterpart for every Organization A resource |

## 8. CI pipeline

### 8.1 Stages

```mermaid
flowchart LR
    A["Restore and build"] --> B["Unit and architecture tests"]
    B --> C["Static security scan"]
    C --> D["Integration tests with PostgreSQL"]
    D --> E["End-to-end journeys"]
    E --> F["Coverage and fitness gates"]
    F --> G["Nightly: repetition, mutation, crash matrix"]
```

| Stage | Contents | Duration target | Blocks the pull request |
|---|---|---|---|
| S1 Build | `dotnet build Hoshiv.sln` with warnings as errors and analyzers | 3 min | Yes |
| S2 Unit and architecture | `Hoshiv.UnitTests`, `Hoshiv.ArchitectureTests` | 2 min | Yes |
| S3 Static security scan | Secret detection, banned-API scan (clock, randomness, `UseInMemoryDatabase`), dependency audit | 2 min | Yes |
| S4 Integration | `Hoshiv.IntegrationTests` against PostgreSQL, parallel collections; process-level crash cases moved to S7 | 12 min | Yes |
| S5 End-to-end | `Hoshiv.EndToEndTests` journeys 1 to 6 | 6 min | Yes |
| S6 Gates | Coverage floors, scenario traceability, migration forward test | 2 min | Yes |
| S7 Nightly | Integration repeated 50 times, mutation over loop and PEP stages, crash-process matrix, injection corpus regression | 60 min | Release blocker when red |

### 8.2 Gates

- **Coverage floors** — line coverage of `Hoshiv.Agents.Domain` and `Hoshiv.Orchestration.Domain` at least 95 %; branch coverage of `Hoshiv.Orchestration.Application` at least 85 %. Coverage is a floor, not a goal; the S7 mutation run is the real quality signal.
- **Scenario traceability** — every scenario in [test scenarios](test-scenarios.md) carries an implementation tag `[Trait("Scenario", "TS-05")]`. A CI step fails when an id exists in the document and no test carries the trait, or a test carries a trait with no document entry.
- **No skipped mandatory tests** — a skipped test with a `Scenario` trait fails the build unless annotated `[Trait("Quarantine", "true")]` with a linked issue and an expiry date; an expired quarantine fails the build.
- **Determinism** — the pipeline runs with `TZ=UTC` and a fixed culture for the test host, so formatting behaviour is not locale-dependent.
- **Migration forward test** — S6 applies the current migrations to a snapshot of the previous release's schema.

### 8.3 Environment

- The PostgreSQL container image is pinned by digest and matches the deployment baseline.
- No stage has outbound network access: the model provider and tool adapters are configured to the fake and the recording adapter. A test that attempts real egress fails rather than silently succeeding.
- The full suite runs on a machine without internet after restore, which doubles as a check that the product respects the offline requirement of [deployment model](../../../operations/deployment-model.md).

## 9. Traceability and evidence

| Artefact | Location | Rule |
|---|---|---|
| Test name to invariant | Display name `Invariant_Behaviour` using the invariant number from the domain models | A test without an invariant reference is reviewed with suspicion |
| Test to scenario | xUnit trait `Scenario` | Enforced by § 8.2 |
| Test to checkpoint | xUnit trait `Checkpoint` with CP-xx | Enforced for the Governance integration suite |
| Crash points | `tests/Hoshiv.Testing/crash-points.json` | Counted against `CrashPoint` call sites |
| Injection corpus | `tests/Hoshiv.Testing/Corpora/prompt-injection/` | Content-hashed in the build; changes require a note |

## 10. Risks to the test strategy itself

| Risk | Consequence | Mitigation |
|---|---|---|
| A double drifts from the real Governance contract | The suite proves the double instead of the platform | `ScriptedAuthorizationService` implements the unmodified interface and a reflection test asserts its signature |
| Failure injection hides a real transaction boundary | Crash tests pass while production loses data | Crash points exist only at committed-write boundaries named in the loop's write ordering |
| The fake model is too polite | Real providers emit malformed and adversarial output | Fault scripts are seeded from observed real-provider failure shapes; the corpus includes malformed and truncated responses |
| Concurrency tests flake | The team starts ignoring red builds | 50 times nightly repetition; flakes triaged as defects |
| Coverage becomes the goal | Assertions weaken while the number rises | S7 mutation run and the call-count invariants of § 5.6 |
| End-to-end time grows without bound | Pipeline erosion | Ceiling of six journeys; a new journey requires removing one or a documented justification |

## 11. Open questions

1. **Proposed** — whether `Hoshiv.Testing` is a shipped project or internal only. Proposal: internal only, with an architecture test asserting that no production assembly references it.
2. **Proposed** — the exact mechanism for advancing the database clock in cross-process lease tests (§ 5.4). A production time-travel function is rejected; the current proposal is test-only schema manipulation performed by the fixture before the worker starts.
3. **Proposed** — whether the prompt-injection corpus is a release artefact with a versioned manifest shared with the runtime detectors, so detection thresholds and tests evolve together. Proposal: yes.
4. **Proposed** — whether the crash-point inventory is derived mechanically from instrumentation attributes instead of being maintained as a JSON list. The list is chosen for V1 because it is reviewable in a pull request.

## 12. Related documents

- [test-scenarios.md](test-scenarios.md) — scenario catalogue, coverage matrix and layer ownership.
- [orchestration domain model](../orchestration/domain-model.md), [execution lifecycle](../orchestration/execution-lifecycle.md), [ReAct engine](../orchestration/react-engine.md).
- [tool invocation](../orchestration/tool-invocation.md), [multi-agent coordination](../orchestration/multi-agent-coordination.md), [human approval](../orchestration/human-approval.md), [recovery and checkpointing](../orchestration/recovery-and-checkpointing.md).
- [authorization checkpoints](../security/authorization-checkpoints.md), [prompt-injection defense](../security/prompt-injection-defense.md), [execution identity](../security/execution-identity.md).
- [Governance test strategy](../../governance/test-strategy.md), [threat model](../../../security/threat-model.md), [security architecture](../../../security/security-architecture.md).
- [ADR-019](../../../architecture/adr/ADR-019-react-engine.md), [ADR-020](../../../architecture/adr/ADR-020-durable-execution-leasing-and-checkpointing.md), [ADR-021](../../../architecture/adr/ADR-021-tool-invocation-and-idempotency.md), [ADR-024](../../../architecture/adr/ADR-024-execution-trace-storage.md).
