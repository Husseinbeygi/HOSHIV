# ADR-019: Controlled ReAct Execution Engine with Code-Enforced Limits

- Status: Proposed
- Related: [ADR-020](ADR-020-durable-execution-leasing-and-checkpointing.md), [ADR-021](ADR-021-tool-invocation-and-idempotency.md), [react-engine](../../modules/agents-orchestration/orchestration/react-engine.md)

## Context

An agentic loop alternates reasoning and acting. The dominant architectural risk is letting the loop itself decide when to stop or what is permitted. Model output is untrusted input; autonomous loops without hard limits are a denial-of-service and cost-exhaustion vector, and a model-proposed tool call is a request, not an authorization.

The platform also needs the loop to be durable, cancellable and observable, and to work identically in All-in-One and Split Host deployments.

## Decision

Implement the loop as an explicit, code-driven state machine in `Hoshiv.Orchestration.Application` (**Proposed** layer placement; alternative below), with 14 ordered stages per iteration:

1. Build execution context (instructions, pinned versions, budget, history window).
2. Validate current execution state.
3. Evaluate authorization for continuing the execution.
4. Retrieve knowledge when the agent capability requires it.
5. Invoke the selected model through the Models contract.
6. Parse the model response into a typed result.
7. Detect tool-call intents.
8. Validate tool requests against Tools schemas.
9. Authorize each tool execution through Governance.
10. Execute approved tools through the Tools contract.
11. Append tool results as untrusted data.
12. Continue reasoning within limits.
13. Produce the final response.
14. Persist execution state and trace references.

**Hard limits, checked by code before every model call and every tool call, never by the model:**

| Limit | Default | Enforcement point |
|---|---|---|
| `MaxIterations` | 12 | Loop controller before stage 5 |
| `MaxToolCalls` | 24 | Before stage 10 |
| `MaxExecutionDuration` | 300 s | Watchdog and before each stage |
| `MaxTotalTokens` | 200 000 | After usage accounting of stage 5 |
| `MaxContextTokens` | model capability minus reserved output | Stage 1 |
| `MaxEstimatedCost` | policy-derived, optional | After stage 5 |
| `MaxRepeatedToolSignature` | 3 | Before stage 10 |
| `MaxDelegationDepth` | 3 (hard cap 5) | Before stage 10 for delegation |

The Agent Version supplies tighter values inside platform ceilings; Orchestration clamps them to the ceilings and records a clamp warning rather than accepting a larger value.

**The model can never authorize.** A model response that requests a tool call, requests delegation, or states that an action is approved has no effect on authorization; stage 9 is the only path to execution.

**Fail-closed on any indeterminate stage.** An invalid model response is handled by a bounded repair attempt (at most 2), then the execution fails with a typed reason.

## Alternatives

1. **Provider-native function-calling loop (let the SDK run the loop).** Rejected: hides limits, prevents per-tool authorization, and couples Orchestration to a provider SDK contrary to [ADR-0003](../adr/0003-runtime-abstraction.md).
2. **Fully declarative graph/workflow engine.** Rejected: unbounded scope; a general workflow engine is explicitly out of V1 scope.
3. **Unbounded loop with prompt-level instructions to stop.** Rejected: prompt wording is not a security or resource boundary.
4. **Running the loop inside the Host request thread only.** Rejected: cancellation, retries and restart recovery would be lost; the loop must be driven by a durable execution pump.

## Consequences

Positive:
- Deterministic, testable, and replayable loop.
- Cost and abuse are bounded by construction.

Negative:
- More code than delegating to a provider SDK loop; each stage must be individually tested.
- Complex tasks may need a higher iteration budget, requiring explicit configuration rather than silent growth.

## Security implications

- Authorization is a mandatory stage, not a model obligation.
- Retrieval happens before context construction and only over authorized candidates.
- Tool results are appended as delimited untrusted data.
- Every stage emits a decision reference when it performs an authorization.

## Operational implications

- Limits are configuration with platform ceilings; changing them is an audited operation.
- Loop stages emit spans; iteration count, tool-call count and budget consumption are metrics.

## Open questions
- Whether a "soft" iteration warning should be emitted before the hard limit. Proposal: yes, as a trace event only.
