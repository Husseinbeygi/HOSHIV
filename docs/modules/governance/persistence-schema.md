# Governance PostgreSQL Persistence Schema

Status: Proposed logical schema. Final SQL migrations follow implementation review.

## 1. Schema ownership

All tables below belong to PostgreSQL schema `governance`. No FK points to `identity`, `organizations`, `agents`, `knowledge`, `tools` or other module schemas.

Use UUID primary keys, `timestamptz` timestamps, explicit status columns, optimistic concurrency versions and audit metadata.

## 2. Catalog tables

### `resource_type_definitions`
- `code varchar(120) primary key`
- `description varchar(500) not null`
- `is_active boolean not null`
- `catalog_version integer not null`

### `action_definitions`
- `code varchar(120) primary key`
- `description varchar(500) not null`
- `is_active boolean not null`

### `permission_definitions`
- `code varchar(200) primary key`
- `resource_type_code varchar(120) not null` (logical catalog reference; same schema FK is acceptable)
- `action_code varchar(120) not null`
- `description varchar(500) not null`
- `is_active boolean not null`
- `is_platform_only boolean not null default false`
- `catalog_version integer not null`

Add same-schema FKs from permission to resource type and action definitions. Catalog changes are delivered through application releases/migrations, not organization APIs.

## 3. Role tables

### `roles`
- `id uuid primary key`
- `scope varchar(20) not null check (scope in ('Platform','Organization'))`
- `organization_id uuid null`
- `code varchar(120) not null`
- `name varchar(200) not null`
- `description varchar(1000) null`
- `is_system_role boolean not null`
- `status varchar(20) not null`
- `version integer not null`
- `created_at timestamptz not null`
- `created_by uuid not null`
- `updated_at timestamptz not null`
- `updated_by uuid not null`

Check constraint:
- Platform => `organization_id is null`
- Organization => `organization_id is not null`

Unique indexes:
- Platform: unique `(code)` where `scope = 'Platform'`
- Organization: unique `(organization_id, code)` where `scope = 'Organization'`

### `role_permissions`
- `role_id uuid not null references governance.roles(id)`
- `permission_code varchar(200) not null references governance.permission_definitions(code)`
- `created_at timestamptz not null`
- primary key `(role_id, permission_code)`

Role permission mutation must validate role scope, permission status and `is_platform_only`.

### `role_assignments`
- `id uuid primary key`
- `scope varchar(20) not null`
- `organization_id uuid null`
- `subject_type varchar(30) not null`
- `subject_id uuid not null`
- `role_id uuid not null references governance.roles(id)`
- `status varchar(20) not null`
- `valid_from timestamptz not null`
- `expires_at timestamptz null`
- `assigned_by uuid not null`
- `assigned_at timestamptz not null`
- `revoked_by uuid null`
- `revoked_at timestamptz null`
- `version integer not null`

Recommended constraints:
- Valid interval check.
- Platform assignment => platform subject type `User`, null organization.
- Organization assignment => subject type `Membership`, non-null organization.
- Unique active assignment key should be enforced using a partial unique index only if the product disallows duplicate active assignments. Recommended key: `(scope, organization_id, subject_type, subject_id, role_id) WHERE status = 'Active'`.
- Application must verify that the role scope and organization match the assignment.

There is intentionally no FK from `subject_id` to Identity or Organizations.

## 4. Policy tables

### `policies`
- `id uuid primary key`
- `scope varchar(20) not null check (scope in ('Platform','Organization'))`
- `organization_id uuid null`
- `code varchar(120) not null`
- `name varchar(200) not null`
- `status varchar(20) not null`
- `created_at timestamptz not null`
- `created_by uuid not null`
- `updated_at timestamptz not null`
- `updated_by uuid not null`
- `version integer not null`

Scope check mirrors roles. Unique code per platform scope or per organization.

