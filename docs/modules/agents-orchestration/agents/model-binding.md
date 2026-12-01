# Agent Model Binding

## 1. Purpose and ownership split

An Agent Version binds to **exactly one reasoning model profile version** and **optionally one embedding model profile version**. The binding is the seam between two modules:

| Concern | Owner |
|---|---|
| Which profile version the agent requires, the fallback chain, the budget ceilings, local-only constraint | **Agents** (stored in the immutable version) |
| Profile definition, profile versioning, provider/runtime configuration, capability metadata, availability, routing, adapter selection | **Models** ([models integration](../integration/models-integration.md)) |
| Capability negotiation with the runtime and the actual provider call | **Models** (gateway) |
| Choosing when to invoke a model, retry and step orchestration | **Orchestration** |
| Deciding whether egress to a remote provider is permitted | **Governance** (CP-09, CP-12) |

The Agents module never holds provider credentials, provider URLs, token counts, or routing logic. It stores scalar references plus declarative requirements, and it validates them at publish time.

## 2. Scope: reasoning and embedding

| Binding | Cardinality | Required | Purpose |
|---|---|---|---|
| Reasoning model binding | exactly 1 | yes | Generation, tool-call proposal, planning steps |
| Embedding model binding | 0 or 1 | no | Declared when the agent's knowledge bindings require embeddings with a specific dimension or when the agent is used for indexing tasks |

Rationale for keeping embedding binding optional: retrieval normally uses the Retrieval module's configured embedding profile; an agent needs its own embedding binding only when it must pin dimensions or a provider for reproducibility. **Proposed** P1.

The embedding binding is validated independently: its dimension must match the indexed chunk dimensions of every bound knowledge source at publish time (`model_binding.embedding_dimension_mismatch`).

## 3. Binding contract (illustrative)

```csharp
namespace Hoshiv.Agents.Contracts;

public sealed record ModelBindingSnapshot(
    Guid ReasoningModelProfileVersionId,
    Guid? EmbeddingModelProfileVersionId,
    IReadOnlyList<string> RequiredModelCapabilities,   // e.g. "tool_calling", "structured_output"
    IReadOnlyList<ModelFallbackEntry> FallbackChain,
    ModelBudgetCeiling Budget,
    bool LocalOnly,
    bool AllowUnavailableAtPublish);

public sealed record ModelFallbackEntry(
    Guid ModelProfileVersionId,
    int Order,
    bool MustBeLocal);

public sealed record ModelBudgetCeiling(
    int MaxInputTokens,
    int MaxOutputTokens,
    int MaxModelInvocationsPerExecution,
    decimal? MaxCostPerExecution,
    string? CostCurrency);
```

`RequiredModelCapabilities` uses Models' capability vocabulary (technical properties), **not** the `cap:` agent capability namespace. The mapping from an agent capability such as `cap:tool.invoke` to a technical requirement such as `tool_calling` belongs to validation, not to storage.

## 4. Budget ceilings

All limits are ceilings: the effective limit per execution is the **minimum** of the version ceiling, the organization's limit, and the platform maximum (baseline section 5). Orchestration enforces them; Agents only validates that the ceiling is within the platform maximum.

| Limit | Default in a new agent | Platform maximum | Enforced by |
|---|---|---|---|
| `MaxInputTokens` per model invocation | 16 000 | 128 000 | Models gateway (reject over-budget request) |
| `MaxOutputTokens` per model invocation | 2 048 | 16 384 | Models gateway |
| `MaxModelInvocationsPerExecution` | 20 | 100 | Orchestration |
| `MaxCostPerExecution` | unset | operator-configured | Orchestration ledger |
| `TimeoutSeconds` (execution) | 300 | 3 600 | Orchestration |

Budget exhaustion drives the execution to the terminal state `Failed` with `reason_code = budget_exhausted` and the identifier of the exceeded limit (`MaxInputTokens`, `MaxOutputTokens`, `MaxModelInvocationsPerExecution` or `MaxCostPerExecution`); it is **not** retried automatically. Only a `MaxExecutionDuration` overrun is terminal `TimedOut`, and that limit is enforced by Orchestration, not by this binding. A ceiling above the platform maximum is a publish-time error (`model_binding.budget_exceeds_platform_max`).

## 5. Publish-time validation of the binding

