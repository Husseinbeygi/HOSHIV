# Agents and Orchestration — Architecture Review

> Status: **Proposed**. This review records what was designed, what was decided, what still requires approval, what remains open, and what must be built next. It is not an approval record.

## 1. Summary

This package specifies two modules and their integration with the rest of the platform.

**Agents** owns *what an agent is allowed and configured to do*: a stable ownership container, immutable published versions, layered instructions, declared capabilities, and binding to the exact model profile version, tool definitions and knowledge sources that a version may use. It never executes anything.

**Orchestration** owns *how an execution happens*: a durable, leased, checkpointed execution record; a controlled ReAct loop with code-enforced limits; tool-call coordination where every side effect is authorized by Governance before it occurs; bounded multi-agent delegation; human approval for high-impact operations; and a trace split between secure execution records and operational telemetry. It never decides what is permitted.

**Governance remains the single authorization authority.** No second decision mechanism was introduced. Every enforcement point is a caller of the existing `IAuthorizationService` contract, evaluated on behalf of the effective human principal.

The central architectural claim is that six things must stay separate — definition, version, configuration, execution, session, and authorization decision — plus the four referenced artifacts (model profile version, tool definition, tool execution, knowledge snapshot). Collapsing any of them is the failure mode this design is built to prevent.

## 2. Important decisions

### 2.1 Fixed by the project brief (not proposed here)

| Decision | Consequence in this package |
|---|---|
| Agents defines WHAT; Orchestration defines HOW | Agents exposes versions and a validation contract; Orchestration consumes them and owns all runtime state |
| Conversations owns messages; Orchestration owns executions | Session pins live in Conversations; execution rows live in Orchestration; no shared table |
| Governance is the authoritative decision-maker | Every checkpoint calls `IAuthorizationService`; no module constructs an Allow |
| Models owns providers and profiles | Orchestration depends on the Models *contract*, never a provider SDK |
| Modular monolith, no cross-module FK, one DbContext per module | All cross-module references are scalar UUIDs validated in application code |
| Local-first, offline-capable, provider-independent | No cloud fallback; local-only restrictions are enforced as a binding property |

### 2.2 Proposed decisions (see the ADRs)

| ADR | Decision | One-line rationale |
|---|---|---|
| [ADR-015](../../architecture/adr/ADR-015-agent-ownership-and-visibility.md) | Platform and Organization ownership only; user-owned agents deferred | A third ownership scope would require Governance scope changes with no validated requirement |
| [ADR-016](../../architecture/adr/ADR-016-immutable-agent-versioning.md) | Monotonic integer versions plus SHA-256 content hash; rollback is a pointer move | Reproducibility with unambiguous ordering; mirrors the accepted ADR-012 policy precedent |
| [ADR-017](../../architecture/adr/ADR-017-session-snapshot-semantics.md) | Sessions pin configuration, never permissions | Freezing permissions would break immediate revocation |
| [ADR-018](../../architecture/adr/ADR-018-execution-identity-and-on-behalf-of-authorization.md) | Every execution authorizes on behalf of the effective human, never the agent or the worker | Avoids an unaccountable permission set and a universal bypass |
| [ADR-019](../../architecture/adr/ADR-019-react-engine.md) | Code-driven ReAct engine; the model never controls limits or authorization | Model output is untrusted input |
| [ADR-020](../../architecture/adr/ADR-020-durable-execution-leasing-and-checkpointing.md) | Durable rows, lease plus fencing token, no transaction across external calls | Restart safety in both deployment modes without lock retention |
| [ADR-021](../../architecture/adr/ADR-021-tool-invocation-and-idempotency.md) | Validate, authorize, then execute; retry safety declared per side-effect class | Prevents hostile arguments and duplicate side effects |
| [ADR-022](../../architecture/adr/ADR-022-multi-agent-delegation-with-attenuation.md) | Declared targets only; child permissions are an intersection | Prevents privilege escalation through delegation |
| [ADR-023](../../architecture/adr/ADR-023-human-approval.md) | Approval is a Governance obligation bound to an operation fingerprint | Approval cannot be replayed for a different operation |
| [ADR-024](../../architecture/adr/ADR-024-execution-trace-storage.md) | Secure execution records separate from OpenTelemetry telemetry | Least-privilege access and redaction at rest |
| [ADR-025](../../architecture/adr/ADR-025-conversation-turn-concurrency.md) | One active turn per session; second message rejected with 409 | Deterministic history and context assembly |
| [ADR-026](../../architecture/adr/ADR-026-streaming-strategy.md) | SSE is a projection of durable state; replay via `Last-Event-ID` | Disconnects cannot lose work |
| [ADR-027](../../architecture/adr/ADR-027-agent-capability-model.md) | Capabilities are declarations, never permissions; `cap:` namespace | Configuration cannot escalate privilege |

