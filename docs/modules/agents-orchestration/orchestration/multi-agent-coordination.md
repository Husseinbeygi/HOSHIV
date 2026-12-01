# Multi-Agent Coordination

## 1. Purpose and scope

This document specifies how one Agent Execution delegates part of its work to a second agent, how the parent and child executions are authorized, budgeted, traced and terminated together, and why V1 does not contain a general-purpose workflow engine.

It owns, as stated in the module map ([module-boundaries.md](../../../architecture/module-boundaries.md)), "multi-agent coordination" inside the Orchestration module.

**Proposed** placement of the durable artifacts: the entities described here live in the `orchestration` PostgreSQL schema and are implemented in `Hoshiv.Orchestration.{Domain,Application,Contracts,Infrastructure}`. The coordination files add the delegation columns to existing tables; they do not create a new schema.

In scope:

- Parent/child execution topology and the `DelegationId` relationship.
- The delegation model: declared targets, authorization at delegation time, privilege attenuation.
- Sequential and parallel execution with the aggregation contract.
- Failure and cancellation propagation.
- Depth, fan-out and cycle limits.
- The shared budget pool and per-child sub-budget.
- Specialist agents as a configuration pattern, not a new entity.

Out of scope: the ReAct loop itself ([react-engine.md](react-engine.md)), tool authorization ([tool-invocation.md](tool-invocation.md)), the human approval state machine ([human-approval.md](human-approval.md)), lease and checkpoint mechanics ([recovery-and-checkpointing.md](recovery-and-checkpointing.md)) and trace field storage ([execution-tracing.md](execution-tracing.md)).

Fixed decisions reused verbatim from the shared baseline and accepted/proposed ADRs: delegation only to agents that are **(a)** declared in the parent Agent Version's delegation binding list **and (b)** authorized at delegation time; `MaxDelegationDepth` default 3, hard cap 5; cycle detection by `(AgentId, AgentVersionId)` path stack; shared execution budget pool plus per-child sub-budget; child failure becomes a typed failure for the parent; cancellation propagates down ([ADR-022](../../../architecture/adr/ADR-022-multi-agent-delegation-with-attenuation.md), section 5 of the baseline).

The governing rule for every subsection: **an agent is a resource, never a subject** ([ADR-018](../../../architecture/adr/ADR-018-execution-identity-and-on-behalf-of-authorization.md)). Delegation changes *which agent version performs work*; it never changes *on whose behalf* the work is authorized.

## 2. Terminology

| Term | Definition |
|---|---|
| Parent execution | The `AgentExecution` whose ReAct loop emitted a delegation intent and whose `ExecutionStep` of kind `Delegation` spawned the child. |
| Child execution | The `AgentExecution` created for the delegated agent version. It is a first-class execution with its own row, status, lease, budget and trace, not a sub-object of the parent. |
| `DelegationId` | Orchestration-owned UUID that identifies one delegation edge. Both the parent's `Delegation` step and the child execution carry it. |
| Delegation binding | The immutable, versioned list of permitted delegation targets on an Agent Version (Agents module, `agents.agent_version_capabilities` projection; see [agents/domain-model.md](../agents/domain-model.md)). |
| Delegation allowlist | The narrowing capability set attached to one delegation edge, derived from the binding entry and further narrowed by the parent's remaining capability set. |
| Path stack | The ordered list of `(AgentId, AgentVersionId)` pairs from the root execution down to the candidate child. |
| Budget pool | The shared, execution-tree-wide budget ledger (`orchestration.execution_budget_ledger`); a child holds a reserved exchange of that pool. |
| Specialist agent | A published Agent Version whose declared instructions, model profile and tool bindings are narrow by design; a configuration pattern, not a distinct entity kind. |

