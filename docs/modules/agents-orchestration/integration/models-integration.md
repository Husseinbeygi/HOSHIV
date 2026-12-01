# Models Integration — Profiles, Capabilities, Routing and Fallback

Status: **Proposed**. This document defines the boundary between Orchestration/Agents and the Models module: who decides what a model must be, who selects and invokes it, the contracts each side exposes and consumes, and the synchronous-versus-event-driven choice for every interaction.

## 1. Ownership split

| Concern | Owner |
|---|---|
| Model providers, endpoints, credentials references, runtime adapters | **Models** |
| Model profiles and their immutable versions, capability metadata, availability, routing and fallback execution | **Models** |
| Capability discovery, request normalisation, timeout and cancellation, safe-operation retry, usage reporting | **Models** (gateway) |
| Which profile version an agent requires, the fallback chain it permits, its budget ceilings, its local-only constraint | **Agents** (stored in the immutable Agent Version) |
| When to call a model, iteration limits, context assembly, token and cost accounting against the execution budget | **Orchestration** |
| Whether invoking the model and whether transmitting data externally are permitted | **Governance** (CP-09 and CP-12) |

The Agents module never stores a provider URL, a credential, a token count or routing logic; it stores a `ModelProfileVersionId` plus declarative requirements and validates them at publish time ([model binding](../agents/model-binding.md)). Orchestration never negotiates with a runtime.

| # | Invariant |
|---|---|
| MI-1 | Execution pins **one** `ModelProfileVersionId` for the whole execution; it never changes mid-execution ([ADR-017](../../../architecture/adr/ADR-017-session-snapshot-semantics.md)). |
| MI-2 | The fallback chain is declared in the immutable Agent Version and executed by Models; it is **not** a re-pin and is recorded per invocation. |
| MI-3 | A missing required model capability fails before any inference request is sent; it never degrades silently. |
| MI-4 | No model call is made without a CP-09 decision, and no remote call without a CP-12 decision. |
| MI-5 | Usage and cost reported by Models are accounted against the execution budget before the next iteration ([Orchestration domain model](../orchestration/domain-model.md) section 5.3). |
| MI-6 | Model output is untrusted data in every path; it never mutates status, budget, pins or authorization state. |

## 2. Synchronous versus event-driven

| Interaction | Choice | Why |
|---|---|---|
| Publishing an agent version with a model binding | **Sync** `IModelProfileVersionResolver` and `IModelCapabilityCatalog` | Publish must refuse a binding that cannot be satisfied; an asynchronous check would publish an unrunnable version |
| Resolving the pinned profile version at execution start | **Sync** `IModelProfileVersionResolver` | The execution cannot proceed without knowing the route |
| Capability negotiation per invocation | **Sync** `IModelCapabilityCatalog` and gateway validation | A capability loss must prevent the call, not be discovered after it |
| Model invocation | **Sync** `IChatCompletionClient` (streaming variant returns an asynchronous delta sequence) | The loop is blocked on the answer; the model call is the iteration |
| Availability and health | **Sync** `IModelRuntimeHealthCheck` for admission; **Async** `ModelProfileVersionDeprecated` and `ModelProfileVersionRetired` events for reporting | Admission must be current; reporting may lag |
| Operator notification that agents bind a retired profile version | **Async** integration events | An operator report is not a security gate |

## 3. Models contracts consumed (published by Models)

