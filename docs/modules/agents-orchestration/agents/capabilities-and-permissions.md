# Agent Capabilities and Permissions

## 1. Purpose and the central distinction

Seven different things are frequently called "what the agent can do". They are distinct mechanisms, computed by distinct components, and never substituted for one another:

1. **Declared capability** — a static, platform-owned code that the agent version declares as required by its design (e.g. `cap:tool.invoke`). Stored in the Agents schema.
2. **Governance permission** — a platform-owned catalog permission evaluated by the Governance PDP for the *effective human principal* (e.g. `tool.invoke`).
3. **Tool permission** — Tools' own security metadata on a tool definition (allowed destination, required policy attributes, side-effect class), enforced at invocation.
4. **Knowledge access** — classification and ACL constraints on sources and chunks, enforced by Retrieval before content enters the context.
5. **Runtime authorization** — the per-checkpoint decision produced by Governance during an execution.
6. **Model capability requirement** — a purely technical property of the bound model profile version (tool calling, streaming, context window), owned by Models.
7. **Execution policy limit** — static ceilings (max steps, tool calls, tokens, time) owned by the version and enforced by Orchestration.

**A capability never authorizes anything.** It narrows what an agent version is *allowed to attempt*. Authorization stays with Governance for the effective user ([ADR-027](../../../architecture/adr/ADR-027-agent-capability-model.md), ADR-0007(../../../architecture/adr/0007-governance-enforcement.md)).

## 2. Vocabulary separation rule (mandatory)

Fixed by [ADR-027](../../../architecture/adr/ADR-027-agent-capability-model.md) section "Vocabulary separation rule":

| Rule | Consequence |
|---|---|
| **Capability codes are stored and exchanged with the `cap:` prefix.** | The value persisted in `agents.agent_version_capabilities.capability_code`, the value in every DTO, and the value in every API payload all carry the prefix. The prefix is not applied at a serialization boundary. |
| **Permission codes are always bare** (`tool.invoke`, `knowledge.retrieve`, `agent.read`). | They are Governance catalog entries; Agents never stores or emits a capability without `cap:`. |
| **The two namespaces are never compared or mapped one-to-one.** | No code path may test a capability against a permission, translate one into the other, or derive one from the other. They are read by different components with different inputs. |
| **A code matching neither shape is rejected at validation.** | Validation rejects `tool.invoke` (bare) in a capability position and `cap:tool.invoke` (prefixed) in a permission position. |
| **Prefixing at storage, not at the boundary.** | A mistaken comparison fails visibly in code, in SQL and in logs instead of silently matching. |

Because the two namespaces overlap lexically, the following sentence is normative for every implementation and every document:

> A capability never satisfies a permission gate, and a permission never satisfies a capability gate. A version that declares `cap:tool.invoke` still requires the executing user to hold the permission `tool.invoke`, decided by Governance. A user holding `tool.invoke` gains nothing if the version does not declare `cap:tool.invoke`.

## 3. Comparison table

| Aspect | Declared capability | Governance permission | Tool permission (Tools metadata) | Knowledge access | Runtime authorization |
|---|---|---|---|---|---|
| Code shape | `cap:<namespace>.<action>` | `<resource>.<action>` (bare) | Tool definition fields, not a code | Classification plus source ACL | `DecisionId` + `ReasonCode` |
| Owner | Agents (catalogue seeded with the application) | Governance (catalog) | Tools | Knowledge / Retrieval, decided by Governance | Governance (PDP) |
| Subject | The Agent Version | The effective user plus membership | The execution's tool identity for destination selection | The effective user | The effective user plus membership |
| Evaluated when | Publish time (consistency) and per step (coverage gate) | Every checkpoint | Before each invocation | Before every retrieval candidate enters context | At each checkpoint |
| Stored | `agents.agent_version_capabilities` | `governance` catalog, roles, grants | `tools` tool definition | Knowledge metadata | Not stored as an entity; only decision references |
| Can it grant access | Never | Yes, subject to policies | Never (it selects an egress identity) | Never (it filters) | Yes, that is its purpose |
| Can it deny | Yes, by narrowing | Yes (`Deny` overrides) | Yes | Yes | Yes |
| Fails closed | Yes (missing capability means the operation is not attempted) | Yes | Yes | Yes (candidates are dropped) | Yes |
| Example | `cap:knowledge.retrieve` | `knowledge.retrieve` | Tool profile `crm.lookup` is marked side-effecting and requires an egress obligation | Chunk marked `Confidential` requires an obligation | `Allow` for `agent.execute` at CP-04 |

## 4. Capability catalogue

The catalogue is platform-owned seed data delivered with an application release and versioned by `CatalogVersion`, following the permission catalog precedent ([ADR-014](../../../architecture/adr/ADR-014-permission-catalog.md)). Organizations cannot author capability codes. The full ADR-027 list is authoritative; the table below adds the governance-relevant semantics.

