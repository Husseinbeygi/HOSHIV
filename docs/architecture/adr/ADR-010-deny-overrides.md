# ADR-010: Deny-Overrides Conflict Resolution

- Status: Accepted
- Decision: Any applicable explicit Deny overrides Permit. Missing permission, missing required attribute, evaluator failure or policy Indeterminate results in Deny.
- Consequences:
  - Default is Deny.
  - Policy Permit cannot create a missing RBAC permission.
  - Organization policies may add restrictions but cannot disable mandatory platform policies.
  - Priority affects evaluation order/diagnostics only, never the security outcome.
- Rejected: priority-based conflict resolution because it can allow a lower-trust policy to override a critical restriction.
