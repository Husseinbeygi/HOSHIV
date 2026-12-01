# Tools Integration — Catalog, Invocation and Security Metadata

Status: **Proposed**. This document defines the boundary between Orchestration/Agents and the Tools module: who owns definitions and adapters, who owns the invocation record, what crosses the boundary for each call, and why the boundary is shaped the way it is.

## 1. Ownership split

| Concern | Owner |
|---|---|
| Tool definitions, versions, input and output schemas, implementations, transports | **Tools** |
| Security metadata: side-effect class, allowed destinations, required policy attributes, response limits, secret handles | **Tools** |
| Which tools an agent version declares | **Agents** (tool bindings in the immutable version) |
| When to call a tool, argument validation against schemas before dispatch, limits, retries, the invocation record | **Orchestration** |
| Whether a specific invocation is permitted for the effective user | **Governance**, at CP-11, with a CP-12 egress decision for external destinations |

Orchestration never performs network I/O, never reads a tool secret and never parses a destination URL. It calls one contract and receives a typed outcome ([tool invocation](../orchestration/tool-invocation.md) section 2.1).

| # | Invariant |
|---|---|
| TI-1 | No tool side effect occurs without a persisted `AuthorizationReference` with `Outcome = Allow` recorded on the step **before** dispatch. |
| TI-2 | A tool call proposed by the model is a request, never an instruction; it is validated and authorized before execution. |
| TI-3 | Tools verifies the `AuthorizationDecisionId` it receives; it never trusts it as a capability. |
| TI-4 | Non-idempotent writes are never retried automatically. |
| TI-5 | Model-generated code never executes in the host process; a tool adapter is declarative or out-of-process. |
| TI-6 | Tool output is untrusted data, size-capped, classified and delimited; it never becomes an instruction. |

## 2. Synchronous versus event-driven

| Interaction | Choice | Why |
|---|---|---|
| Resolving a tool descriptor for a pinned version | **Sync** `IToolCatalog.GetAsync` | The descriptor carries the schema and security metadata the caller must have before validating arguments |
| Resolving the frozen allowlist for an execution | **Sync** `IToolCatalog.ResolveForAgentVersionAsync` at execution start | The allowlist is frozen for the execution so a later binding change cannot widen a running execution |
| Validating tool bindings at publish | **Sync** `IToolCatalog.ResolveForAgentVersionAsync` / `GetAsync` | An agent version must never publish a binding to a missing or unpublished tool version |
| Tool invocation | **Sync** `IToolInvoker.InvokeAsync` | The loop is blocked on the observation; the result is the next iteration's input |
| Verifying a decision reference | **Sync** `IAuthorizationDecisionVerifier` | A security check may never be satisfied asynchronously |
| Reporting a retired tool version | **Async** `ToolVersionRetired`, `ToolDefinitionChanged` | Operator reporting; CP-11 remains the authority for new calls |

## 3. Tools contracts consumed

```csharp
namespace Hoshiv.Tools.Contracts;

public enum ToolSideEffectClass { ReadOnly, IdempotentWrite, NonIdempotentWrite }

public sealed record ToolDescriptor(
    Guid ToolDefinitionId, Guid ToolVersionId, string Name, string Description,
    string InputSchemaJson, string? OutputSchemaJson,
    ToolSideEffectClass SideEffectClass, string TransportKind, bool SupportsCancellation,
    long MaxResponseBytes, ClassificationLevel MaxSealedClassification,
    IReadOnlyList<string> RequiredPolicyAttributes, string? AllowedDestinationDigest,
    int DefaultTimeoutSeconds, string SchemaDialect, string SchemaDigest);

public interface IToolCatalog
{
    Task<ToolDescriptor?> GetAsync(Guid toolVersionId, CancellationToken ct);
    Task<IReadOnlyList<ToolDescriptor>> ResolveForAgentVersionAsync(
        Guid agentVersionId, Guid organizationId, CancellationToken ct);
}

public sealed record ToolInvocationRequest(
    Guid ToolVersionId, string OperationId, string ArgumentsJson, string InvocationKey,
    Guid ExecutionId, Guid StepId, Guid AuthorizationDecisionId,
    TimeSpan Timeout, long MaxResponseBytes, ClassificationLevel MaxAcceptedClassification,
    Guid OrganizationId, string CorrelationId);

public sealed record ToolInvocationResult(
    string Outcome, string? ResponseJson, long ResponseBytes, bool Truncated,
    ClassificationLevel ResponseClassification, string? FailureCategory, string? FailureReasonCode,
    TimeSpan Duration, bool SideEffectMayHaveOccurred, Guid ToolVersionId);

public interface IToolInvoker
{
    Task<ToolInvocationResult> InvokeAsync(ToolInvocationRequest request, CancellationToken ct);
}
```