| Check | Code | Severity |
|---|---|---|
| The reasoning profile version exists and is available to the agent's organization | `model_binding.unresolved` | Error |
| The reasoning profile version is `Published` in Models (not draft, retired) | `model_binding.version_not_published` | Error |
| Every required technical capability is present in the profile version | `model_binding.capability_missing` | Error |
| Each fallback entry exists, is published, and supports every required capability | `model_binding.fallback_missing` | Error |
| `LocalOnly = true` requires every entry (primary and fallbacks) to be local | `model_binding.local_only_violation` | Error |
| `MustBeLocal` on a fallback entry must be satisfiable | `model_binding.fallback_not_local` | Error |
| Budget ceilings within platform maxima | `model_binding.budget_exceeds_platform_max` | Error |
| Embedding profile version dimension matches bound knowledge indexes | `model_binding.embedding_dimension_mismatch` | Error |
| `cap:tool.invoke` declared requires `tool_calling` support | `capability.tool_without_model_support` | Error |
| `cap:output.structured` declared requires `structured_output` support | `capability.tool_without_model_support` | Error |
| Organization has an approved route to the profile's provider (governance attribute) | `model_binding.route_not_approved` | Error |

## 6. Delivery-time resolution (Models owns, Agents declares)

```mermaid
sequenceDiagram
    participant Orch as "Orchestration"
    participant Ag as "Agents Contracts"
    participant Mdl as "Models"
    participant Gov as "Governance PDP"
    participant Adp as "Model Adapter"

    Orch->>Ag: GetVersionSnapshot(agentVersionId)
    Ag-->>Orch: ModelBindingSnapshot
    Orch->>Mdl: ResolveRoute(profileVersionId, requiredCapabilities, localOnly)
    Mdl-->>Orch: Route or Unavailable reason
    Orch->>Gov: Evaluate model invocation (CP-09) with destination and classification
    Gov-->>Orch: Allow, Deny or obligations
    alt Route unavailable
        Orch->>Mdl: ResolveRoute(next fallback entry)
        Mdl-->>Orch: Route or Unavailable reason
    else Route available
        Orch->>Adp: Invoke with normalized request
        Adp-->>Orch: Streamed or complete response
    end
```

Rules:

1. Agents supplies the ordered fallback chain; Models decides whether an entry is currently routable. Orchestration walks the chain in order and never skips an entry without recording the reason.
2. Every fallback step is a **new egress decision**: the governance checkpoint (CP-09) is re-evaluated for the new destination and the obligations may differ. A fallback to a remote provider is not permitted merely because the primary was local.
3. A fallback may not violate `LocalOnly` or `MustBeLocal`; if all entries are unroutable the step fails with `model_unavailable` and the execution ends in `Failed` with `reason_code = model_unavailable` (or moves to `Suspended` when Governance itself was unavailable, baseline section 7).
4. The route actually used (`ModelProfileVersionId`, provider route kind, adapter version) is recorded on every `model_invocations` row by Orchestration.

## 7. Behaviour when a profile version becomes unavailable, deprecated or retired

Models owns profile-version lifecycle; Agents owns the reaction. The reaction is **never** a silent re-pin of the agent version or of a session.

| Models event | New session selection | Existing session (pinned) | Running execution | Agent version status |
|---|---|---|---|---|
| `ModelProfileVersionDeprecated` | Still selectable; a warning is shown to the agent publisher | Unaffected | Unaffected | Unchanged |
| `ModelProfileVersionRetired` | The agent version becomes **unpublishable for new sessions**: session creation returns 409 `model_profile_unavailable` until the agent is re-bound and republished | The next turn attempts the fallback chain; if a routable fallback exists the turn proceeds and records the fallback; otherwise the turn fails with 409 `model_profile_unavailable` and an operator task is created | Completes under the policy and route captured at start | `LatestStableVersionId` unchanged; the agent is flagged `binding_degraded` in the operator report |
| Profile version deleted (should be impossible for published versions) | Same as retired | Same as retired | Same | Same |
| Provider unreachable (transient) | Unaffected | Fallback chain applies per invocation | Fallback chain applies; retries follow [ADR-020](../../../architecture/adr/ADR-020-durable-execution-leasing-and-checkpointing.md) | Unchanged |
| Required capability lost from a runtime | Unaffected | Falls back only if a fallback supports the capability; otherwise `capability_unavailable` | Same | Unchanged |