| Capability code (stored) | Intent | Requires at publish | Runtime gate |
|---|---|---|---|
| `cap:knowledge.read` | May read bound knowledge source content | At least one knowledge binding | Retrieval authorization per source |
| `cap:knowledge.search` | May issue search across bound sources | `cap:knowledge.read` | Retrieval authorization per candidate |
| `cap:knowledge.retrieve` | May pull retrieved chunks into the model context | `cap:knowledge.read`; at least one knowledge binding | Retrieval authorization before context assembly (CP-10) |
| `cap:knowledge.cite` | May emit citations for retrieved chunks | `cap:knowledge.retrieve` | Citation provenance preserved |
| `cap:tool.invoke` | May propose tool calls | At least one tool binding; model profile supports tool calling | Tool authorization (CP-11) per invocation |
| `cap:tool.parallel_invocation` | May propose parallel tool calls | `cap:tool.invoke`; model profile supports parallel tool calls | Tool authorization per invocation |
| `cap:agent.delegate` | May delegate to a child agent | At least one delegation binding | Delegation attenuation, [ADR-022](../../../architecture/adr/ADR-022-multi-agent-delegation-with-attenuation.md) |
| `cap:agent.approval_required` | Sensitive steps require human approval | — | Approval request raised (CP-13) |
| `cap:conversation.history.read` | May receive prior conversation turns in context | — | Conversation read authorization (CP-16) |
| `cap:model.use.external` | May route to a remote model provider | Bound profile has a remote route approved for the organization | Egress policy (CP-09) |
| `cap:data.external.transmit` | May transmit organization data to an external system | Satisfiable egress obligation; tool or connector binding | Egress policy (CP-12) |
| `cap:data.query.live` | May query live transactional data instead of indexed content | A live connector binding | Connector authorization and egress |
| `cap:output.structured` | May produce structured output validated against a schema | Model profile supports structured output; a declared output schema | Output validation before persistence |
| `cap:egress.local_only` (proposed extension) | Must never route to a remote model or external system | Every binding is local | Egress denial is unconditional |

`cap:egress.local_only` is an **extension proposed by this document** in addition to the ADR-027 list; the ADR list remains authoritative for the codes it names. Rationale: local-first deployments need a per-agent hard constraint that cannot be overridden by organization policy. Open question: whether it belongs in the capability catalogue or only in the model binding (currently mirrored in both, see [model-binding.md](model-binding.md)).

### 4.1 Dependency rules between capabilities

```text
cap:agent.approval_required  (no dependencies)
cap:knowledge.read           (no dependencies)
cap:knowledge.search         -> cap:knowledge.read
cap:knowledge.retrieve       -> cap:knowledge.read
cap:knowledge.cite           -> cap:knowledge.retrieve
cap:tool.invoke              (no capability dependency; requires tool bindings)
cap:tool.parallel_invocation -> cap:tool.invoke
cap:conversation.history.read (no dependencies)
cap:model.use.external       (requires a bound profile with a remote route)
cap:data.external.transmit   (requires a tool or connector binding)
cap:data.query.live          (requires a connector binding)
cap:agent.delegate           (requires a delegation binding)
cap:output.structured        (requires a declared output schema)
cap:egress.local_only        (mutually exclusive with cap:model.use.external and cap:data.external.transmit)
```

Missing dependencies are publish-time errors, not warnings.

## 5. Publish-time capability validation

Static, deterministic checks executed by the validator ([versioning-and-publishing.md](versioning-and-publishing.md) section 5). They answer: *is this declaration consistent with the rest of this version and with the platform catalogue?*

| Check | Rule | Code | Severity |
|---|---|---|---|
| Catalogue membership | Every code exists, is active, and carries the `cap:` prefix | `capability.unknown_code` | Error |
| Prefix enforcement | A bare code in a capability position | `capability.vocabulary_violation` | Error |
| Binding completeness | `cap:tool.invoke` requires at least one tool binding; a tool binding requires `cap:tool.invoke` | `capability.declaration_without_binding` / `capability.binding_without_declaration` | Error |
| Knowledge symmetry | Knowledge bindings require `cap:knowledge.retrieve`; `cap:knowledge.retrieve` requires at least one binding | same two codes | Error |
| Dependency closure | Section 4.1 | `capability.dependency_missing` | Error |
| Mutual exclusion | `cap:egress.local_only` with `cap:model.use.external` or `cap:data.external.transmit` | `capability.mutually_exclusive` | Error |
| Model support | `cap:tool.invoke` requires the bound profile version to support tool calling; `cap:output.structured` requires structured-output support | `capability.tool_without_model_support` | Error |
| Delegation binding | `cap:agent.delegate` requires a delegation binding | `capability.delegation_binding_missing` | Error |
| Egress obligation satisfiability | `cap:data.external.transmit` and `cap:data.query.live` require an obligation that the platform can satisfy for the bound destinations | `capability.obligation_unsatisfiable` | Error |
| Duplicate codes | The same code declared twice | `capability.duplicate` | Error |
| Redundancy | A capability implied by another declared capability | `capability.redundant` | Warning |