```csharp
namespace Hoshiv.Models.Contracts;

public sealed record ModelProfileVersionDescriptor(
    Guid ModelProfileVersionId, Guid ModelProfileId, string ModelIdentifier, string RouteKind,
    bool IsLocal, string RoutingClass, ModelCapabilities Capabilities,
    int MaxContextTokens, int MaxOutputTokens, bool IsDeprecated, bool IsRetired);

public sealed record ModelCapabilities(
    bool ToolCalling, bool StructuredOutput, bool Streaming, bool Cancellation,
    int ContextWindowTokens, int EmbeddingDimensions, string InstructionStyle);

public interface IModelProfileVersionResolver
{
    Task<ModelProfileVersionDescriptor?> ResolveAsync(
        Guid modelProfileVersionId, Guid organizationId, CancellationToken ct);
}

public interface IModelCapabilityCatalog
{
    Task<ModelCapabilities> GetCapabilitiesAsync(Guid modelProfileVersionId, CancellationToken ct);
}

public sealed record ChatMessagePart(string Kind, string Label, string Content, ClassificationLevel Classification);

public sealed record ChatCompletionRequest(
    Guid ModelProfileVersionId, IReadOnlyList<ChatMessagePart> Parts,
    Guid ExecutionId, Guid CorrelationId, int MaxOutputTokens, int MaxContextTokens,
    bool RequiresToolCalling, bool RequiresStructuredOutput, string? JsonSchema,
    IReadOnlyList<Guid> PermittedFallbackProfileVersionIds,
    TimeSpan Timeout, ClassificationLevel MaxClassification);

public sealed record ChatCompletionResult(
    string Outcome, string? FinishReason, IReadOnlyList<ToolCallProposal> ToolCalls,
    string? TextContent, int InputTokens, int OutputTokens, string? ModelIdentifier,
    Guid ModelProfileVersionId, bool UsedFallback, string? FailureCategory, string? FailureReasonCode);

public interface IChatCompletionClient
{
    Task<ChatCompletionResult> CompleteAsync(ChatCompletionRequest request, CancellationToken ct);
    IAsyncEnumerable<ChatDelta> StreamAsync(ChatCompletionRequest request, CancellationToken ct);
}

public interface IModelRuntimeHealthCheck
{
    Task<ModelRouteHealth> GetHealthAsync(Guid modelProfileVersionId, CancellationToken ct);
}
```

`IChatCompletionClient`, `IEmbeddingClient`, `IModelCapabilityCatalog` and `IModelRuntimeHealthCheck` are the capability-based interfaces fixed in name by [ADR-0003](../../../architecture/adr/0003-runtime-abstraction.md); their members above are **Proposed**. Concrete provider and runtime SDK types live only inside Models adapters and never appear in these records.

## 4. Orchestration's obligations toward Models

| Obligation | Detail |
|---|---|
| Send structured, labelled parts | Instruction layers 1 to 3, the conversation window, retrieved segments and the current user message are separate `ChatMessagePart` values with distinct labels and classifications. Merging them into one undifferentiated string would erase the instruction/data boundary ([prompt injection defence](../security/prompt-injection-defense.md)). |
| Never send an unauthorized or over-classified part | Every part carries the classification of its source; `MaxClassification` is the maximum egress class permitted by policy for this execution. |
| Bound the request | `MaxContextTokens` and `MaxOutputTokens` come from the effective execution budget, not from the model's maximum. |
| Persist decision references before the call | CP-09 and, for a remote route, CP-12 references are committed on the step before dispatch ([Orchestration domain model](../orchestration/domain-model.md) section 6.3). |
| Account usage after the call | Tokens and cost are settled against the ledger before the next iteration; a crash mid-call still consumes the reservation. |
| Treat the answer as data | Text is parsed by the engine's typed parser; tool calls are *proposals* validated and authorized before execution. |

## 5. Models' obligations toward Orchestration

| Obligation | Detail |
|---|---|
| Enforce egress before transfer | The gateway checks the resolved destination against egress policy at CP-12 before opening any connection; a denied transfer never leaves the process ([security architecture](../../../security/security-architecture.md) section 6). |
| Honour the timeout and the cancellation token | The gateway applies the caller's `Timeout` and propagates cancellation to the runtime; a cancelled call is reported, never retried silently. |
| Retry only safe operations | A retry is permitted only when the previous attempt provably produced no user-visible effect and no billable generation; the retry count is reported. |
| Report a structured outcome | `Outcome` is one of `Completed`, `Failed`, `Cancelled`, `TimedOut`, `CapabilityUnavailable`, `RouteUnavailable`, with a stable failure category; the engine maps it to a step outcome. |
| Report which profile version actually answered | `UsedFallback` and `ModelProfileVersionId` are recorded per invocation so the trace answers "which model produced this". |
| Never expose provider internals | No raw provider error text, endpoint or credential reaches Orchestration or the client. |

