# ADR-0007: Deterministic Governance Enforcement

- Status: Accepted
- Date: 2026-11-29

## Context
LLMs are probabilistic and can be manipulated by prompt injection. They cannot be trusted to decide whether a user may access data or execute a tool.

## Decision
Governance owns deterministic policy evaluation. Enforcement occurs at every protected boundary, including retrieval, tool execution, and outbound model/provider transfer. Authorization is never delegated to the model or an asynchronous event.

## Consequences
- Policy evaluation may add latency but is mandatory for protected operations.
- Every retrieval path must carry principal and organization context.
- Tests must verify the actual model input, not only the final answer.