`ToolDescriptor`, `ToolInvocationRequest` and `ToolSideEffectClass` are aligned with the illustrative contract in [tool invocation](../orchestration/tool-invocation.md) section 2.1; the additional members here (schema digest, allowed-destination digest, required policy attributes, response classification, `SideEffectMayHaveOccurred`) are **Proposed** and exist so that Orchestration can enforce the guarantees this package promises without parsing transport details.

| Member | Why it crosses the boundary |
|---|---|
| `SchemaDigest` | Orchestration compares it with the digest it cached for the execution and fails closed on mismatch (integrity of a descriptor that claims to be immutable) |
| `AllowedDestinationDigest` | A digest, not the URL: Orchestration can detect a change without ever learning the destination or being tempted to validate it |
| `RequiredPolicyAttributes` | Lets Orchestration construct a complete CP-11 resource description (destination, classification, operation) without reading tool internals |
| `SideEffectMayHaveOccurred` | Distinguishes "failed before the destination was reached" from "unknown" — the only safe basis for the retry matrix |
| `ResponseClassification` | Drives egress control for the next model call |

## 4. The invocation path

```mermaid
sequenceDiagram
    autonumber
    participant E as "ReAct engine stage 8-10"
    participant C as "IToolCatalog"
    participant G as "Governance"
    participant V as "IAuthorizationDecisionVerifier"
    participant T as "IToolInvoker"
    E->>C: "GetAsync(pinned toolVersionId)"
    C-->>E: "ToolDescriptor andSchema digest"
    E->>E: "validate ArgumentsJson against InputSchema and limits"
    E->>G: "CP-11 tool.invoke on behalf of the effective user"
    G-->>E: "Allow plus DecisionId"
    E->>G: "CP-12 data.external.transmit when the destination is external"
    G-->>E: "Allow plus DecisionId"
    E->>E: "persist step with decision references and InvocationKey"
    E->>V: "verify decision id binding to this execution"
    V-->>E: "Verified"
    E->>T: "InvokeAsync(request with timeout and cancellation)"
    T-->>E: "ToolInvocationResult"
    E->>E: "validate output schema, cap size, classify, delimit"
```

## 5. Validation obligations of each side

| Obligation | Owner |
|---|---|
| Descriptor integrity (schema and destination digests unchanged for the execution) | Orchestration |
| JSON Schema validation of arguments (Draft 2020-12 profile), size and type limits | Orchestration |
| Enum, format and depth limits before dispatch | Orchestration |
| Destination allowlist enforcement **at the network layer** | Tools |
| IP range and SSRF protection, DNS checks, redirect policy | Tools |
| Secret selection and injection; never returning a secret in the result | Tools |
| Timeout enforcement at both the invocation budget and the adapter | Orchestration sets the timeout; Tools enforces it |
| Response size enforcement | Tools caps; Orchestration caps again on receipt |
| Output schema validation | Orchestration validates; Tools does not interpret output semantics |

## 6. Idempotency and retry safety

| Side-effect class | Automatic retry | Basis |
|---|---|---|
| `ReadOnly` | Allowed | Repeating a read has no external effect |
| `IdempotentWrite` | Only when the tool declares idempotency support and honours `InvocationKey` | The key is `SHA-256(execution_id \| step_sequence \| tool_id \| tool_version \| canonical(arguments))` |
| `NonIdempotentWrite` | **Never** automatic | A duplicate write is an irreversible external effect; operator or human resolution is required |

`SideEffectMayHaveOccurred = false` permits a retry of a connection-establishment failure even for a non-idempotent tool, because the destination was provably never reached. `SideEffectMayHaveOccurred = true` on a non-idempotent tool produces a dead-lettered step, never a retry.

## 7. Security metadata enforcement

| Metadata | Enforced where | Consequence of violation |
|---|---|---|
| Allowed destination | Tools adapter, at connection time | Request refused with `destination_denied`; no bytes sent |
| Required policy attributes | Orchestration builds CP-11 with them; Governance evaluates | Missing attribute policy `Indeterminate` is treated as `Deny` |
| Max sealed classification | Orchestration egress ceiling and Tools response handling | Refused before dispatch |
| Max response bytes | Tools and Orchestration | Truncation recorded; never silently dropped |
| Supports cancellation | Orchestration decides whether to await or detach | A non-cancellable tool in flight is recorded and blocks the terminal transition until it resolves |
| Transport kind | Tools only | Orchestration never branches on transport |

## 8. Tool output handling

| Rule | Statement |
|---|---|
| Validate against the output schema | A non-conforming result is a failure, not a partial success |
| Cap the size | Default 256 KB; truncation is recorded on the step and in the invocation record |
| Classify | The result carries a classification; the maximum propagated to the execution determines the next egress check |
| Delimit | Output enters the context only as a labelled untrusted-data block |
| Never persist raw by default | The invocation record stores the redacted preview and digests; raw payloads only when classification requires it, encrypted ([execution tracing](../orchestration/execution-tracing.md) section 4) |
| Never store secrets | A field marked secret in the schema is replaced with a placeholder before any preview is produced |