## 3. Proposed decisions requiring approval

Approval is required before implementation begins for each item below. They are ordered by risk if the decision is wrong.

| # | Decision | Owner of approval | If rejected |
|---|---|---|---|
| 1 | **On-behalf-of execution identity** ([ADR-018](../../architecture/adr/ADR-018-execution-identity-and-on-behalf-of-authorization.md)) | Architecture + Security | Requires a Governance subject-type extension for automation principals; a major re-scope |
| 2 | **Capabilities are not permissions** ([ADR-027](../../architecture/adr/ADR-027-agent-capability-model.md)) | Architecture + Product | If capabilities were to grant access, the entire escalation model changes and the PDP would no longer be the sole authority |
| 3 | **Immutable integer versioning** ([ADR-016](../../architecture/adr/ADR-016-immutable-agent-versioning.md)) | Architecture + Product | A different identity scheme changes the pin model, the trace, and the API |
| 4 | **The 11-status execution contract** (baseline §5, ruling applied) | Architecture + API owners | A different status set is a public contract break |
| 5 | **Delegation attenuation** ([ADR-022](../../architecture/adr/ADR-022-multi-agent-delegation-with-attenuation.md)) | Security | Weaker delegation models reopen privilege escalation |
| 6 | **Lease and fencing model** ([ADR-020](../../architecture/adr/ADR-020-durable-execution-leasing-and-checkpointing.md)) | Architecture + Operations | Recovery correctness in Split Host depends on it |
| 7 | **Trace split** ([ADR-024](../../architecture/adr/ADR-024-execution-trace-storage.md)) | Security + Operations | A single store would either leak payloads to operators or lose operational tooling |
| 8 | **One active turn per session** ([ADR-025](../../architecture/adr/ADR-025-conversation-turn-concurrency.md)) | Product | Parallel turns would need a different history model |
| 9 | **SSE over durable state** ([ADR-026](../../architecture/adr/ADR-026-streaming-strategy.md)) | Architecture + API owners | WebSocket or polling alternatives are localized |
| 10 | **Ownership and visibility model** ([ADR-015](../../architecture/adr/ADR-015-agent-ownership-and-visibility.md)) | Product + Architecture | Adding user-owned agents later is additive but touches permissions |
| 11 | **Governance permission catalog additions** | Governance owner | The proposed codes are not in the catalog yet; publishing or executing without them fails closed |
| 12 | **Session snapshot semantics** ([ADR-017](../../architecture/adr/ADR-017-session-snapshot-semantics.md)) | Security | Freezing permissions is unacceptable for revocation |

## 4. Conflicts discovered and how they were resolved

