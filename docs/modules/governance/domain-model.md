# Governance Domain Model

## 1. Purpose and boundaries

Governance is the authoritative module for authorization policy, permission composition, role assignment, resource grants, classification metadata and authorization decision evidence.

It does not authenticate users, own user accounts, own organization membership, or own business resources such as Agents and Documents.

| Concern | Owner |
|---|---|
| User identity and account state | Identity |
| Organization lifecycle and membership state | Organizations |
| Role, permission, policy and grant definitions | Governance |
| Agent, Tool, Document and Knowledge Source lifecycle | Owning business module |
| Final authorization decision | Governance PDP |
| Enforcement before an operation | Resource-owning module / PEP |

Governance stores external identifiers such as `UserId`, `OrganizationId` and `MembershipId` as opaque identifiers. It must not create cross-module foreign keys or query another module's tables.

## 2. Domain vocabulary

- **Subject:** An actor being authorized. In the first release, a human subject is represented by a User plus a validated Membership for organization-scoped requests. Service identities and agent execution identities are future subject types.
- **Permission:** A platform-defined capability, e.g. `agent.execute`.
- **Role:** A named bundle of permissions.
- **Role Assignment:** The assignment of a Role to a subject within a defined scope.
- **Resource Grant:** A direct, narrowly scoped grant to a subject for a resource. It is not a replacement for organization membership or mandatory permissions.
- **Policy:** A versioned, deterministic rule set that can restrict or condition an operation.
- **Policy Binding:** The attachment of a published Policy version to a scope.
- **Resource Classification:** A classification label attached to a resource or data element.
- **Authorization Decision:** An ephemeral result of evaluating a request. Persist selected decision evidence, not the decision as a mutable domain entity.

## 3. Entity and value-object catalogue

### 3.1 Permission Catalog

| Type | Kind | Key fields | Notes |
|---|---|---|---|
| `PermissionDefinition` | Catalog record | `Code`, `ResourceTypeCode`, `ActionCode`, `Description`, `Status`, `CatalogVersion` | Platform-owned; seeded/versioned by application release |
| `ResourceTypeDefinition` | Catalog record | `Code`, `Description` | Platform-owned |
| `ActionDefinition` | Catalog record | `Code`, `Description` | Platform-owned |

Permission definitions are not tenant-customizable. An organization can select existing permission codes when composing custom roles.

### 3.2 Role model

| Type | Kind | Key fields |
|---|---|---|
| `Role` | Aggregate root | `Id`, `Scope`, `OrganizationId?`, `Code`, `Name`, `Description`, `IsSystemRole`, `Status`, `Version` |
| `RolePermission` | Child entity | `PermissionCode`, `Effect` |
| `RoleAssignment` | Aggregate root | `Id`, `SubjectType`, `SubjectId`, `Scope`, `OrganizationId?`, `RoleId`, `ValidFrom`, `ExpiresAt?`, `Status`, `AssignedBy` |

`Role.Scope` is `Platform` or `Organization`.

- Platform roles have `OrganizationId = null`.
- Organization roles require a non-null `OrganizationId`.
- Built-in roles are seeded and protected from deletion.
- Organization custom roles are owned by exactly one organization.
- Organization roles may contain only active catalog permissions.
- Organization roles cannot contain platform-administration permissions.
- A role assignment must not exceed the assigner's authority. Enforce this through an authorization check and an explicit role-delegation policy.

`RoleAssignment.SubjectType` is initially `User` for platform scope and `Membership` for organization scope. `SubjectId` is opaque. For organization assignments, it stores the `MembershipId`, not `UserId`, so the assignment is tied to a specific organization membership. The membership is revalidated by Organizations at authorization time.

### 3.3 Policy model

| Type | Kind | Key fields |
|---|---|---|
| `Policy` | Aggregate root | `Id`, `Scope`, `OrganizationId?`, `Code`, `Name`, `Status`, `CurrentPublishedVersion` |
| `PolicyVersion` | Child entity / immutable version | `PolicyId`, `Version`, `SchemaVersion`, `Expression`, `CreatedBy`, `CreatedAt`, `PublishedAt?`, `ContentHash` |
| `PolicyBinding` | Aggregate root or independently managed entity | `Id`, `PolicyId`, `PolicyVersion`, `BindingScope`, `OrganizationId?`, `ResourceType?`, `ResourceId?`, `Status` |

Policy scopes:
- `Platform`: authored and managed only by Platform Administrators.
- `Organization`: authored and managed by authorized Owner/Admin subjects within that organization.

A policy version is immutable after publication. Editing a published policy creates a new draft version. A binding points to a specific published version; publishing a new version does not silently mutate existing bindings unless an explicit activation operation updates them.

### 3.4 Resource access and classification

| Type | Kind | Key fields |
|---|---|---|
| `ResourceGrant` | Aggregate root | `Id`, `OrganizationId`, `ResourceType`, `ResourceId`, `SubjectType`, `SubjectId`, `PermissionCode`, `ValidFrom`, `ExpiresAt?`, `Status`, `GrantedBy` |
| `ResourceClassification` | Aggregate root or resource-owned metadata record | `OrganizationId`, `ResourceType`, `ResourceId`, `Classification`, `LabelVersion`, `UpdatedBy` |

Resource grants are explicit and narrow. They cannot:
- grant access across organizations;
- bypass active user and membership checks;
- bypass mandatory platform policy;
- grant a permission that is invalid for the resource type;
- override an explicit Deny.