## 6. Capability negotiation

```
1. Agents, at publish: required capabilities come from the agent's declared capabilities
   (cap:tool.invoke requires tool_calling; cap:output.structured requires structured_output).
   Models' catalog is consulted; a mismatch fails validation: capability.tool_without_model_support.
2. Orchestration, at execution start: the pinned profile version descriptor is resolved and
   compared with the version's required capabilities. Mismatch -> execution Failed with
   reason_code = capability_unavailable. No model call is made.
3. Orchestration, per invocation: the request carries RequiresToolCalling and
   RequiresStructuredOutput computed from the loop's current need, not the agent's entire
   declaration; the gateway re-validates before dispatch.
4. Fallback entries are tried only if they satisfy the same requirement set; a fallback that
   lacks the capability is skipped and the skip is recorded.
```

Capability names here are **technical model capabilities** (`tool_calling`, `structured_output`, `streaming`) owned by Models. They are neither `cap:` agent capability codes nor Governance permissions and are never compared with them.

## 7. Routing and fallback

| Aspect | Rule |
|---|---|
| Primary route | The pinned `ModelProfileVersionId` |
| Fallback | Ordered list declared in the Agent Version, passed to the gateway as `PermittedFallbackProfileVersionIds`; Orchestration never chooses an unlisted route |
| Fallback eligibility | Only on a route or capability failure, never on a policy denial, never on a validation failure, never on a cancellation |
| Fallback authorisation | The fallback route is authorized **before** use: CP-09 against the fallback profile resource and CP-12 if the fallback is remote. A denied fallback is not used, and the failure is reported as the original one |
| Fallback accounting | Recorded per invocation: `UsedFallback`, the actual profile version, its usage and its cost |
| No silent substitution | A fallback never changes the pinned version of the execution, and it never raises the egress classification ceiling |

## 8. Local-first and egress

| Constraint | Enforced by |
|---|---|
| `local_only` flag on the agent's model binding | Agents validates at publish; Orchestration refuses a resolution whose route is not local, and Models refuses the request; CP-12 never returns `Allow` for a remote destination under a local-only execution |
| `cap:model.use.external` not declared | Orchestration never builds a request toward a remote route |
| Offline mode | A remote route is unavailable by configuration; no implicit cloud fallback exists ([ADR-0005](../../../architecture/adr/0005-local-first-and-offline.md)) |
| Classification ceiling | The maximum classification of the parts must be permitted for the destination by egress policy; a `Confidential` part is not sent to a route whose policy forbids it |

## 9. Unavailability, suspension and failure

| Condition | Behaviour | Published representation |
|---|---|---|
| Primary route unavailable, eligible fallback exists and is authorized | Fallback used, recorded | Invocation completes; `UsedFallback = true` |
| No permitted route available | Step fails | Execution `Failed`, `reason_code = model_unavailable` |
| Gateway unhealthy at admission | Execution does not start or is suspended | `Suspended` for transient unavailability; `Failed` after the resume budget |
| Capability lost at runtime | Step fails before dispatch | `Failed`, `reason_code = capability_unavailable` |
| Timeout | Step outcome `TimedOut` for the call; the execution continues or terminates per retry policy | If wall-clock `MaxExecutionDuration` is exceeded: execution `TimedOut` |
| Cancellation | Gateway returns `Cancelled` | Execution `Cancelled` when the epoch is observed at a stage boundary |
| Profile version retired mid-execution | The running execution continues under the same version until Models refuses; then `route_retired` | Sessions are migrated explicitly afterwards |

## 10. Model profile retirement and agent bindings

