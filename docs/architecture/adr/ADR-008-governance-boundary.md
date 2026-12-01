# ADR-008: Governance Module Boundary

- Status: Accepted
- Decision: Governance is an independent bounded context and the authoritative owner of permissions, roles, role assignments, policies, resource grants and authorization decisions.
- Context: Identity owns authentication and user accounts. Organizations owns organization lifecycle and membership. Business modules own their resources.
- Consequences:
  - Governance stores external IDs as opaque identifiers.
  - No cross-module foreign keys or direct table queries.
  - Resource modules call Governance Contracts and enforce decisions at application boundaries.
  - Attribute providers use explicit contracts.
- Rejected: placing roles and permissions inside Identity or Organizations. Those modules do not own authorization policy semantics.