| # | Conflict | Resolution | Recorded in |
|---|---|---|---|
| 1 | Checkpoint numbering was assigned differently by the Agents module document and by several ADRs | **ADRs were treated as authoritative for semantics, then a single canonical CP-01..CP-16 register was published** by the security document, and the Agents document was corrected to conform | [authorization checkpoints](security/authorization-checkpoints.md) |
| 2 | Whether cloning is a create-class or update-class operation | **Clone is create-class**: it requires CP-01 (create in the target organization) **and** CP-02 (read of the source). The Agents document was corrected | [domain model §13](agents/domain-model.md) |
| 3 | Capability codes reused permission spellings, making accidental substitution plausible | **Two namespaces**: capability codes carry a `cap:` prefix at storage and at the boundary; permission codes are bare; never compared or mapped one-to-one | [ADR-027](../../architecture/adr/ADR-027-agent-capability-model.md) |
| 4 | The execution status set drifted to 13 statuses (`Cancelling`, `BudgetExhausted` added; `Initializing`, `TimedOut` dropped) | **Ruled to exactly the canonical 11.** `BudgetExhausted` became a `reason_code`; `Cancelling` became a request flag; `Initializing` restored. Applied across the lifecycle, domain model and ReAct documents | [execution lifecycle](orchestration/execution-lifecycle.md) §2.1 |
| 5 | Whether a suspended execution holds the conversation turn lock | **Excluded from the active-turn index.** A dependency outage must not lock a conversation indefinitely; the residual interleaving risk is recorded in §6 | [execution lifecycle](orchestration/execution-lifecycle.md) §2.2 |
| 7 | `AgentVersionSnapshot` omitted the delegation target list, so Orchestration could not reject an undeclared target before calling Governance | **Snapshot extended** with `IReadOnlyList<DelegationTargetBinding> DelegationTargets` (target agent, optional pinned version, capability allowlist, per-execution cap). Without it the declared-target control of ADR-022 would degrade into a model-chosen target list | [domain model](agents/domain-model.md) §10 |
| 6 | Whether trace payloads need a permission distinct from reading an execution | **Two codes**: `orchestration.execution.read` (metadata, CP-05) and `orchestration.trace.read` (protected payloads, CP-14); a trace read always performs the execution read first | [authorization checkpoints](security/authorization-checkpoints.md) |

| 8 | `recovery-and-checkpointing.md` stored execution identity in `execution_identity_json`, contradicting the scalar identity columns in the security document | **Scalar columns adopted.** Execution identity is authorization input: it must be queryable, indexable and constrained, and must never be an opaque JSON blob | [recovery and checkpointing](orchestration/recovery-and-checkpointing.md) §2 |
| 9 | `authorization-checkpoints.md` cited an `agents.agent_lifecycle_events` table that does not exist | **Corrected to `agents.agent_change_log`**, the table the baseline and the Agents schema actually define | [authorization checkpoints](security/authorization-checkpoints.md) §7 |
| 10 | `TimedOut` reason code was spelled both `duration_exceeded` and `execution_duration_exceeded` | **One canonical spelling: `duration_exceeded`**, matching the published API enum | [orchestration API](api/orchestration-api.md) §4 |

All ten conflicts were resolved explicitly and recorded. None was resolved silently, and no accepted ADR (0001–014) was modified or contradicted.

## 5. Compatibility with existing documentation

This package was checked against every existing document under `docs/`.

