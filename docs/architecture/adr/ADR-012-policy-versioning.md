# ADR-012: Immutable Published Policy Versions

- Status: Accepted
- Decision: Draft policy versions are editable; published versions are immutable. Bindings point to exact published versions.
- Consequences:
  - Every edit after publication creates a new version.
  - Rollback changes the active binding to a prior approved version.
  - Evaluations record the policy/binding version set.
  - Schema versioning is required for the typed policy AST.
- Rejected: in-place mutation because it destroys reproducibility and auditability.