### 7.1 Why no automatic re-pin

Changing the model profile of a running session changes behaviour observably (different reasoning quality, different tokenizer, potentially different output format). [ADR-017](../../../architecture/adr/ADR-017-session-snapshot-semantics.md) requires an explicit, recorded `SessionMigration`; the fallback chain is not a re-pin because it is declared in the immutable version and recorded per invocation.

### 7.2 Operator remediation path

1. The operator sees the `binding_degraded` flag and the affected agents through the operator report.
2. The publisher edits the draft: re-binds to a supported profile version, re-validates, publishes a new version (new `VersionNumber`).
3. Sessions are migrated explicitly through `SessionMigration` ([versioning-and-publishing.md](versioning-and-publishing.md) section 9), which changes the model profile version together with the agent version pin.

## 8. Local-only constraints

Three independent controls must all permit a remote call; any one denial blocks it:

| Control | Owner | Effect |
|---|---|---|
| `ModelBinding.LocalOnly` / `cap:egress.local_only` | Agents (version content) | The version declares that no entry in its chain may be remote; Models refuses to route to a remote provider for this version |
| Organization egress policy and classification | Governance | Remote use of `Internal` and above requires explicit policy permission |
| Deployment offline mode | Operations | The runtime may have no network path at all ([deployment model](../../../operations/deployment-model.md) section 3) |

`LocalOnly` is validated at publish time (all entries local) and re-checked by Models at routing time; it is deliberately **not** overridable by an organization policy. This is the one place where a declaration strictly narrows: it can never be relaxed later without publishing a new version.

## 9. Pinning semantics

| Question | Answer |
|---|---|
| What does the agent version pin? | A `ModelProfileVersionId`, never a profile, provider, endpoint or model name. |
| What does a session pin? | The `ModelProfileVersionId` recorded at session creation, copied from the agent version. |
| Does a Models profile update propagate? | No. Publishing a new profile version does not move any agent version or session. Only a new Agent Version (with the new reference) plus an explicit `SessionMigration` moves a session. |
| What does the fallback chain pin? | Also profile version ids, so a fallback cannot silently drift to a new profile version. |
| Can a session use a fallback? | Yes, per invocation, recorded — a recorded route decision, not a configuration change. |

## 10. Persistence

`agents.agent_version_model_bindings` (one row per draft/published version) holds the scalar references, `local_only`, `allow_unavailable_at_publish`, budget ceilings and required capabilities; fallback entries are a child table or an ordered jsonb array. Physical definition: [agents schema](../persistence/agents-schema.md).

Invariants enforced by the application at publish time:

1. Exactly one reasoning binding per version; at most one embedding binding.
2. Every profile version referenced belongs to the agent's organization or is a platform-wide profile approved for it.
3. Fallback entries have unique `Order` values starting at 1.
4. `LocalOnly = true` implies every entry has `MustBeLocal = true`.
5. Budget ceilings satisfy `0 < value <= platform maximum`.

## 11. Authorization

| Operation | Checkpoint | Permission (proposed) |
|---|---|---|
| Read the model binding | CP-02 | `agent.read` |
| Edit the model binding in a draft | CP-03 | `agent.update` |
| Publish a version with the binding | CP-15 | `agent.publish` |
| Execute with a remote profile | CP-09 | Permission `model.use.external` plus the egress policy evaluation; the version must also declare `cap:model.use.external` |
| Transmit data to an external system | CP-12 | Permission `data.external.transmit`; the version must also declare `cap:data.external.transmit` |

A model binding never grants execution rights and never selects a provider account for the user; billing and credentials are Models' concern.

## 12. AllowUnavailableAtPublish

**Proposed** P2. `AllowUnavailableAtPublish = true` permits publishing a version whose bound profile version is temporarily unavailable (for example during a provider outage) as long as the profile version exists and is not retired. Rationale: an outage must not block an unrelated configuration change, and execution still fails closed if the model stays unavailable. Default is `false`; when `true` the validation downgrades `model_binding.unresolved` to a warning `model_binding.unresolved_allowed`.

## 13. Failure behaviour

