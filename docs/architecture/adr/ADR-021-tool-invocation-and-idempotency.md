# ADR-021: Tool Invocation Contract, Authorization and Idempotency

- Status: Proposed
- Related: [ADR-019](ADR-019-react-engine.md), [ADR-022](ADR-022-multi-agent-delegation-with-attenuation.md), [tool-invocation](../../modules/agents-orchestration/orchestration/tool-invocation.md), [tools-integration](../../modules/agents-orchestration/integration/tools-integration.md)

## Context

A tool call is the primary side-effect channel of an agent, and the only place where model output becomes an external action. The MVP scope requires: one controlled REST tool adapter, input and output schemas, timeout, allowed destination, authorization before execution, and recorded request metadata with failure category. The threat model treats tool arguments as potentially malicious (SSRF, exfiltration) and tool output as potentially malicious (prompt injection).

The module map already fixes ownership: Tools owns definitions, schemas, versions, implementations and security metadata; Orchestration owns invocation coordination, state, budgets, retry decisions and trace.

## Decision

1. **Two-step contract.** Orchestration resolves a tool through `IToolCatalogQuery` (definition + schema + security metadata) and executes through `IToolInvoker.InvokeAsync`. Orchestration never references a tool implementation directly.
2. **Validation order is fixed**: schema resolution, argument schema validation (JSON Schema, `Draft 2020-12` subset, depth 8, 16 KB max), size and type limits, destination allowlist check from Tools metadata, **Governance authorization** (`tool.invoke` with agent version, tool id, tool version, destination and classification as resource attributes), then execution.
3. **Orchestration-owned invocation record.** `orchestration.tool_invocations` records the tool definition version, validated argument hash, redacted argument preview, outcome, duration, failure category and the decision id. Raw arguments are stored only as an encrypted payload when classification requires it.
4. **Idempotency.** Orchestration computes `InvocationKey = SHA-256(execution_id | step_sequence | tool_id | tool_version | canonical(arguments))` and passes it to Tools. Tools' metadata declares a side-effect class:
   - `ReadOnly` — safe to retry automatically.
   - `IdempotentWrite` — retried only when the tool declares idempotency support and accepts the key.
   - `NonIdempotentWrite` — **never** retried automatically; requires human or operator resolution.
5. **Output handling.** Output is validated against the output schema, capped (default 256 KB, truncation recorded), classified, and appended to the model context as a delimited untrusted-data block.
6. **No code execution.** Tools execute in-process adapters for declarative REST tools or in a separate process/adapter; model-generated code is never executed in the host.

## Alternatives

1. **Orchestration calling HTTP adapters directly.** Rejected: bypasses Tools' schema, destination and secret handling and duplicates provider logic.
2. **Trusting the model's JSON as schema-valid.** Rejected: models emit malformed or adversarial JSON; validation is mandatory.
3. **Automatic retry for all failures.** Rejected: non-idempotent writes would duplicate effects; retry safety must be declared per tool.
4. **Storing raw arguments by default.** Rejected: arguments frequently contain PII and credentials.

## Consequences

Positive:
- One auditable path for every side effect.
- Misconfiguration and hostile arguments are rejected before any network call.

Negative:
- Every tool must declare a side-effect class and output schema, raising tool authoring cost.
- Non-idempotent failures need an operator recovery path.

## Security implications
- Authorization precedes execution; a denied tool never reaches the adapter.
- Destination allowlisting mitigates SSRF; size caps mitigate memory exhaustion.
- Redacted tracing mitigates credential leakage; classification drives egress policy.

## Operational implications
- Tool timeouts are bounded by both tool metadata and the execution budget.
- Failure categories are stable codes used by dashboards and alerting.
