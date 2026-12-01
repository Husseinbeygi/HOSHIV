# ADR-027: Agent Capability Model — Declared Capabilities Are Not Permissions

- Status: Proposed
- Related: [ADR-015](ADR-015-agent-ownership-and-visibility.md), [ADR-018](ADR-018-execution-identity-and-on-behalf-of-authorization.md), [capabilities-and-permissions](../../modules/agents-orchestration/agents/capabilities-and-permissions.md)

## Context

Agent platforms frequently treat an agent's declared abilities as its authorization. That collapses two different things: a static declaration of what the agent is configured to do, and a dynamic decision about whether a given user may do it now. The consequence is that anyone who can create an agent inherits the union of all capabilities in it — privilege escalation by configuration.

Governance's permission catalog is platform-owned ([ADR-014](ADR-014-permission-catalog.md)); organizations cannot invent permission codes. Capabilities need a distinct vocabulary that does not collide with that catalog.

## Decision

1. **A capability is a declarative platform-owned code** (for example `knowledge.read`, `knowledge.search`, `knowledge.retrieve`, `data.query.live`, `tool.invoke`, `agent.delegate`, `conversation.history.read`, `model.use.external`, `data.external.transmit`, `output.structured`). It states what the agent is *configured and allowed to attempt*.
2. **A capability never authorizes anything.** Every sensitive action is authorized by Governance at execution time for the effective human principal.
3. **Capabilities are validated at publish time** against the rest of the version: a `tool.invoke` capability with no tool binding is invalid; a tool binding without `tool.invoke` is invalid; a delegation binding without `agent.delegate` is invalid; `model.use.external` without a profile that can use an external model is invalid; `data.external.transmit` requires the policy obligation to be satisfiable.
4. **Capabilities are enforced at execution time as an additional gate**: Orchestration rejects an operation not covered by a declared capability before Governance is consulted. This narrows the surface; it never widens it.
5. **Sensitive capabilities are additionally gated**: `data.external.transmit` and `data.query.live` require a Governance obligation decision and may require human approval.
6. **Capabilities do not inherit from the creator.** Publishing an agent requires the publisher to hold the capabilities they declare, but the execution authorizes the *runner*, not the publisher.

## Vocabulary separation rule

Capability codes and permission codes are two distinct namespaces and must never be compared, mapped one-to-one, or substituted for each other:

- **Permission codes are always bare**, for example `tool.invoke`, `knowledge.retrieve`, `agent.delegate`, `data.external.transmit`. They are platform-owned Governance catalog entries.
- **Capability codes are stored and exchanged with a `cap:` prefix**, for example `cap:tool.invoke`, `cap:knowledge.retrieve`. The prefix is part of the stored value in the `agents` schema and is carried through DTOs and API payloads, not applied only at a serialization boundary.
- A code that matches neither shape is rejected at validation time.

Prefixing at storage (rather than at the boundary) is deliberate: it makes an accidental cross-namespace comparison impossible in code, in SQL and in logs.

## Alternatives

1. **Capabilities as permissions in the Governance catalog.** Rejected: mixes static declaration with dynamic authorization and would let organizations author capabilities.
2. **No capability layer; rely on tool/knowledge bindings only.** Rejected: bindings express configuration but not intent; the publish-time validation catches unsafe configurations before runtime.
3. **Capability inheritance from creator.** Rejected: exactly the escalation being prevented.

## Consequences

Positive:
- Configuration cannot escalate privilege.
- Unsafe or inconsistent agent versions fail at publish, not at runtime.
- A clear vocabulary separates intent from authorization.

Negative:
- Two vocabularies (capabilities and permissions) must be maintained consistently.
- Publisher permissions are checked at publish, which can surprise authors.

## Security implications
- Least privilege is expressible per agent.
- Deny is preserved: capability coverage is an additional gate, never a substitute for the PDP.

## Operational implications
- Capability catalog is versioned like the permission catalog and shipped with the application.
- Auditors can diff capabilities per version.
