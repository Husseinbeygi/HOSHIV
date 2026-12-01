# Governance Policy Model

## 1. Policy authoring authority

| Policy scope | Who may create/edit/publish | Boundary |
|---|---|---|
| Platform | Platform Administrator only | Applies across the installation |
| Organization | Authorized Owner/Admin or delegated policy manager | Applies only inside that organization |

Organization administrators cannot:
- edit platform policies;
- disable mandatory platform policies;
- weaken platform minimum classification or egress requirements;
- bind an organization policy to another organization;
- introduce a policy action or permission not present in the platform catalog.

Platform administrators do not automatically receive access to organization business data. Administrative control and data access are separate permissions.

## 2. Policy decision model

Use four policy outcomes internally:

- `Permit`: policy explicitly permits the request, subject to all mandatory gates.
- `Deny`: policy explicitly denies the request.
- `NotApplicable`: policy does not apply.
- `Indeterminate`: evaluation failed or required attributes are missing/untrusted.

For the product's external authorization response, `Indeterminate` is treated as Deny.

### Deny-Overrides

If any applicable policy returns Deny, the final policy result is Deny, regardless of other Permit results.

However, policy Permit does not bypass the required permission check. The overall authorization algorithm is:

```text
if authentication invalid: Deny
if user inactive: Deny
if organization inactive: Deny
if membership inactive: Deny
if required permission absent: Deny

evaluate all mandatory platform policies
evaluate applicable organization policies
evaluate applicable resource policies

if any result is Deny: Deny
if any required evaluation is Indeterminate: Deny
if all mandatory evaluations pass: Allow
otherwise: Deny
```

This is a deliberate combination of:
- default deny;
- RBAC/Resource Grant as the permission source;
- ABAC policies as constraints;
- Deny-Overrides across applicable policies.

## 3. Policy expression model

Do not execute arbitrary C#, JavaScript, Python, SQL, CEL supplied by an administrator, or LLM-generated code in the Host process.

Use a typed, versioned expression AST. Example conceptual JSON:

```json
{
  "schemaVersion": 1,
  "effect": "Deny",
  "all": [
    {
      "attribute": "resource.classification",
      "operator": "GreaterThanOrEqual",
      "value": "Confidential"
    },
    {
      "attribute": "subject.clearance",
      "operator": "LessThan",
      "valueFrom": "resource.classification"
    }
  ]
}
```

The actual AST schema must be strongly typed and validated. Only allow-listed attributes, operators and value types are supported.

Initial operators:
- `Equal`
- `NotEqual`
- `In`
- `NotIn`
- `GreaterThan`
- `GreaterThanOrEqual`
- `LessThan`
- `LessThanOrEqual`
- `Exists`
- `NotExists`
- `Contains` for explicitly supported collection attributes
- `StartsWith` only for explicitly approved string attributes

No implicit type coercion. Unknown attributes, invalid operators, invalid enum values or missing required values fail validation.

## 4. Attribute namespaces

### Subject
- `subject.user_id`
- `subject.account_status`
- `subject.membership_id`
- `subject.membership_status`
- `subject.organization_id`
- `subject.department` (only when a trusted source exists)
- `subject.clearance` (only when explicitly assigned by a trusted authority)

### Resource
- `resource.id`
- `resource.type`
- `resource.organization_id`
- `resource.owner_id`
- `resource.classification`
- `resource.tags`

### Action
- `action.code`
- `action.data_export`
- `action.external_transmission`

### Environment
- `environment.timestamp`
- `environment.network_zone`
- `environment.execution_mode`
- `environment.purpose`
- `environment.device_trust` (only when supplied by a trusted device posture source)

Do not trust caller-supplied values for identity, membership status, classification, clearance or organization ownership. Attributes must be resolved from trusted module contracts or verified execution context.

## 5. Attribute resolution

Use explicit providers:
- Identity attribute provider -> Identity Contracts.
- Organization attribute provider -> Organizations Contracts.
- Resource attribute provider -> resource-owning module contract.
- Environment attribute provider -> trusted server execution context.

Each attribute has:
- name;
- type;
- source;
- trust level;
- freshness requirement;
- null/missing behavior.

Missing required security attributes result in `Indeterminate`, therefore Deny.

## 6. Policy binding and precedence

Applicable policies are collected by:
1. mandatory platform policies;
2. platform policies bound to the action/resource scope;
3. organization policies;
4. resource-specific policies.

Do not use numeric priority to allow an Allow to override a Deny. With Deny-Overrides, priority may be used for deterministic evaluation ordering and diagnostics only; it must not change the result.

An organization policy may add a Deny. It cannot disable or replace a mandatory platform policy.

## 7. Policy lifecycle

`Draft -> Validated -> Published -> Retired`

- Drafts are editable.
- Validation performs schema validation, type checking, attribute allow-list validation and safety checks.
- Published versions are immutable.
- A new edit creates a new version.
- Bindings reference an exact published version.
- Rollback is a new binding activation to a prior approved version, not mutation of a published version.
- Every publish, bind, unbind, activate and retire operation is audited.

## 8. Caching

Policy decision caching is security-sensitive.

Cache key must include at least:
- subject and membership identity;
- organization;
- action;
- resource identity and relevant resource version;
- policy/binding version;
- role-assignment version or authorization epoch;
- classification version;
- relevant environment attributes.

Do not cache decisions involving rapidly changing or high-risk attributes unless their freshness is guaranteed. Membership revocation, role revocation, policy changes and classification changes must invalidate affected decisions. For the initial release, prefer no decision cache for sensitive operations.
