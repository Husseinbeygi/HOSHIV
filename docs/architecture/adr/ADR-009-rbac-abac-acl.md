# ADR-009: Combine RBAC, ABAC and Resource ACL

- Status: Accepted
- Decision: Use RBAC for capability assignment, ABAC for contextual constraints and Resource ACL/Grants for narrow resource-specific access.
- Consequences:
  - Role names never imply permissions in code.
  - Organization custom roles compose only catalog permissions.
  - Resource grants cannot bypass membership, organization boundary or mandatory policies.
  - Security attributes must come from trusted providers.
- Rejected: pure RBAC because it cannot express classification, context and resource-specific constraints.
