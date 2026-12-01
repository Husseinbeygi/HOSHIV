# Governance Test Strategy

## 1. Domain unit tests

### Role
- Reject unknown permission codes.
- Reject inactive permission codes.
- Reject platform-only permission in organization custom role.
- Reject duplicate role code within same scope.
- Permit same role code in different organizations.
- Prevent mutation/deletion of protected system roles.
- Enforce optimistic concurrency.

### Role assignment
- Reject role/scope mismatch.
- Reject organization mismatch.
- Reject User subject for organization assignment; require Membership subject.
- Reject invalid validity interval.
- Reject assignment beyond actor delegation ceiling.
- Revoke is idempotent.
- Expired/revoked assignment is ineffective.

### Policy
- Reject platform policy changes by organization actor.
- Reject organization policy changes across organization boundary.
- Reject invalid AST/schema.
- Reject unknown attributes/operators and implicit type coercion.
- Reject arbitrary code, SQL, network and reflection nodes.
- Published version is immutable.
- Binding must reference published version.
- Organization cannot deactivate mandatory platform policy.

### Resource grants
- Reject grant for resource in another organization.
- Reject permission/resource type mismatch.
- Reject invalid subject/scope.
- Deny remains effective even when a grant exists.

## 2. Authorization matrix tests

| Condition | Expected |
|---|---|
| No authenticated principal | Deny |
| Inactive user | Deny |
| Inactive organization | Deny |
| Missing/inactive membership | Deny |
| No matching permission | Deny |
| Permission granted, policy NotApplicable | Allow only if all mandatory gates pass |
| Permission granted, any applicable policy Deny | Deny |
| Permission granted, required attribute missing | Indeterminate -> Deny |
| Policy Permit, permission absent | Deny |
| Resource grant exists, membership revoked | Deny |
| Platform policy Deny, organization policy Permit | Deny |
| Organization policy Deny, role permits | Deny |
| Policy evaluator unavailable | Deny for protected operation |

## 3. Cross-organization isolation tests

- Organization A cannot read, update, assign roles or bind policies in Organization B.
- Guessing a resource ID from another organization never grants access.
- Organization policy cannot bind to a resource owned by another organization.
- A membership from Organization A cannot be used for an assignment in Organization B.
- Resource grant organization must match resource owner organization.
- Platform Administrator administrative permissions do not implicitly grant business-data read access.

## 4. Integration and concurrency tests

- Concurrent duplicate role assignment respects unique constraints.
- Concurrent last-owner removal/transfer is prevented by Organizations workflow and ownership invariant.
- Policy publication and binding activation are transactionally consistent within Governance.
- Outbox event is committed atomically with the Governance state change.
- Revocation is effective on the next protected request.
- Cache invalidation works for role, policy, membership and classification changes.
- PostgreSQL tests run against PostgreSQL, not only EF Core InMemory.

## 5. Security test requirements

- Fuzz policy AST parser and validator.
- Test malformed and oversized expressions.
- Test missing, stale and spoofed attributes.
- Test timing and error behavior for cross-organization resource probing.
- Verify audit logs contain no secrets or raw sensitive content.
- Verify all PEPs fail closed when PDP is unavailable.
- Verify tool and retrieval authorization occurs before execution/context injection.