Classification is preferably owned by the resource module when it is intrinsic business metadata. Governance may own the classification vocabulary and policy semantics. Do not duplicate the authoritative classification value in multiple modules. Define one owner per resource type in its integration contract.

## 4. Aggregate boundaries

### Aggregate A: Role

Root: `Role`

Children: `RolePermission`

Commands:
- `CreateCustomRole`
- `RenameRole`
- `ChangeRoleDescription`
- `AddPermissionToRole`
- `RemovePermissionFromRole`
- `PublishRole` (optional lifecycle if draft/published is required)
- `RetireRole`

Invariants:
1. Role code is unique within its scope.
2. Organization role belongs to exactly one organization.
3. Platform role has no organization ID.
4. Custom role contains only known, active, assignable permissions.
5. No organization custom role can contain platform-only permissions.
6. Built-in roles cannot be deleted or have protected permissions removed.
7. A role cannot be assigned while inactive.
8. Concurrent updates use optimistic concurrency (`Version`).

### Aggregate B: RoleAssignment

Root: `RoleAssignment`

Commands:
- `AssignRole`
- `RevokeRole`
- `ExpireRoleAssignment`

Invariants:
1. Subject type is compatible with assignment scope.
2. Organization assignment references one Membership ID and one Organization ID.
3. Assignment validity interval is valid (`ValidFrom < ExpiresAt` when expiry exists).
4. Assignment is unique for the same subject, role and scope while active, unless the product explicitly supports multiple independent assignment records for audit history.
5. Revoke is idempotent.
6. Assigner must possess the relevant delegation permission and cannot grant beyond their delegation ceiling.
7. Membership status is rechecked at authorization time; a stale assignment does not preserve access after membership revocation.

### Aggregate C: Policy

Root: `Policy`

Children: `PolicyVersion`

Commands:
- `CreatePolicy`
- `CreateDraftVersion`
- `ValidatePolicy`
- `PublishPolicyVersion`
- `RetirePolicy`

Invariants:
1. Policy scope and organization ownership are immutable after creation.
2. Platform policies can only be changed by Platform Administrators.
3. Organization policies can only be changed by authorized actors in the same organization.
4. Published versions are immutable.
5. A version must pass schema validation, type checking and static safety validation before publication.
6. Policy expressions cannot execute arbitrary code, SQL, reflection, network calls or LLM-generated decisions.
7. A published policy must have a supported schema version.
8. Retiring a policy cannot silently remove mandatory platform protections.

### Aggregate D: PolicyBinding

Root: `PolicyBinding` (recommended independent aggregate because bindings have their own lifecycle)

Invariants:
1. Binding scope cannot exceed the policy owner's scope.
2. Organization policy can only bind within its owning organization.
3. Resource binding must match resource organization and resource type.
4. Binding references a published immutable policy version.
5. Activating/deactivating a binding is audited.
6. Platform mandatory policies cannot be disabled by organization administrators.

### Aggregate E: ResourceGrant

Root: `ResourceGrant`

Invariants:
1. Grant organization must match resource organization.
2. Grant permission must be valid for resource type.
3. Subject must be valid for the specified scope.
4. Grant has a bounded validity period where required by policy.
5. Grant cannot override Deny.
6. Grant creation and revocation are audited.
7. A grant is ineffective when its user or membership is inactive.

## 5. Built-in roles

Initial built-in role definitions are seeds, not hardcoded authorization branches.

### Platform scope

- `PlatformAdministrator`
- `PlatformOperator`
- `PlatformAuditor`

### Organization scope

- `Owner`
- `Admin`
- `Developer`
- `KnowledgeManager`
- `Auditor`
- `Member`
- `Viewer`

The permission matrix must be maintained as versioned seed data. Do not infer permissions from role names in application code.

`Owner` and `Admin` are not synonyms. Owner-only operations include ownership transfer and critical organization lifecycle operations. Admin receives only explicitly assigned administrative permissions.

## 6. Authorization decision semantics

A request is not allowed merely because one policy returns Allow.

Mandatory preconditions:
1. Authenticated principal exists.
2. User is active.
3. Organization is active for organization-scoped requests.
4. Membership is active for organization-scoped human requests.
5. Required permission is granted by an applicable Role Assignment or valid Resource Grant.
6. No applicable policy returns Deny.
7. All mandatory platform constraints pass.

The final result is `Allow` only when all mandatory gates pass and the required permission is present. Policy `NotApplicable` does not grant access. A policy `Allow` cannot manufacture a missing RBAC permission.

## 7. Concurrency and consistency

- Use optimistic concurrency for Role and Policy editing.
- Use database uniqueness constraints for active assignments and bindings where applicable.
- Use transactions within the Governance schema for each aggregate command.
- Use Outbox for durable events published after commit.
- Cross-module operations use workflows/sagas and idempotency, not cross-schema transactions.
- Revocation must become effective for subsequent authorization checks. Any cache must have explicit invalidation and a bounded stale window; sensitive operations should use strongly consistent reads or a revocation epoch/version check.

## 8. Explicitly deferred

- Arbitrary user-defined permission codes.
- General-purpose scripting policy engine.
- External policy engine dependency.
- Attribute-based delegation to arbitrary groups before a Group domain exists.
- Agent/service identities as first-class subjects.
- Cross-organization sharing.
- Automatic role inheritance and role hierarchy.
- Fine-grained field-level authorization unless a concrete resource requires it.
