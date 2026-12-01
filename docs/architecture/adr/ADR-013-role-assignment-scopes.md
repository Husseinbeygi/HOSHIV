# ADR-013: Explicit Platform and Organization Role Assignment Scopes

- Status: Accepted
- Decision: Platform assignments target User subjects. Organization assignments target Membership subjects.
- Consequences:
  - Organization assignment records are bound to a specific membership.
  - Membership revocation makes assignments ineffective without deleting their history.
  - No implicit role inheritance across organizations.
  - Delegation checks prevent privilege escalation.
- Rejected: storing only UserId on organization assignments because it obscures which organization membership authorizes the role.