### `policy_versions`
- `id uuid primary key`
- `policy_id uuid not null references governance.policies(id)`
- `version_number integer not null`
- `schema_version integer not null`
- `expression jsonb not null`
- `effect varchar(20) not null check (effect in ('Permit','Deny'))`
- `content_hash varchar(128) not null`
- `status varchar(20) not null`
- `created_at timestamptz not null`
- `created_by uuid not null`
- `published_at timestamptz null`
- `published_by uuid null`
- unique `(policy_id, version_number)`

Published rows must be immutable. Enforce through application rules and, if warranted, a database trigger.

### `policy_bindings`
- `id uuid primary key`
- `policy_id uuid not null references governance.policies(id)`
- `policy_version_id uuid not null references governance.policy_versions(id)`
- `binding_scope varchar(20) not null`
- `organization_id uuid null`
- `resource_type_code varchar(120) null`
- `resource_id varchar(256) null`
- `status varchar(20) not null`
- `activated_at timestamptz null`
- `activated_by uuid null`
- `created_at timestamptz not null`
- `created_by uuid not null`
- `version integer not null`

A binding must reference a published version of the same policy. Scope compatibility is validated in Application and Domain logic. Resource binding requires both resource type and resource ID.

## 5. Resource access tables

### `resource_grants`
- `id uuid primary key`
- `organization_id uuid not null`
- `resource_type_code varchar(120) not null`
- `resource_id varchar(256) not null`
- `subject_type varchar(30) not null`
- `subject_id uuid not null`
- `permission_code varchar(200) not null references governance.permission_definitions(code)`
- `status varchar(20) not null`
- `valid_from timestamptz not null`
- `expires_at timestamptz null`
- `granted_by uuid not null`
- `granted_at timestamptz not null`
- `revoked_by uuid null`
- `revoked_at timestamptz null`

Index for lookup:
`(organization_id, resource_type_code, resource_id, subject_type, subject_id, status)`

A resource grant can contribute a narrowly scoped permission but cannot bypass identity, membership, organization boundary or policy constraints.

## 6. Decision and audit tables

### `authorization_decisions`
- `id uuid primary key`
- `subject_user_id uuid null`
- `organization_id uuid null`
- `membership_id uuid null`
- `permission_code varchar(200) not null`
- `resource_type_code varchar(120) not null`
- `resource_id varchar(256) not null`
- `outcome varchar(20) not null`
- `reason_code varchar(120) not null`
- `policy_set_version varchar(256) not null`
- `correlation_id varchar(128) null`
- `evaluated_at timestamptz not null`
- `duration_ms integer not null`

Do not store raw attribute bags or resource content by default. Keep detailed diagnostic traces in a separately protected store if required.

### `governance_audit_events`
- `id uuid primary key`
- `actor_user_id uuid null`
- `organization_id uuid null`
- `event_type varchar(160) not null`
- `target_type varchar(120) not null`
- `target_id varchar(256) not null`
- `reason varchar(1000) null`
- `correlation_id varchar(128) null`
- `occurred_at timestamptz not null`
- `metadata jsonb not null default '{}'`

Metadata must be allow-listed and scrubbed. Never put secrets, credentials, raw tokens or document contents in audit metadata.

## 7. Indexing and retention

- Index all foreign-key columns.
- Index policy bindings by scope/status and resource scope.
- Index assignments by subject, organization and status.
- Partition decision logs by time only when volume justifies operational complexity.
- Define retention and archival policies before production. Audit retention may differ from decision diagnostic retention.
- Use append-only semantics for audit events; restrict update/delete privileges at the database role level where practical.

## 8. Tenant isolation

`organization_id` is present on every organization-scoped record. It is not trusted merely because it exists in a row or request.

Enforce scope consistency in application commands and authorization. Add PostgreSQL Row-Level Security only as defense-in-depth if the connection/session context can be set and reset safely with connection pooling. RLS must not replace module-level authorization or explicit organization predicates.