| Failure | Behaviour |
|---|---|
| Models contracts unavailable at validation | Validation status `DependencyUnavailable`; publish refused |
| No routable route at execution start | Execution fails with `model_unavailable` before any step is recorded as started; no partial budget is consumed |
| Route becomes unavailable mid-execution | Orchestration retries per [ADR-020](../../../architecture/adr/ADR-020-durable-execution-leasing-and-checkpointing.md), then walks the fallback chain, then fails the step with `model_unavailable` |
| All fallbacks exhausted | Step fails; execution reaches terminal state `Failed` with `reason_code = model_unavailable`; dead letter per baseline section 5 |
| Governance unavailable during the egress check | Fail closed: Deny; execution moves to `Suspended` per baseline section 7 |
| Budget ceiling exceeded | Execution reaches terminal state `Failed` with `reason_code = budget_exhausted` plus the exceeded limit identifier; never retried. `BudgetExhausted` is a reason code, not a status |

## 14. Testing

| # | Test | Type | Expected |
|---|---|---|---|
| M-1 | Bind to an unpublished (draft) profile version | Validation | `model_binding.version_not_published` |
| M-2 | Structured output declared, profile without support | Validation | `model_binding.capability_missing` |
| M-3 | `LocalOnly` with a remote primary | Validation | `model_binding.local_only_violation` |
| M-4 | `LocalOnly` with a remote fallback entry | Validation | `model_binding.local_only_violation` |
| M-5 | Budget ceiling above the platform maximum | Validation | `model_binding.budget_exceeds_platform_max` |
| M-6 | Embedding dimension mismatch with a bound index | Validation | `model_binding.embedding_dimension_mismatch` |
| M-7 | Profile retired after publish, fallback available | Execution integration | Turn proceeds via fallback; route recorded; agent flagged `binding_degraded` |
| M-8 | Profile retired, no fallback | Execution integration | Turn fails 409 `model_profile_unavailable`; operator task created; session pin unchanged |
| M-9 | Fallback to a remote provider denied by egress | Execution integration | Fallback skipped with a recorded denial; next entry considered |
| M-10 | Fallback chain ordering | Execution integration | Entries attempted strictly in `Order` |
| M-11 | Provider profile update does not move sessions | Integration | Session pin and routes unchanged |
| M-12 | `AllowUnavailableAtPublish = false` during an outage | Integration | Publish refused |
| M-13 | `AllowUnavailableAtPublish = true` during an outage | Integration | Publish succeeds with a warning; execution fails closed while unavailable |
| M-14 | Session migration changing the model profile | Integration | Migration requires the same approval as a route change; pin updated atomically |

## 15. Proposed decisions and open questions

| # | Decision | Rationale | Open question |
|---|---|---|---|
| P1 | Embedding binding optional per agent version | Retrieval owns the default embedding profile; per-agent binding exists for dimension pinning | Whether multi-index agents need more than one embedding binding |
| P2 | `AllowUnavailableAtPublish` opt-in | An outage must not block unrelated configuration changes | Whether it should be restricted to platform operators |
| P3 | Fallbacks are explicit profile version ids, not a "same class" selector | A selector would reintroduce provider-dependent routing into version content | Whether Models should offer an approved fallback policy as an alternative (proposal: not in V1) |
| P4 | `LocalOnly` is not overridable by organization policy | Local-first is a product invariant | Interaction with a future "approved cloud" organization setting |
| — | Should `cap:egress.local_only` and `LocalOnly` be duplicated | Open | Proposal: `LocalOnly` is the stored field; the capability code mirrors it for the capability gate and both are written by one command |

## 16. Related documents

- [Agents domain model](domain-model.md)
- [Versioning and publishing](versioning-and-publishing.md)
- [Capabilities and permissions](capabilities-and-permissions.md)
- [Models integration](../integration/models-integration.md)
- [Knowledge integration](../integration/knowledge-integration.md)
- [Authorization checkpoints](../security/authorization-checkpoints.md)
- [Deployment model](../../../operations/deployment-model.md)
- [ADR-0003 — Model runtime abstraction](../../../architecture/adr/0003-runtime-abstraction.md)
- [ADR-0005 — Local-first and offline-capable product](../../../architecture/adr/0005-local-first-and-offline.md)
- [ADR-016 — Immutable agent versioning](../../../architecture/adr/ADR-016-immutable-agent-versioning.md)
- [ADR-017 — Session snapshot semantics](../../../architecture/adr/ADR-017-session-snapshot-semantics.md)