## 9. Tool and agent lifecycle effects

| Event (Async) | Consumer | Effect |
|---|---|---|
| `ToolVersionRetired` | Agents | Operator report of agent versions whose bindings reference it; sessions are not migrated automatically |
| `ToolDefinitionChanged` | Agents | Bindings whose `SchemaDigest` no longer matches are flagged; a new agent version is required to bind a new tool version |
| `ToolVersionUnpublished` | Orchestration | The frozen allowlist keeps the execution's already-resolved tool versions; a new execution refuses the binding |

A running execution keeps the tool versions it froze at start. It never picks up a new tool version silently, because the agent version that binds it has not changed.

## 10. Authorization summary

| Operation | CP | Permission (Proposed) | PEP |
|---|---|---|---|
| Invoke a tool version | CP-11 | `tool.invoke` | Orchestration before dispatch, verified by Tools |
| Transmit data to an external destination | CP-12 | `data.external.transmit` | Orchestration before dispatch and Tools at connection time |
| Read tool definitions for binding | — | Not separately protected in V1; the agents' own checkpoints govern the write | — |

**Capability gate.** The pinned agent version must declare `cap:tool.invoke`, and the tool version must be inside the frozen allowlist resolved at execution start. A tool that the model names but that is not allowlisted is not attempted and produces a tool-result observation rather than a failure.

## 11. Failure behaviour

| Failure | Behaviour |
|---|---|
| Tools unavailable at execution start | Execution cannot resolve the allowlist: `Failed` with `dependency_unavailable`, or `Suspended` under the resume policy |
| Schema digest mismatch for a pinned tool version | Execution fails closed with `tool_definition_integrity_violation` |
| CP-11 `Deny` | No dispatch; the model receives a tool-result observation with the stable reason code |
| Decision verification fails | No dispatch; `decision_not_verified` recorded |
| Timeout | `TimedOut` step outcome; retried only per the retry matrix |
| Non-idempotent write with `SideEffectMayHaveOccurred` | Dead-lettered; operator procedure required |
| Output schema violation | Step failure with `tool_output_invalid`; the output is discarded, never forwarded |
| Response oversized | Truncated and recorded |

## 12. Testing

| # | Test | Type | Expected |
|---|---|---|---|
| T-TI-1 | Model proposes a tool that is not allowlisted | Integration | Not attempted; observation recorded |
| T-TI-2 | CP-11 denied | Integration | Adapter never called; no network connection attempted |
| T-TI-3 | Forged `AuthorizationDecisionId` | Integration | Refused with `decision_not_verified` |
| T-TI-4 | Arguments violating the schema | Integration | Refused before dispatch with a validation pointer |
| T-TI-5 | SSRF destination (private IP, metadata address) | Integration | Refused at the adapter layer; no bytes sent |
| T-TI-6 | Non-idempotent write with unknown outcome | Fault injection | Dead-lettered; no automatic retry |
| T-TI-7 | Idempotent write replayed with the same key | Integration | Single external effect |
| T-TI-8 | Oversized response | Integration | Truncated and recorded |
| T-TI-9 | Secret in an argument field | Unit | Replaced with a placeholder before any preview |
| T-TI-10 | Tool output containing prompt-injection text | Integration | Delimited as untrusted data; no instruction-layer effect |
| T-TI-11 | Orchestration references a Tools adapter or SDK | Architecture | No reference |

## 13. Proposed decisions and open questions

| # | Proposed decision | Rationale | Open question |
|---|---|---|---|
| T-P1 | Destination is exchanged as a digest, never as a URL | Prevents Orchestration from becoming a URL parser and from leaking destinations into upstream records | Whether Operators need the literal destination in the trace for support |
| T-P2 | `SideEffectMayHaveOccurred` is part of the result contract | The retry matrix cannot be correct without distinguishing "never reached" from "unknown" | Whether the flag should be required or optional for read-only tools |
| T-P3 | Tools verifies decision references rather than trusting them | Removes the boolean-PEP bypass across a module boundary | Whether verification should be cached for the lifetime of a single step |
| T-P4 | The tool allowlist is frozen at execution start | A binding change must not widen a running execution | Whether an operator-initiated allowlist narrowing during an execution should take effect immediately |

## 14. Related documents

- [tool invocation](../orchestration/tool-invocation.md), [Orchestration domain model](../orchestration/domain-model.md), [multi-agent coordination](../orchestration/multi-agent-coordination.md)
- [module contracts](module-contracts.md), [governance integration](governance-integration.md), [models integration](models-integration.md)
- [security architecture](../../../security/security-architecture.md), [threat model](../../../security/threat-model.md)
- [ADR-021](../../../architecture/adr/ADR-021-tool-invocation-and-idempotency.md), [ADR-018](../../../architecture/adr/ADR-018-execution-identity-and-on-behalf-of-authorization.md), [ADR-007](../../../architecture/adr/0007-governance-enforcement.md)
