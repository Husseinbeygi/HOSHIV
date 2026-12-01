# Governance Authorization and Enforcement

## 1. PEP/PDP model

- Governance provides the Policy Decision Point (PDP).
- Each resource-owning module provides Policy Enforcement Points (PEPs).
- API middleware may perform coarse authentication and organization-context validation, but it is not the only authorization boundary.
- Sensitive operations must be authorized in the Application layer close to the operation.

## 2. Required enforcement points

| Module | Enforcement |
|---|---|
| Organizations | Organization administration and membership operations |
| Agents | Create, edit, publish, execute and share Agent |
| Knowledge | Source management, document metadata and deletion |
| Retrieval | Filter authorized chunks before context construction |
| Tools | Authorize each tool invocation before execution |
| Models/Egress | Check classification and egress policy before sending data externally |
| Observability | Authorize access to traces and sensitive diagnostics |

## 3. Agent execution

Effective execution requires all of:
- user is authenticated and active;
- organization membership is active;
- user may execute the Agent;
- Agent is active and belongs to the same organization;
- Agent capability configuration permits the requested operation;
- retrieved resources are independently authorized;
- tool calls are independently authorized;
- model destination passes Egress Governance.

An Agent must not inherit all permissions of its creator. An Agent's capabilities are explicit and bounded.

## 4. Retrieval security

Authorization must be applied before sensitive content enters the model context.

Required sequence:
1. Resolve query and candidate resources.
2. Apply organization boundary.
3. Apply resource/chunk ACL and classification constraints.
4. Remove unauthorized candidates.
5. Rerank only authorized candidates where feasible.
6. Construct model context from authorized chunks only.
7. Preserve citation provenance.
8. Record decision evidence without storing unnecessary raw content.

Filtering only after the LLM generates a response is not acceptable.

## 5. Egress security

Before sending prompt/context to a remote model or external tool:
- determine the highest relevant classification of included data;
- evaluate organization and platform egress policy;
- apply required redaction where policy permits;
- deny when required attributes or destination trust are unknown;
- audit destination, policy version and decision.

## 6. Fail-closed behavior

For protected operations, PDP outage, timeout, invalid policy, unresolved required attribute or evaluator exception results in Deny. Define bounded timeout and circuit-breaker behavior, but never silently bypass authorization.