| Existing document | Interaction | Result |
|---|---|---|
| [module boundaries](../../architecture/module-boundaries.md) | Module map, data ownership, layer rules | Conforms; no ownership was moved between modules |
| [architecture overview](../../architecture/architecture-overview.md) | Runtime, deployment, event taxonomy | Conforms; the execution pump is a hosted service, not a new module |
| [Governance domain model](../../modules/governance/domain-model.md) | Subject model, permission catalog, decision algorithm | Reused; agent execution identity is handled as proposed in ADR-018 because Governance defers execution subjects |
| [Governance contracts](../../modules/governance/contracts.md) | `IAuthorizationService` and DTOs | Reused verbatim; no parallel decision interface was introduced |
| [Governance policy model](../../modules/governance/policy-model.md) | Obligations, deny-overrides, caching rules | Approval is expressed as a Governance obligation; no decision cache for sensitive operations |
| [Security architecture](../../security/security-architecture.md) | Enforcement points, fail-closed, egress | Extended, not replaced; every listed enforcement point has a checkpoint |
| [Threat model](../../security/threat-model.md) | Assets and primary threats | Extended with agent-specific threats; original rows referenced, not duplicated |
| [ADR-0001](../../architecture/adr/0001-modular-monolith.md) – [ADR-0007](../../architecture/adr/0007-governance-enforcement.md) | Accepted architectural decisions | All preserved |
| [ADR-008](../../architecture/adr/ADR-008-governance-boundary.md) – [ADR-014](../../architecture/adr/ADR-014-permission-catalog.md) | Accepted Governance decisions | All preserved; the permission catalog stays platform-owned |
| [MVP scope](../../product/mvp-scope.md) | Slice definition, "re-evaluate authorization every request" | Conforms; ADR-017 implements that requirement |
| [Deployment model](../../operations/deployment-model.md) | All-in-One and Split Host | Both supported with identical execution code paths |
| [Phase 0 plan](../../phase-zero-plan.md) | Exit criteria | This package advances P0.2 and P0.3 |

**No existing document was modified** by this work package.

## 6. Open questions

Each question has an owner and a decision point. None blocks the first vertical slice except Q1 and Q2.

| # | Question | Why it matters | Proposed default | Owner |
|---|---|---|---|---|
| Q1 | Will the proposed permission codes be added to the Governance catalog before the first slice? | Publishing, executing and reading traces fail closed without them | Approve the proposed set as a catalog release alongside the slice | Governance owner |
| Q2 | Should capability codes appear `cap:`-prefixed in HTTP payloads? | Public contract shape | Yes, keep the prefix end to end | API owners |
| Q3 | Should a suspended execution hold a renewable turn lease instead of none? | A long outage could allow two turns into one session history | Keep exclusion; revisit if observed in practice | Orchestration |
| Q4 | Is a dedicated `agent.retire` permission required, or is `agent.publish` sufficient? | Lifecycle separation | Reuse `agent.publish` in V1 | Agents + Governance |
| Q5 | Should the platform support user-owned agents after all? | Ownership scope and permissions | No in V1; additive later | Product |
| Q6 | Is context summarization permissible, and does it need its own audit event? | Context window management for long sessions | Defer; record a trace event if introduced | Orchestration + Security |
| Q7 | Should an execution be allowed to continue after the initiating user is deactivated? | Long-running background work | No: fail closed | Security |
| Q8 | How long must a published agent version be retained when referenced only by executions outside its organization? | Deletion semantics across organizations | Retention window plus Platform Administrator action | Operations + Agents |
| Q9 | Does the platform need an automation principal with its own roles? | Scheduled runs without a responsible human | No; require a responsible user | Architecture |
| Q10 | Should the execution pump use `LISTEN/NOTIFY` instead of polling? | Start latency | Polling with `FOR UPDATE SKIP LOCKED` in V1 | Orchestration |
| Q11 | Does `Last-Event-ID` replay need an `execution_events` table? Steps alone cannot produce a monotonic id for transitions that create no step | SSE replay correctness | Add a proposed short-retention event table | API + Orchestration |
| Q12 | Should a budget pool be a first-class table or a column on the root execution? | Admission control requires a single-row read | Add `execution_budget_pools` (Proposed) | Orchestration |
| Q13 | Should an identical content hash be blocked or merely warned at publish? (ADR-016 leaves this open; the schema deliberately creates no unique `(agent_id, content_hash)` until it is settled) | Publish UX versus audit | Warn, do not block | Agents |
| Q14 | What is the canonical name for the step status domain? Step DTOs and the domain model differ today | API contract consistency | Define one closed step-status domain and map projections onto it | Orchestration + API |

## 7. Risks