| Event (Async) | Consumer | Effect |
|---|---|---|
| `ModelProfileVersionDeprecated` | Agents | Operator report; versions binding it flagged `binding_degraded`; no automatic re-pin |
| `ModelProfileVersionRetired` | Agents, Orchestration | New executions refuse the binding; running executions fail at the next invocation with `route_retired`; sessions must be migrated |
| `ModelRouteHealthChanged` | Observability | Alerting only; no authorization effect |

There is no automatic re-pin, because changing the model of an existing session changes observable behaviour and must be an explicit, audited `SessionMigration` ([model binding](../agents/model-binding.md) section 7.1).

## 11. Authorization of model operations

| Operation | CP | Permission (Proposed) | PEP |
|---|---|---|---|
| Invoke the pinned profile version | CP-09 | `orchestration.model.invoke` | Orchestration, before stage 5 |
| Use a non-local route | CP-09 | `model.use.external` | Orchestration, in addition to the above |
| Transmit data to an external destination | CP-12 | `data.external.transmit` | Orchestration before dispatch and Models' gateway before transfer |
| Read a model profile version | — | Not a protected read in V1; configuration is an operator surface | — |

## 12. Testing

| # | Test | Type | Expected |
|---|---|---|---|
| T-MI-1 | Publish with a profile version lacking a required capability | Integration | `capability.tool_without_model_support`; publish refused; draft preserved |
| T-MI-2 | Publish with Models unavailable | Integration | `DependencyUnavailable` unless `allow_unavailable_at_publish`; publish refused |
| T-MI-3 | Remote route denied at CP-12 | Integration | No outbound connection; step fails closed; `data.external.transmit` denial recorded |
| T-MI-4 | `local_only` agent routed to a remote candidate | Integration | Refused before any request |
| T-MI-5 | Fallback used | Integration | `UsedFallback = true`, actual profile version recorded, budget charged to the actual usage |
| T-MI-6 | Fallback is remote and CP-12 denies | Integration | Fallback not used; original failure reported |
| T-MI-7 | Cancellation during streaming | Integration | Gateway returns `Cancelled`; no further deltas; execution `Cancelled` at the next stage boundary |
| T-MI-8 | Timeout above the invocation budget | Integration | `Timeout` honoured; no retry of an unsafe call |
| T-MI-9 | Model output containing an authorization claim | Integration | Inert: no status, budget or authority change |
| T-MI-10 | Profile version retired during a run | Integration | Next invocation fails `route_retired`; no re-pin |
| T-MI-11 | Architecture: Orchestration references a provider SDK | Architecture | No reference; adapters live only in Models Infrastructure |

## 13. Proposed decisions and open questions

| # | Proposed decision | Rationale | Open question |
|---|---|---|---|
| M-P1 | Fallback selection is executed by Models, with Orchestration authorizing the fallback route in advance | Keeps routing and capability logic in one module while preserving the PEP boundary | Whether fallback authorization should be a single batched decision over the whole chain |
| M-P2 | Fallback is never attempted after a policy denial, a validation failure or a cancellation | Those failures are not route failures; retrying them would be an authorization bypass attempt | none |
| M-P3 | `MaxContextTokens` is the minimum of the model's window, the execution budget and the agent policy | Prevents a model change from silently increasing context | none |
| M-P4 | Streaming deltas are never persisted raw | They are a display projection; the parseable result is what the loop acts on | Whether a redacted preview should be retained for review |

## 14. Related documents

- [model binding](../agents/model-binding.md), [Orchestration domain model](../orchestration/domain-model.md), [ReAct engine](../orchestration/react-engine.md)
- [module contracts](module-contracts.md), [governance integration](governance-integration.md), [knowledge integration](knowledge-integration.md)
- [architecture overview](../../../architecture/architecture-overview.md) section 7, [runtime benchmark plan](../../../architecture/runtime-benchmark-plan.md)
- [ADR-0003](../../../architecture/adr/0003-runtime-abstraction.md), [ADR-0005](../../../architecture/adr/0005-local-first-and-offline.md), [ADR-017](../../../architecture/adr/ADR-017-session-snapshot-semantics.md)
