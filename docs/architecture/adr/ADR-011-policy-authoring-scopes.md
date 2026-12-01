# ADR-011: Policy Authoring by Scope

- Status: Accepted
- Decision: Platform Administrator manages platform policies. Authorized Organization Owner/Admin manages organization policies within their organization.
- Consequences:
  - Platform and organization policies have separate scope and ownership.
  - Organization policies cannot weaken mandatory platform controls.
  - Policy-management permission is required and delegation is bounded.
  - All changes are audited.
- Rejected: allowing organization administrators to edit platform policies or limiting all policy authoring to platform staff.