Publish-time validation is **static and user-independent**. The author's own permissions are irrelevant here (they produce only the advisory `tool.binding_denied_for_author` warning described in versioning section 7.2).

## 6. Execution-time enforcement

### 6.1 Effective capability set (narrowing only)

```text
effective_capabilities(step) =
    declared_capabilities(agent_version)
  ∩ available_due_to_bindings(agent_version)        // a retired tool or knowledge source removes coverage
  ∩ granted_by_governance(effective_user, checkpoint) // never used to *add* capabilities
```

The intersection can only shrink. Governance decisions never add a capability that the version did not declare, and a declared capability never substitutes for a Governance decision. For a child execution, the set is additionally intersected with the parent's effective set and the delegation allowlist ([ADR-022](../../../architecture/adr/ADR-022-multi-agent-delegation-with-attenuation.md)).

### 6.2 Enforcement order per step

```mermaid
flowchart TD
    A["Model proposes an action"] --> B{"Action covered by a declared capability?"}
    B -- "No" --> X["Refuse with capability_not_declared; do not call Governance"]
    B -- "Yes" --> C["Governance authorization at the checkpoint"]
    C -- "Deny or Indeterminate" --> Y["Refuse with authorization_denied"]
    C -- "Allow with obligations" --> D{"Obligation satisfiable?"}
    D -- "No" --> Z["Refuse with obligation_unsatisfiable"]
    D -- "Yes" --> E{"Tool metadata permits the destination?"}
    E -- "No" --> W["Refuse with destination_denied"]
    E -- "Yes" --> F{"Execution policy budget allows it?"}
    F -- "No" --> V["Stop step with budget_exhausted"]
    F -- "Yes" --> G["Execute the action"]
```

Capability coverage is checked **before** Governance is consulted because it is cheap and static; Governance is authoritative for anything that passes. The capability gate can only refuse; it can never permit what Governance would deny.

### 6.3 Runtime rules

| Rule | Behaviour |
|---|---|
| Undeclared action proposed by the model | Refused with `capability_not_declared`; recorded as a step outcome; the model receives a tool error describing the refusal without revealing policy internals |
| Repeated attempts after refusal | Counted against `max_steps` and `max_tool_calls`; the policy limits stop loops |
| Capability coverage lost mid-execution (tool retired / knowledge source removed) | Subsequent invocations refused with `capability_unavailable`; the execution continues with remaining capabilities |
| Model output attempts to grant itself a capability | Impossible: the model has no channel to alter the declared set; only a new published version can change it |

## 7. Capabilities and model requirements are different

`cap:tool.invoke` is a declaration about what the agent is designed to do. *Tool calling support* is a technical property of the bound model profile version, discovered by Models from the runtime adapter ([ADR-0003](../../../architecture/adr/0003-runtime-abstraction.md)).

- A capability expressed as an intent must be validated against the technical capability at publish time (`capability.tool_without_model_support`).
- At execution time Models re-checks that the bound profile version still supports the required capability and applies the fallback chain ([model-binding.md](model-binding.md) section 6); a runtime that loses support does not silently degrade.
- Never encode a technical property (context window, streaming, embedding dimensions) as a capability code; those belong to the Models capability catalog.

## 8. Permission codes relevant to agents (proposed)

These are **Governance permission codes**, bare, and not yet in the catalog (baseline section 7). Adding them is a Governance catalog release.

| Permission code | Meaning | Checkpoint |
|---|---|---|
| `agent.create` | Create an agent in the caller's organization | CP-01 |
| `agent.read` | Read agent and version metadata and history | CP-02 |
| `agent.update` | Edit metadata and draft content | CP-03 |
| `agent.publish` | Publish, deprecate, retire, roll back | CP-15 |
| `agent.share` | Create or revoke an agent share | CP-03 |
| `agent.delete` | Archive an agent | CP-03 |
| `agent.execute` | Start an execution of an agent version | CP-04 |
| `agent.delegate` | Delegate to a child agent | Delegation checkpoint in [ADR-022](../../../architecture/adr/ADR-022-multi-agent-delegation-with-attenuation.md) |
| `tool.invoke` | Invoke a tool definition | CP-11 |
| `knowledge.retrieve` | Retrieve knowledge content | CP-10 |
| `model.use.external` | Use a remote model route | CP-09 |
| `data.external.transmit` | Transmit data to an external system | CP-12 |