| # | Risk | Likelihood | Impact | Mitigation |
|---|---|---|---|---|
| R1 | Prompt injection leads to an unintended but *authorized* tool call | High | Medium | Capability-scoped tool exposure, per-call authorization, approval for high-impact tools, injection test corpus |
| R2 | Governance latency makes execution slow, and a timeout fails closed | Medium | Medium | 2 s bounded timeout, circuit breaker, `Suspended` instead of `Failed`, no decision cache for sensitive operations |
| R3 | Leases and watches are clocks-sensitive; clock skew breaks recovery | Medium | High | NTP requirement, heartbeat 5 s against 20 s lease, fencing tokens make stale writes impossible |
| R4 | The permission set and capability set drift apart as the product grows | Medium | Medium | Both catalogs are platform-owned and versioned; a publish-time validation maps capabilities to required bindings |
| R5 | Cost and token budgets are enforced after a call has already been billed | Medium | Medium | Reserve-then-settle accounting; pre-call checks on every dimension |
| R6 | Sub-execution fan-out multiplies cost | Low | High | Shared budget pool with strict sub-budgets; depth cap 5 |
| R7 | Redaction misses a novel secret format | Medium | High | Redaction tests in CI, classification-driven encryption, no raw secret storage ever |
| R8 | Two deployment modes diverge in behavior | Low | High | Identical code paths; one pump implementation; deployment is a configuration difference |
| R9 | Immutable versions accumulate storage indefinitely | Medium | Low | Retention tied to execution retention; purge requires administrative action |
| R10 | Operator visibility into payloads is restricted to the point of slowing incident response | Medium | Medium | Metadata traces remain broadly available; payload access is authorized and audited, not removed |

## 8. Dependencies on other modules

| Module | Direction | What this package needs | Blocking? |
|---|---|---|---|
| **Governance** | Consumed | `IAuthorizationService`, obligations for approval, permission catalog entries, classification vocabulary, decision references | **Yes**: catalog entries must exist |
| **Identity** | Consumed | Canonical principal, user account state | Yes |
| **Organizations** | Consumed | Validated membership, active organization | Yes |
| **Conversations** | Both | Session pins, message append, turn epoch, migration | Yes |
| **Models** | Consumed | Model profile versions, capability metadata, invocation contract, availability | Yes |
| **Knowledge** | Consumed | Knowledge snapshot scope, source versions | Yes for retrieval-dependent agents |
| **Retrieval** | Consumed | Authorized chunk retrieval with citations | Yes for retrieval-dependent agents |
| **Tools** | Consumed | Tool definitions, schemas, versions, side-effect class, invocation contract | Yes |
| **Observability** | Provided to | Traces, metrics, logs; execution records correlation | No, but required before production |
| **Agents** | Internal | Immutable versions, validation, capability declarations | Yes |

## 9. Implementation order

The order respects dependency direction and proves the security model before adding features. Each step ends with tests from [test scenarios](testing/test-scenarios.md).

| Phase | Scope | Proves | Exit criterion |
|---|---|---|---|
| **P1** | Solution skeleton, module projects, layer and architecture tests | Boundaries are enforceable mechanically | Architecture tests fail on a deliberate violation |
| **P2** | Governance integration surface, Identity and Organizations context, permission catalog additions | Fail-closed authorization works end to end | Governance-unavailable scenario denies |
| **P3** | Agents: creation, draft, publish, versioning, validation | Immutable versions and publish conflicts | Concurrent publish yields exactly one version |
| **P4** | Conversations: session creation, pins, message append, turn guard | Session pins configuration without freezing permissions | Revocation mid-session denies the next turn |
| **P5** | Orchestration: execution rows, lifecycle, leasing, recovery | Durable execution survives restart | Crash-injection scenario recovers without duplicate side effects |
| **P6** | Models: profile resolution and one local runtime adapter | Provider independence holds | Agent binding contains no provider types |
| **P7** | ReAct loop with limits, model invocation only (no tools) | Bounded loop and budget enforcement | Every limit dimension enforced before its call |
| **P8** | Tools: one REST adapter, schema validation, authorization before execution | No unauthorized side effect | Denied tool never reaches the adapter |
| **P9** | Retrieval and knowledge binding | Authorized context construction | Unauthorized chunks never enter model input |
| **P10** | SSE streaming and trace endpoints | Streaming projects durable state | Reconnect replays from persisted steps |
| **P11** | Human approval | High-impact operations have a human gate | Fingerprint mismatch blocks resumption |
| **P12** | Multi-agent delegation with attenuation | Delegation cannot escalate | Delegated escalation scenario denies |
| **P13** | Split Host worker | Deployment option without behavior change | All scenarios pass in both modes |

