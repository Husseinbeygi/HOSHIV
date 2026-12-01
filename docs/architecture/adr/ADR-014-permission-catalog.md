# ADR-014: Platform-Owned Permission Catalog

- Status: Accepted
- Decision: Permission codes and their resource/action semantics are platform-owned and delivered through versioned catalog releases. Organizations may compose custom roles from existing assignable permissions.
- Consequences:
  - Organizations cannot invent permission codes.
  - Platform-only permissions cannot be assigned through organization roles.
  - Permission deprecation requires migration and compatibility handling.
  - Built-in role matrices are seed data, not hardcoded authorization branches.
- Rejected: arbitrary custom permissions because they create undefined enforcement semantics and inconsistent security across modules.