Additional lifecycle permissions proposed in [ownership-and-visibility.md](ownership-and-visibility.md) section 12: `agent.activate`, `agent.deactivate`, `agent.transfer`, `agent.purge`, `agent.instructions.read`.

## 9. Persistence

- Capability catalogue: platform seed data, release-versioned, `catalog_version` column; never organization-mutable.
- Declared capabilities per version: `agents.agent_version_capabilities (agent_version_id, capability_code, catalog_version)`, primary key `(agent_version_id, capability_code)`; `capability_code` carries the `cap:` prefix. Physical definition: [agents schema](../persistence/agents-schema.md).
- No capability data is written to `governance` tables.

## 10. Authorization

- Capability management is **not** an authorization operation: an organization cannot grant a capability to anyone; it can only declare codes in a version it is authorized to publish.
- Declaring a capability requires `agent.update` (draft edit) and `agent.publish` (publication), like any other version content.
- Reading a version's declared capabilities requires `agent.read` at CP-02.

## 11. Testing

| # | Test | Type | Expected |
|---|---|---|---|
| C-1 | Bare permission code stored as a capability | Validation | `capability.vocabulary_violation` |
| C-2 | Prefixed code in a permission request | Governance contract test | Rejected; no catalog entry matches |
| C-3 | Version declares `cap:tool.invoke` with no tool binding | Validation | `capability.declaration_without_binding` |
| C-4 | Tool binding without `cap:tool.invoke` | Validation | `capability.binding_without_declaration` |
| C-5 | `cap:knowledge.retrieve` without `cap:knowledge.read` | Validation | `capability.dependency_missing` |
| C-6 | `cap:egress.local_only` with `cap:model.use.external` | Validation | `capability.mutually_exclusive` |
| C-7 | `cap:tool.invoke` bound to a non-tool-calling profile | Validation | `capability.tool_without_model_support` |
| C-8 | User holds `tool.invoke` but version lacks `cap:tool.invoke` | Execution integration | Refused `capability_not_declared`; Governance not consulted for the action |
| C-9 | Version declares a capability but user lacks the permission | Execution integration | Refused `authorization_denied` by Governance |
| C-10 | Model proposes an undeclared action | Execution integration | Refused, step recorded, loop bounded by policy |
| C-11 | Tool retired mid-execution | Execution integration | Subsequent invocations `capability_unavailable`; execution continues |
| C-12 | Delegation without `cap:agent.delegate` | Execution integration | Delegation refused |
| C-13 | Child capability set | Execution integration | Strict subset of the parent's effective set |
| C-14 | Capability strings in logs and API | Contract test | All carry `cap:`; no bare capability appears in any DTO |

## 12. Failure behaviour

| Failure | Behaviour |
|---|---|
| Capability catalogue unavailable at validation | Validation status `DependencyUnavailable`; publish refused |
| Unknown code persisted by a downgrade of the application | Execution refuses the capability (`capability_unknown_at_runtime`) and marks the version `incompatible` in the operator report; it does not silently ignore the code |
| Governance unavailable at the capability gate | The capability gate is local; Governance calls still fail closed per baseline section 7 |

## 13. Proposed decisions and open questions

| # | Decision | Rationale | Open question |
|---|---|---|---|
| P1 | `cap:egress.local_only` added to the catalogue | Local-first deployments need a hard per-agent constraint | Catalogue entry versus model-binding-only field |
| P2 | Capability dependency graph is enforced as publish errors | Removes ambiguous runtime behaviour | Whether dependencies may become an ordered DAG with implied capabilities (proposal: no implied codes, only errors) |
| P3 | Unknown persisted codes fail the execution rather than being ignored | A downgraded application must not run a version with a narrower-than-declared capability set silently | Downgrade compatibility policy across releases |
| P4 | Capability coverage failure is presented to the model as a tool error | Keeps the ReAct loop coherent without leaking policy | Whether the message should be more opaque |

## 14. Related documents

- [Agents domain model](domain-model.md)
- [Versioning and publishing](versioning-and-publishing.md)
- [Model binding](model-binding.md)
- [Prompt management](prompt-management.md)
- [Authorization checkpoints](../security/authorization-checkpoints.md)
- [Governance integration](../integration/governance-integration.md)
- [ADR-027 — Agent capability model](../../../architecture/adr/ADR-027-agent-capability-model.md)
- [ADR-014 — Platform-owned permission catalog](../../../architecture/adr/ADR-014-permission-catalog.md)
- [ADR-007 — Deterministic governance enforcement](../../../architecture/adr/0007-governance-enforcement.md)
- [ADR-009 — RBAC, ABAC and resource ACL](../../../architecture/adr/ADR-009-rbac-abac-acl.md)