Do not start a phase before its predecessor's exit criterion is met. P11 and P12 are deliberately last because they are the most complex and depend on a stable loop.

## 10. Assumptions

These are **assumptions**, not approved decisions. If any is wrong, the referenced sections must be revisited.

| # | Assumption | Where it matters | If wrong |
|---|---|---|---|
| A1 | PostgreSQL is available and is the only durable store required for execution correctness | Leasing, checkpoints, outbox | A broker becomes a correctness dependency |
| A2 | Workers have synchronized clocks (NTP) | Lease expiry and duration limits | Fencing still protects writes, but timing limits become unreliable |
| A3 | Governance evaluation completes within 2 s at the 99th percentile | Fail-closed timeout | Timeouts would cause frequent `Suspended` executions |
| A4 | A model adapter can report token usage per call | Budget enforcement | Token budgets could only be estimated |
| A5 | Tools declare a side-effect class and accept an idempotency key | Retry safety | Non-idempotent retries would be unsafe and must be disabled globally |
| A6 | The Organization is the only tenant boundary; no nested tenancy | Every scoped query | A second boundary dimension would need a broader change |
| A7 | Messages are append-only and never edited after acceptance | History integrity and trace correlation | Edit semantics would need versioning of messages |
| A8 | Blazor server-interactive components run in the same process as the modules | In-process application calls | A separate UI host would need an HTTP client to its own API |
| A9 | At most one Worker host is deployed in V1 | Lease contention assumptions | Multiple workers are supported by leasing but scale-testing is not done |
| A10 | The proposed permission codes are acceptable to the Governance catalog owner | Every checkpoint | Checkpoints fail closed; nothing can be published or executed |
| A11 | Local model runtimes are separate processes reached over a local interface | Local-first and isolation | In-process inference would violate the process-isolation rule |
| A12 | Audit retention of one year is acceptable to deployment operators | Retention tables | Retention is configuration, not architecture |

## 11. Verification performed on this package

| Check | Method | Result |
|---|---|---|
| Every required file exists | Directory comparison against the required structure | Complete |
| Internal links resolve | Automated scan of relative links across all package documents | See validation report |
| Diagrams are well formed | Header and fence validation for every Mermaid block | See validation report |
| No existing documentation overwritten | Version-control diff of tracked files | No tracked file modified |
| No implementation code created | Only the solution skeleton exists; no feature code, no migrations | Conforms |
| Terminology consistency | Cross-document scan for the canonical status set, checkpoint register, capability namespace | Conforms |
| ADR numbering | Existing ADRs 0001–0007 and 008–014 inspected; new ADRs start at 015 | No collision |

## 12. Recommended next phase

**Phase 1: governance-and-identity foundation, then the Agents slice.**

1. Approve or amend ADR-015 through ADR-027, and specifically decide Q1 (permission catalog additions), which blocks everything.
2. Implement P1 to P3: skeleton, architecture tests, Governance integration surface, and the Agents module (create, draft, validate, publish, version).
3. Prove two scenarios before writing any execution code: **TS-01** (a session keeps its pinned version when the agent is republished) and **TS-02** (a revoked permission denies the next turn).
4. Do not begin the ReAct engine until leasing and recovery (P5) have passing crash-injection tests, because an execution loop built on non-durable state will be rewritten.

The single largest scheduling risk is starting the execution loop before the durability layer is proven.