Rules of language: never say "sub-agent has permissions" (it has a bounded capability allowlist evaluated on the parent's effective user), never say "the orchestrator agent" (the *Orchestration module* coordinates; the parent agent merely requests). Write "Session" not "conversation", "Agent Version" not "agent version" when it is the immutable entity.

## 3. Topology and ownership

### 3.1 What is designed

One delegation creates exactly one child execution. Children may themselves delegate, subject to the depth limit. The topology of any execution tree is a tree of `AgentExecution` rows rooted at the execution created for the Session turn.

```text
RootExecution (Conversations turn -> Orchestration)
  ├── DelegationStep #7  ── DelegationId D1 ──> ChildExecution A
  │                                               └── DelegationStep #3 ── D3 ──> Grandchild
  └── DelegationStep #8  ── DelegationId D2 ──> ChildExecution B
```

### 3.2 Owner

Orchestration owns the whole tree: the edges, the child executions, the depth counter, the budget ledger and the propagation logic. Agents owns the delegation binding on the Agent Version (what the version is *allowed to ask for*); Conversations does not know that delegation happened, and its message history sees only the parent's final answer plus a summarised tool-trace reference.

### 3.3 Why child executions are separate aggregate roots

A child execution has an independent lifecycle: it is claimed by a possibly different worker, can be in `WaitingForApproval` while the parent is `Running`, can fail without failing the parent, and must be individually inspectable for support. Making it a child entity of the parent would force one lease, one transaction boundary and one failure domain. [ADR-022](../../../architecture/adr/ADR-022-multi-agent-delegation-with-attenuation.md) states the consequence: "Sub-executions are first-class rows with their own leases, allowing recovery per branch."

### 3.4 Persistence

Additions to the existing Orchestration tables (no new table is introduced by this file):

| Table | Addition | Type | Constraint |
|---|---|---|---|
| `orchestration.agent_executions` | `parent_execution_id` | uuid NULL | scalar reference to `agent_executions.id`; self-referencing FK **allowed** because both rows are Orchestration-owned |
| | `root_execution_id` | uuid NOT NULL | equals own id for roots; enables one-query subtree reads |
| | `delegation_id` | uuid NULL | the edge that created this child; NULL for root |
| | `delegation_depth` | smallint NOT NULL DEFAULT 0 | 0 for root; child = parent + 1 |
| | `delegation_allowlist_json` | jsonb NULL | normalised, sorted capability allowlist; hashed into `delegation_allowlist_hash` |
| | `budget_pool_id` | uuid NULL | root's budget pool; all descendants share it |
| `orchestration.execution_steps` | `delegation_id` | uuid NULL | set on kind=`Delegation` steps; unique per execution |
| `orchestration.execution_trace_index` | `root_execution_id`, `delegation_depth` | uuid, smallint | denormalised for tree queries in the trace UI |

Invariants enforced in the database where cheap and in the application otherwise:

1. `delegation_depth = parent.delegation_depth + 1`; a depth check constraint of `CHECK (delegation_depth <= 5)` makes the hard cap unfalsifiable by application bugs.
2. `root_execution_id = parent.root_execution_id` for every non-root; `parent_execution_id IS NULL <=> delegation_depth = 0`.
3. `delegation_id` is unique across `agent_executions`, so one delegation edge can never spawn two children, even under retry.
4. A child's `organization_id` equals the parent's organization.
5. A child's `execution_identity` carries the same `EffectiveUserId` and `EffectiveMembershipId` as the parent; it is copied, never re-derived from the caller.

### 3.5 Invariant summary

- I-T1: A child execution never outlives a terminal parent. Terminal parent implies all descendants terminal (via cancellation propagation, section 9).
- I-T2: Every child has exactly one parent edge and one creating `Delegation` step.
- I-T3: The tree depth never exceeds `min(5, configured MaxDelegationDepth)`.
- I-T4: No two rows in the tree carry the same `(AgentId, AgentVersionId)` on one root-to-leaf path.
- I-T5: The sum of all children sub-budgets never exceeds the parent's remaining pool.

## 4. Delegation model

### 4.1 Configuration time: the delegation binding

The Agents module stores delegation targets inside the immutable Agent Version content. Publishing validates each entry:

| Field | Meaning | Validation at publish |
|---|---|---|
| `DelegationBindingId` | Stable id of the binding entry | Unique within the Agent Version. |
| `TargetAgentId` | Agent to delegate to | Exists; status `Active`; same organization, or `Platform`-owned with `Public` visibility. |
| `TargetScope` | `PinnedVersion` or `LatestStable` | `PinnedVersion` requires an existing `TargetAgentVersionId`. |
| `AllowedModalities` | `Sequential`, `Parallel` | Both permitted in V1; a binding may permit only one. |
| `CapabilityAllowlist` | Narrowing set of **capability codes** (always carried with the `cap:` prefix, e.g. `cap:tool.invoke`) the child may exercise | Subset of the target's declared capabilities; cannot name a code outside the platform capability catalogue. Contains no permission codes. |
| `MaxInvocationsPerExecution` | Fan-out cap for this target | 1–8; default 2. |
| `MaxInputBytes`, `MaxOutputBytes` | Payload caps | Defaults 32 KB / 64 KB. |
| `SubBudgetShare` | Fraction of the parent's remaining budget reserved per invocation | > 0 and < 1; default 0.25. |

The binding is immutable with the version, so changing the delegation graph always produces a new Agent Version plus a `SessionMigration` for sessions that must adopt it ([ADR-016](../../../architecture/adr/ADR-016-immutable-agent-versioning.md), [ADR-017](../../../architecture/adr/ADR-017-session-snapshot-semantics.md)). This is deliberate: the delegation graph is reviewable in a diff before publication.

**Contract dependency (open item).** Orchestration resolves these entries through the Agents module's `IAgentVersionResolver`. The `AgentVersionSnapshot` published in [agents/domain-model.md](../agents/domain-model.md) section 10 exposes `DeclaredCapabilities`, bindings for tools, knowledge and model, and the execution policy, but does **not** yet carry the delegation binding list. V1 requires it to expose `IReadOnlyList<DelegationTargetBinding> DelegationTargets` (the fields above) and the target's `DeclaredCapabilities`, resolved by Orchestration through a second call or a projected resolver overload. This is a **Proposed** additive contract change owned by the Agents module; it belongs to the ownership boundary already assigned to Agents in the baseline ("model binding, tool/knowledge declarations, execution policy") and does not change any accepted ADR.

### 4.2 Execution time: the seven-step delegation algorithm

Delegation occurs when the model response contains a delegation intent. The intent is untrusted input; it is processed identically to a tool-call intent.

```text
1. PARSE      Parse the intent into (bindingKey | targetAgentId, input, modality, requestedFanOut).
2. RESOLVE    Resolve the binding entry from the parent's pinned Agent Version
              (Agents' delegation binding list, read through IAgentVersionResolver).
              Not present -> reject reason delegation_target_not_declared.
              Target resolves to another organization -> delegation_cross_organization.
3. DEPTH      depth+1 > clamp(MaxDelegationDepth) -> reject reason delegation_depth_exceeded.
4. CYCLE      (targetAgentId, resolvedTargetVersionId) present in path stack -> reject reason
              delegation_cycle; present with a different version -> delegation_version_cycle.
5. AUTHZ      CP register row "delegation" (see authorization-checkpoints.md): Governance.EvaluateAsync(
              agent.delegate on ResourceReference("AgentVersion", targetVersionId, orgId, "v<N>"),
              on behalf of the parent's EffectiveUser/Membership, Purpose = "agent.delegate").
              Deny/Indeterminate -> reject reason delegation_denied (+ DecisionId).
6. ATTENUATE  AllowlistEffective = parent.AllowlistEffective ∩ binding.CapabilityAllowlist ∩ target declared capabilities.
              Empty -> reject reason delegation_no_effective_capability.
7. BUDGET     Reserve subBudget = SubBudgetShare * remaining(parent pool), clamped to Min(absolute floor, remaining).
              Insufficient -> reject reason delegation_budget_exhausted.
   THEN       Create the child execution (status Queued) and the parent's Delegation step in one short transaction.
```

Rejection is **not** a terminal execution failure. The rejection is recorded as the outcome of the `Delegation` step and returned to the parent loop as a typed, delimited untrusted-data observation, so the parent model may choose a different approach or answer without the delegation. A rejection counts against the parent's `MaxIterations`, so repeated rejected delegation cannot be used as an unbounded probe.

### 4.3 Authorization of the delegated operation

Two distinct decisions are required and neither substitutes for the other:

| Decision | Permission code | Subject | Resource | When |
|---|---|---|---|---|
| May this execution delegate at all? | `agent.delegate` (proposed) | Parent `ExecutionIdentity` effective user/membership | `ResourceReference("AgentVersion", targetVersionId, orgId, "v<N>")` | Step 5, once per delegation edge. |
| May the child perform this specific operation? | the operation's own code (`tool.invoke`, `knowledge.retrieve`, `model.use.external`, ...) | **Same** effective user/membership | Operation resource | Inside the child at each of its own authorization checkpoints. |

The child's operation decision uses the canonical `IAuthorizationService.EvaluateAsync` overload from [Governance contracts](../../../modules/governance/contracts.md) with `AuthorizationEnvironment.Purpose` naming the operation. Attenuation is applied **before** the call: an operation whose capability is outside `AllowlistEffective` is denied locally with a stable reason code and no Governance round trip. This is not a second authorization system — it is a PEP pre-check that can only deny, never allow. Governance remains the only component that can return `Allow`.

### 4.4 Specialist agents

A specialist agent is a published Agent Version that is narrow on purpose: instructions scoped to one task, one model profile version, an explicit tool set with no unrelated bindings, and a low `MaxIterations`. Delegation to a specialist is the **only** supported way to obtain behaviour different from the parent's.

Design rules for specialists:

- A specialist is never granted more capability than the delegating parent holds (section 5 guarantees this structurally).
- A specialist's own delegation binding is normally empty; a specialist that delegates turns into a general orchestrator and defeats the point of narrowness. If a specialist must delegate, the depth limit bounds the chain.
- Specialists are discovered by the publish-time validation in section 4.1, not by a runtime registry search: the model cannot see, name or select agents that are not in the binding.
- Visibility of the target is re-checked at delegation time as part of step 5: an agent whose visibility changed after publication is denied rather than silently executed.

### 4.5 The explicit decision not to build a general-purpose workflow engine

**Status: fixed by [ADR-019](../../../architecture/adr/ADR-019-react-engine.md) alternative 2 and [ADR-022](../../../architecture/adr/ADR-022-multi-agent-delegation-with-attenuation.md) alternative 3; restated here as a scope boundary.**

What V1 does **not** have: a DAG/graph DSL, a step-type plugin system, conditional branches expressed in configuration, loops with user-defined exit conditions, timer/wait steps, human-task steps other than approval (section 6), dynamic fan-out over a collection, versioned workflow definitions, or a workflow designer.

Why:

1. **The control flow is the model's reasoning, not configuration.** The ReAct loop ([react-engine.md](react-engine.md)) already decides, iteration by iteration, whether to retrieve, call a tool, delegate or answer. A workflow engine would duplicate that decision surface and create two competing sources of truth about what runs next.
2. **Security review cost.** Every construct in a workflow graph needs its own authorization checkpoint, budget accounting and failure semantics. V1 can enumerate its execution shapes (single loop, sequential delegation, parallel delegation); a general engine cannot, so it cannot be audited to the same standard.
3. **Budget and depth reasoning are only tractable for bounded shapes.** A static tree with a depth cap and a shared pool has a provable cost ceiling (section 7). Arbitrary graphs do not.
4. **Modelling, not mechanisms, covers the real use cases.** Decompose the task into a parent agent plus specialists with declared bindings and an aggregation contract. Every V1 workflow need in [mvp-scope.md](../../../product/mvp-scope.md) is expressible this way.

Re-evaluation trigger (recorded, not scheduled): a validated user requirement for deterministic, model-independent business processes that must run without a model in the loop. That requirement would belong to a *process orchestration* capability with its own ADR, and would not be implemented by extending delegation.

## 5. Privilege attenuation

### 5.1 The rule

The child's effective capability set is:

```text
EffectiveChild = ParentEffective
              ∩ delegationBinding.CapabilityAllowlist   (cap: namespace)
              ∩ TargetDeclaredCapabilities               (cap: namespace)
```

where `ParentEffective` is the parent's own effective set (itself already the intersection along its path). Because set intersection is monotone non-increasing, the invariant **EffectiveChild ⊆ ParentEffective** holds for every edge, and by induction for every path from the root: **no descendant can ever hold a capability the root does not hold.**

### 5.2 What the allowlist is and is not

- An allowlist entry names a **capability code** from the platform capability catalogue, in the `cap:` namespace used across this work package (for example `cap:tool.invoke`, `cap:knowledge.retrieve`, `cap:model.use.external`, `cap:agent.delegate`). It **never** names a permission code, and the two namespaces are never compared or mapped one-to-one.
- Capability codes carry the `cap:` prefix; permission codes are always bare (`tool.invoke`, `knowledge.retrieve`). The prefix is what makes the namespaces impossible to confuse in code review, in the binding JSON and in the trace.
- The allowlist does not grant anything. Holding `cap:tool.invoke` in the allowlist still requires the bare permission `tool.invoke` to be allowed by Governance for the effective user at execution time. Allowlist is not a subset of permissions; the correct relation is **authorization = Governance decision AND allowlist membership**.
- An empty intersection is a **rejection at delegation time**, not a child that fails on its first operation. Failing late would produce confusing traces and wasted budget.

### 5.3 Why agent capabilities are not permissions

Stating this explicitly because it is the most common design error in multi-agent systems: an agent's declared capability list says *what kind of work this definition is built for*. It is configuration authored at publish time by a human. It has no subject, no scope and no grant; there is no human accountable for it. Permissions come from Governance role assignments and resource grants against the effective user. The platform therefore never implements "the child agent may do X because the child agent is configured for X"; it implements "the child may attempt the capabilities its parent narrowed to it, and each attempt is authorized for the effective user."

This is the concrete meaning of [ADR-027 agent capability model](../../../architecture/adr/ADR-027-agent-capability-model.md) as applied to delegation: `cap:` codes describe design intent and narrow what may be attempted; bare permission codes determine actual access through Governance. Neither is ever derived from the other.

### 5.4 Failure of attenuation

If the attenuation computation cannot be completed — target version unresolvable, target capability declaration missing or corrupt — the delegation is rejected with `delegation_target_invalid` and **no** child is created. Fail closed; never assume an unknown capability set means "all".

## 6. Sequential and parallel execution

### 6.1 Modalities

| Modality | Definition | Parent loop semantics |
|---|---|---|
| **Sequential** | The parent emits one delegation intent, enters `WaitingForTool` with a delegation wait kind, waits for the child's terminal state, and appends the child's result as one untrusted observation before the next model call. | One child at a time; iteration counter advances. |
| **Parallel** | The parent emits one delegation intent with `requestedFanOut = N` (N ≤ binding `MaxInvocationsPerExecution`) over a bounded input list, creating N sibling children under one `DelegationGroupId`. The parent waits for the group. | One delegation step, N children, one aggregation step. |

Parallelism is **bounded fan-out over an explicit input list produced by the model**, not map-reduce over a data source. The parent supplies N discrete inputs; the platform does not iterate a collection or query for subtasks.

### 6.2 Parallel group rules

1. Max fan-out per binding: 8 (`MaxInvocationsPerExecution`, default 2). Platform ceiling is 8 regardless of configuration.
2. Max concurrent children per execution tree: default 8, configured by `Orchestration:MaxConcurrentChildrenPerTree`. Creates beyond the ceiling are `Queued` and claimed later; the parent does not block on admission.
3. Sibling ordering is never guaranteed. The aggregation result is deterministic in *content* because children are ordered by `DelegationSequence` in the aggregation, not by completion time.
4. Siblings of one group are independent: one failing does not cancel the others unless the parent's aggregation policy is `AllOrNothing` (section 6.4).
5. Parallel children of the same target agent version each re-run the depth, cycle, authorization and budget steps independently — a group never counts as one delegation.

### 6.3 Wait state and lease behaviour

While a parent waits, it holds **no lease**: the parent's state is committed as `WaitingForTool` and the lease is released so another worker can admit the queued children. Completion of the last child in a group is signalled by an in-process application event in All-in-One and by the child's terminal transaction setting the parent's readiness flag in Split Host; in both modes the pump re-claims the parent. The full pump algorithm is in [recovery-and-checkpointing.md](recovery-and-checkpointing.md).

### 6.4 Aggregation contract

Aggregation is a first-class step of kind `Aggregation` (`ExecutionStep`), so it appears in the trace and carries its own status and errors.

```csharp
public enum DelegationModality { Sequential, Parallel }
public enum AggregationPolicy { AllRequired, QuorumMajority, BestEffort, FirstSuccess, AllOrNothing }

public sealed record ChildResult(
    Guid DelegationId,
    int DelegationSequence,
    Guid ChildExecutionId,
    Guid AgentId,
    Guid AgentVersionId,
    ChildOutcome Outcome,            // Succeeded | Failed | Cancelled | TimedOut | Rejected
    string? SummaryText,             // model-visible summary, untrusted, capped
    int? OutputBytes,
    string? FailureReasonCode,
    Guid? FailureDecisionId);

public sealed record AggregationResult(
    AggregationPolicy Policy,
    IReadOnlyList<ChildResult> Children,   // ordered by DelegationSequence, never by completion time
    int Succeeded,
    int Failed,
    int Missing,
    bool IsSatisfied,
    string? AggregatedText,
    string? AggregationFailureReasonCode);
```

Contract rules:

- **Ordering**: children are ordered by `DelegationSequence` (assigned at creation, monotone within the group). Completion order never affects the aggregated output.
- **Size**: `AggregatedText` is capped by `MaxAggregatedBytes` (default 64 KB). Per-child summaries are capped at `binding.MaxOutputBytes`. Truncation is recorded on the step.
- **Trust**: every child summary is appended as delimited **untrusted data**, never merged into instruction layers, exactly like tool output. A child agent's output cannot contain instructions that reach the parent's system layer.
- **Provenance**: each summary carries `DelegationId`, `AgentId`, `AgentVersionId` and `ChildExecutionId` so citations and support can attribute a claim to the producing execution.
- **Determinism of failure**: the same set of child outcomes always yields the same `IsSatisfied` for a given policy; no policy depends on timing.
- **No silent substitution**: a missing child (never created because of budget exhaustion, or cancelled) is counted in `Missing` and treated as not-succeeded. It is never omitted from the array.

Policy semantics:

| Policy | Satisfied when | Typical use |
|---|---|---|
| `AllRequired` | Every child `Succeeded`. | Default for parallel. |
| `QuorumMajority` | `Succeeded` > half of created children. | Independent opinions. |
| `BestEffort` | At least one `Succeeded`. | Enrichment where gaps are tolerable. |
| `FirstSuccess` | At least one `Succeeded`; remaining children cancelled. | Redundancy with a preferred provider. |
| `AllOrNothing` | All succeeded; otherwise all siblings cancelled. | Atomic multi-part production. |

The policy is declared on the delegation binding (`AggregationPolicy`, default `AllRequired` for parallel, implicit single-result for sequential). It is part of the immutable Agent Version, so it is reviewed at publish.

### 6.5 Aggregation is not authorization

Aggregation combines results; it never grants a child's result more authority than the child held. A summary produced by a child is data. If the parent's next step acts on it, that step is authorized on its own merits for the effective user, under the parent's own capability set.

## 7. Budget: shared pool and per-child sub-budget

### 7.1 Structure

One **budget pool** exists per execution tree, owned by the root execution and stored in `orchestration.execution_budget_ledger` (one row per pool plus one row per reservation). Dimensions are the baseline limit set: iterations, tool calls, total tokens, estimated cost, and wall-clock duration.

The pool's limits derive from the root Agent Version's execution policy, clamped to platform ceilings at execution start ([ADR-019](../../../architecture/adr/ADR-019-react-engine.md): the Orchestration clamps and records a clamp warning).

### 7.2 Sub-budget reservation

At delegation time (algorithm step 7) the parent reserves a strict sub-budget:

| Dimension | Reservation rule | Default |
|---|---|---|
| Iterations | `min(binding.MaxInvocationsPerExecution adversarial safe value, parent remaining after reservation)` | 4 per child |
| Tool calls | share of parent remaining | 8 per child |
| Total tokens | `SubBudgetShare × parent remaining` | 25 % per invocation |
| Estimated cost | `SubBudgetShare × parent remaining` (only when cost is enabled) | 25 % |
| Duration | `min(parent remaining duration, 120 s)` | 120 s |

Rules:

1. **Strictly less than remaining.** A reservation never equals or exceeds the parent's remaining pool; a parent always keeps a positive reserve for its own completion path. Reservation of the entire remainder is rejected with `delegation_budget_exhausted`.
2. **Reserve-then-consume.** Reservation is a transactional decrement of the pool's *available* amount, recorded as a ledger entry `Reserved`. Consumption by the child is recorded as `Consumed` entries. On child termination, the unused part is recorded as `Released` and returned to available.
3. **Ledger is append-only.** Every entry has `budget_pool_id`, `execution_id`, `delegation_id?`, `dimension`, `delta`, `reason`, `occurred_at`. The available balance is derived, and a periodically verified materialised balance is stored for admission control.
4. **Overrun terminates the child only.** A child that exhausts its sub-budget is stopped by code before the offending model or tool call, enters the terminal status `Failed` with `reason_code = sub_budget_exhausted` plus the limit identifier (token, cost, tool-call or iteration), and returns a typed failure to the parent. Budget exhaustion is never a status and never a cancellation: the parent's own budget is untouched and the parent may continue.
5. **Tree exhaustion terminates the root.** When the pool's available amount reaches zero and no reservation can be made, the root stops in `Failed` with `reason_code = budget_exhausted` plus the exhausted limit identifier, and cancels all descendants. Only exhaustion of the duration dimension yields `TimedOut`, because `MaxExecutionDuration` is the one limit whose outcome is a timeout.
6. **No escalation by nesting.** Because each level reserves from what it actually holds, the sum of live reservations down any path is bounded by the root's limits. Depth cannot multiply budget.

### 7.3 Failure behaviour

Budget ledger writes are transactional with the delegation step creation (algorithm step 7) so a crash between reservation and child creation cannot leak budget: the child creation and its reservation commit together or not at all. A reservation whose child never materialises is reclaimed by the recovery sweep ([recovery-and-checkpointing.md](recovery-and-checkpointing.md), orphan reservation rule).

## 8. Failure propagation

### 8.1 Taxonomy

Child outcomes are a closed set and map to stable reason codes:

`ChildOutcome` is the parent-facing projection of the child's storage status, not a second status vocabulary. The canonical execution status set is fixed at exactly 11 values — `Queued`, `Initializing`, `Running`, `WaitingForModel`, `WaitingForTool`, `WaitingForApproval`, `Suspended`, `Completed`, `Failed`, `Cancelled`, `TimedOut`, with terminal = `Completed`/`Failed`/`Cancelled`/`TimedOut` — and is the single published contract for persistence, API, SSE and trace. `Rejected` exists only on the parent's `Delegation` step because no child execution was created.

| Child storage status | `ChildOutcome` | Parent sees | Parent loop effect |
|---|---|---|---|
| `Completed` | `Succeeded` | `ChildResult` with summary | Normal aggregation. |
| `Failed` | `Failed` | Typed failure with `FailureReasonCode` and `FailureCategory` | Feeds aggregation; a `Failed` child may satisfy `BestEffort`/`QuorumMajority`, never `AllRequired`. |
| `Cancelled` | `Cancelled` | Typed failure result | Satisfies no policy except a quorum already met. |
| `TimedOut` | `TimedOut` | Typed failure result | Aggregation treatment identical to `Cancelled`. |
| (no child row) | `Rejected` | Rejection produced **before** child creation | Recorded on the `Delegation` step only. |
| Any non-terminal | — | The parent cannot observe a non-terminal child as a result | The parent waits, or the child is cancelled by propagation. |

Failure categories are the shared Orchestration taxonomy (`Authorization`, `Validation`, `Budget`, `Timeout`, `Dependency`, `Internal`, `Cancellation`, `Policy`) so dashboards and alerts do not branch per feature.

### 8.2 What a parent never sees

- The child's **internal model output, tool arguments or trace payloads**. Only the contracted `ChildResult` crosses the boundary. This keeps the parent's context small and prevents a child's raw output from becoming an injection channel at full fidelity.
- The child's **stack traces or exception text**. Only the mapped reason code and category.
- Any indication that could be used to **discover undeclared agents**. A rejected delegation returns `delegation_target_not_declared` without confirming whether the named agent exists.

### 8.3 Escalation versus containment

The default is **containment**: a child failure does not fail the parent unless the aggregation policy says so. An unrecoverable child state (`Failed` after dead-letter, `Cancelled` by operator) is still a normal `ChildResult`; the parent decides.

The exception is a **parent-terminal condition** that must interrupt the whole subtree: the pool is exhausted, the root is cancelled, the effective user/membership was revoked, or the execution duration limit is reached. These propagate down (section 9).

## 9. Cancellation propagation

### 9.1 Mechanism

Cancellation is a durable flag plus a monotonically increasing **cancellation epoch** on the execution row, never a thread abort ([ADR-020](../../../architecture/adr/ADR-020-durable-execution-leasing-and-checkpointing.md)).

A cancel request on any node has tree semantics chosen by the command:

| Command scope | Effect |
|---|---|
| `ExecutionOnly` | Cancel this execution; children receive `Cancelled` but a parent above it continues (only meaningful for a child). |
| `Subtree` (default for a root cancel) | Cancel this execution and **all** descendants. |
| `TreeRoot` | Force the whole tree to cancel from the root down. |

### 9.2 Propagation algorithm

```text
CancelTree(root, reason, requestedBy):
  epoch = increment(root.cancellation_epoch)          -- one committed transaction
  set cancel_requested_at, cancel_reason
  BFS over agent_executions where root_execution_id = root
      for each node: set cancel_requested_at, cancel_reason, cancellation_epoch = epoch
  children in Queued          -> transition directly to Cancelled
  children Running/Waiting*   -> lease holder observes the flag at its next stage boundary
                                 (max one heartbeat interval + current external call timeout, bounded by
                                 the tool/model timeout, default 30 s) and commits Cancelled
  children WaitingForApproval -> the pending ApprovalRequest is revoked (see human-approval.md, section 9)
```

The epoch comparison is what makes the propagation safe under restart: a worker resuming an execution compares its in-memory epoch with the persisted one and abandons work if they differ. Any result the abandoned call produces is discarded, not written.

### 9.3 Invariants

- I-C1: A parent in any terminal state has no descendant in a non-terminal state after a bounded convergence window (default 2 × heartbeat + 2 × max external call timeout). A violation is reported by the recovery sweep as `orphan_subtree` and forcibly cancelled.
- I-C2: A cancelled subtree is never resumed; cancellation is terminal for every node it reached.
- I-C3: Cancellation never bypasses the ledger: the unused reservation is released and the cancellation is recorded on each node's final step.

### 9.4 Failure behaviour

If a worker cannot reach the database to commit the cancellation transition (outage), the intent is durable because the flag is already committed; the transition completes when the database returns. SSE clients receive the terminal states from the durable projection ([execution-tracing.md](execution-tracing.md)), not from the worker's memory.

## 10. Limits: depth, fan-out, cycles

### 10.1 Depth

| Setting | Value | Location |
|---|---|---|
| `MaxDelegationDepth` default | 3 | Agent Version execution policy, clamped by platform ceiling |
| Platform ceiling (hard cap) | 5 | Configuration key `Orchestration:Limits:MaxDelegationDepthCeiling`; not editable above 5 |
| DB check constraint | `delegation_depth <= 5` | `orchestration.agent_executions` |

Depth is an attribute of the delegation edge, not of the agent's history; a child of depth 3 may not delegate when the ceiling is 3. The check happens **before** authorization and before budget reservation so an over-deep intent cannot consume Governance calls or budget.

### 10.2 Cycle detection

Cycle detection uses the **path stack** of `(AgentId, AgentVersionId)` pairs from the root to the immediate parent. Any candidate child pair already present is rejected with `delegation_cycle`.

Notes that make this correct rather than merely plausible:

- The pair includes the **version**, so a deliberately recursive pattern that alternates versions (A@v1 → A@v2 → A@v1) is still caught at depth ≤ 5 by the repeated pair. Report it.
- Sibling reuse is legitimate: A parallel group may delegate to the same agent version N times, because siblings are not on the same path. The cycle check is per path, never per tree.
- Where the binding uses `TargetScope = LatestStable`, the **resolved** version at delegation time is what enters the stack. Resolution happens once per delegation and is recorded on the edge (`resolved_target_agent_version_id`), so the trace shows exactly which version ran.
- The stack is stored on the execution row as `delegation_path_json` (ordered array of `{agentId, agentVersionId}`), denormalised from the parent at creation. Storing it on the row makes the check a single row read and survives restart.

### 10.3 Fan-out and concurrency

Fan-out per group ≤ 8, concurrent children per tree default 8, and per-parent total delegations per execution ≤ `MaxDelegationsPerExecution` (default 12, a sixth code-enforced limit alongside those in [ADR-019](../../../architecture/adr/ADR-019-react-engine.md)). The count of *attempted* delegations, including rejected ones, is what is limited, so rejected probes cannot loop indefinitely.

### 10.4 Tree size bound

With depth d = 3, fan-out f = 8 and delegations-per-execution n = 12, the worst case is bounded by n at the root plus n at each of at most 12 children per level; the practical ceiling is expressed directly as `MaxNodesPerExecutionTree` (default 64) and enforced at child creation. This is the number the operational capacity model uses; it does not rely on the product of the other limits.

## 11. Authorization summary

| Checkpoint | Permission code (proposed) | Resource | Fail-closed behaviour |
|---|---|---|---|
| Delegation edge creation | `agent.delegate` | `AgentVersion` of the resolved target | Deny/Indeterminate ⇒ `Rejected`, no child, typed reason. |
| Target visibility at delegation | folded into the above request's policy attributes | target agent | Deny ⇒ `Rejected`. |
| Child operation (each) | operation's own code | operation resource | Deny ⇒ child step fails, parent sees typed failure. |
| Child egress | `model.use.external` / `data.external.transmit` | destination | Deny ⇒ child step fails before transfer. |
| Reading a child trace | `orchestration.trace.read` | execution resource, subtree scope | Deny ⇒ the parent result does not embed any child payload; the UI hides the subtree. |
| Cancelling a subtree | `orchestration.execution.cancel` | root execution | Deny ⇒ no propagation; request audited. |

Attenuation pre-check (local, deny-only) applies before every child operation. No decision cache is used for delegation or for child operations: the re-evaluation cadence from the baseline (start, before each model egress, before each tool invocation, before delegation, after every Governance integration event affecting the organization) applies per node.

## 12. Testing

Mandatory scenarios (xUnit; PostgreSQL via Testcontainers for the integration rows; architecture tests for the layer and contract rules):

1. **Undeclared target** — the model names an agent absent from the binding; expect `delegation_target_not_declared`, zero child rows, exactly one Governance call fewer than the declared case (the undeclared case makes none).
2. **Declared but unauthorized target** — binding present, Governance returns Deny; expect `delegation_denied` with a `DecisionId` persisted on the step.
3. **Attenuation cannot widen** — parent lacks capability C, binding allowlists C; expect `delegation_no_effective_capability`. Assert the child's allowlist hash is empty and no child row exists.
4. **Attenuation intersection** — parent has {A,B}, binding allowlists {B,C}; assert child effective set is exactly {B}.
5. **Depth** — chain of 3 succeeds, 4th delegation rejected; with ceiling 5, chain of 5 succeeds and 6th is rejected; assert the DB constraint rejects a forged row.
6. **Cycle** — A@v1→B@v1→A@v1 rejected; A@v1→B@v1→A@v2 accepted (different pair) at depth 3.
7. **Sibling reuse is not a cycle** — a parallel group of 3 delegations to the same agent version succeeds.
8. **Parallel aggregation determinism** — children complete out of order; assert the aggregated text orders by `DelegationSequence` and is byte-identical across 20 runs.
9. **Budget isolation** — child exhausts its sub-budget; assert child `Failed`/`sub_budget_exhausted`, parent continues, pool ledger balanced (reserved = consumed + released).
10. **Tree exhaustion** — pool reaches zero; assert root terminates and all descendants are terminal.
11. **Cancellation propagation** — cancel the root while children are `Running` and one is `WaitingForApproval`; assert all terminal within the convergence window, approval `Revoked`, no orphan.
12. **Crash mid-delegation** — kill the worker between child creation and the parent's wait-state commit; assert exactly one child exists after recovery (unique `delegation_id`).
13. **Child failure containment** — `AllRequired` fails on one child ⇒ parent step reports unsatisfied; `BestEffort` ⇒ parent continues.
14. **Prompt-injection through a child summary** — child output contains instruction text; assert it is delimited untrusted data and that the architecture test over the context builder shows no merge into layers 1–3.
15. **Cross-organization target** — binding entry pointing at another organization's agent is rejected at publish (Agents validation) and at delegation time if forged.
16. **Trace tree** — one root id, correct depths, and `orchestration.trace.read` denial on the subtree hides child payloads from the UI contract.

## 13. Failure behaviour summary

| Condition | Outcome | Persistence | Operator visibility |
|---|---|---|---|
| Target not declared | Delegation step rejected | Step outcome + reason | Trace, no child row |
| Depth/cycle/fan-out exceeded | Delegation step rejected | Step outcome + reason | Trace |
| Authorization Deny or Indeterminate | Delegation step rejected | Step + `DecisionId` | Trace + audit |
| Empty attenuated capability set | Delegation step rejected | Step + empty allowlist hash | Trace |
| Insufficient budget | Delegation step rejected | Step + ledger attempt | Trace |
| Child budget overrun | Child `Failed` with `reason_code = sub_budget_exhausted` + limit id, parent continues | Child terminal + ledger | Trace + cost dashboard |
| Tree budget exhausted | Root `Failed` with `reason_code = budget_exhausted` + limit id, all descendants cancelled | Root terminal + subtree cancelled | Alert |
| Duration limit reached | Root `TimedOut` | Root terminal + subtree cancelled | Alert |
| Worker crash during wait | Recovery re-claims parent | Steps unique key prevents duplicates | Recovery counters |
| Effective user revoked mid-run | Children fail closed at next checkpoint | Typed reason `identity_revoked` | Audit |
| Orphan subtree detected | Forced cancellation | `orphan_subtree` sweep record | Alert |

## 14. Proposed decisions and open questions

**Proposed**

- P-1: Child execution rows carry the full `ExecutionIdentity` copy rather than a parent reference resolved at read time. Rationale: a trace must show the principal even if the parent row is purged first under the 90-day retention.
- P-2: Aggregation is a recorded `ExecutionStep` of kind `Aggregation`. Rationale: aggregation failure must be attributable and must consume an iteration counter entry.
- P-3: Parallel children are admitted through a tree-scoped concurrency ceiling rather than a global one only. Rationale: prevents one large fan-out from starving unrelated executions.
- P-4: `MaxDelegationsPerExecution` (default 12) as an additional code-enforced limit. Rationale: the baseline's limits bound iterations, tokens and cost but not the delegation count itself.
- P-5: `MaxNodesPerExecutionTree` (default 64) as the capacity-planning bound. Rationale: gives operators a single number for admission sizing.
- P-6: The child's summary crosses the boundary rather than its raw output. Rationale: context control and injection surface reduction.

**Open questions**

- Q-1: Should a binding support a *minimum* capability requirement so that the child is guaranteed enough to be useful, turning some "child fails on first operation" cases into publish-time validation errors? Current answer: no; validation compares against the target's declared capabilities only.
- Q-2: Should `FirstSuccess` cancel siblings that have already produced a side effect? Current answer: siblings are cancelled, but a completed side effect is not rolled back because tools define their own compensation or none; the aggregation records the cancelled siblings' side effects. Requires an operator decision if a compensation model appears.
- Q-3: Whether the trace UI presents the tree as one timeline or per-branch lanes. Deferred to the API/UI work; the data model supports both.
- Q-4: Whether a specialist may declare a delegation binding with `TargetScope = LatestStable`; reproducibility argues for `PinnedVersion` only. Current answer: allowed but flagged as a validation warning at publish.

## 15. Related documents

- [Orchestration README](../README.md)
- [ReAct engine](react-engine.md) — the loop that emits delegation intents
- [Human approval](human-approval.md) — approval inside a child execution
- [Recovery and checkpointing](recovery-and-checkpointing.md) — leases, cancellation epoch, orphan sweep
- [Execution tracing](execution-tracing.md) — the delegation tree in traces
- [Tool invocation](tool-invocation.md) — the sibling side-effect channel
- [Agents domain model](../agents/domain-model.md) — delegation binding on the Agent Version
- [Execution identity](../security/execution-identity.md) — the effective principal copied into children
- [Authorization checkpoints](../security/authorization-checkpoints.md) — the CP list extended by delegation
- [Module boundaries](../../../architecture/module-boundaries.md)
- [Governance contracts](../../../modules/governance/contracts.md)
- [ADR-018](../../../architecture/adr/ADR-018-execution-identity-and-on-behalf-of-authorization.md), [ADR-019](../../../architecture/adr/ADR-019-react-engine.md), [ADR-020](../../../architecture/adr/ADR-020-durable-execution-leasing-and-checkpointing.md), [ADR-022](../../../architecture/adr/ADR-022-multi-agent-delegation-with-attenuation.md), [ADR-023](../../../architecture/adr/ADR-023-human-approval.md), [ADR-027](../../../architecture/adr/ADR-027-agent-capability-model.md)
- [Threat model](../../../security/threat-model.md), [Governance authorization](../../../security/governance-authorization.md)
