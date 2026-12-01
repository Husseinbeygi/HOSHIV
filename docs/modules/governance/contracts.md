# Governance Application Contracts

## 1. Contract principles

- Contracts are provider- and persistence-independent.
- Public contracts use stable identifiers and explicit value objects.
- No EF Core entity, DbContext, IQueryable or database model crosses a module boundary.
- The PEP must obtain decisions from the trusted Governance implementation; callers must not be able to construct an Allow result and pass it as proof.
- Use cancellation tokens on asynchronous operations.
- Return stable reason codes, not internal policy details.

## 2. Authorization request

```csharp
public sealed record AuthorizationRequest(
    Guid UserId,
    Guid OrganizationId,
    Guid? MembershipId,
    string PermissionCode,
    ResourceReference Resource,
    AuthorizationEnvironment Environment);

public sealed record ResourceReference(
    string ResourceType,
    string ResourceId,
    Guid OrganizationId,
    string? ResourceVersion = null);

public sealed record AuthorizationEnvironment(
    string Purpose,
    string ExecutionMode,
    DateTimeOffset RequestedAt,
    string? CorrelationId);
```

The request is a request to evaluate, not proof that its fields are trustworthy. Governance resolves or validates security-sensitive attributes from trusted providers. `UserId`, `MembershipId` and `OrganizationId` must be derived from authenticated server context and validated membership, not accepted as arbitrary client assertions.

## 3. Decision response

```csharp
public enum AuthorizationOutcome
{
    Allow,
    Deny,
    Indeterminate
}

public sealed record AuthorizationDecision(
    Guid DecisionId,
    AuthorizationOutcome Outcome,
    string ReasonCode,
    string PolicySetVersion,
    DateTimeOffset EvaluatedAt);
```

Only Governance creates decisions. Consumers should receive the result as an immutable response from the trusted service. Do not serialize internal policy expressions or sensitive attribute values to clients.

## 4. Core interfaces

```csharp
public interface IAuthorizationService
{
    Task<AuthorizationDecision> EvaluateAsync(
        AuthorizationRequest request,
        CancellationToken cancellationToken);
}

public interface IRoleManagementService
{
    Task<Guid> CreateCustomRoleAsync(
        CreateCustomRoleCommand command,
        CancellationToken cancellationToken);

    Task AssignRoleAsync(
        AssignRoleCommand command,
        CancellationToken cancellationToken);

    Task RevokeRoleAsync(
        RevokeRoleCommand command,
        CancellationToken cancellationToken);
}

public interface IPolicyManagementService
{
    Task<Guid> CreatePolicyAsync(
        CreatePolicyCommand command,
        CancellationToken cancellationToken);

    Task<PolicyValidationResult> ValidateDraftAsync(
        ValidatePolicyCommand command,
        CancellationToken cancellationToken);

    Task PublishVersionAsync(
        PublishPolicyVersionCommand command,
        CancellationToken cancellationToken);

    Task BindPolicyAsync(
        BindPolicyCommand command,
        CancellationToken cancellationToken);
}

public interface IResourceGrantService
{
    Task GrantAsync(
        GrantResourceAccessCommand command,
        CancellationToken cancellationToken);

    Task RevokeAsync(
        RevokeResourceAccessCommand command,
        CancellationToken cancellationToken);
}
```

These interfaces are illustrative. Split query and command contracts if the implementation requires separate read models or external consumers.

## 5. Events

Domain events remain inside Governance. Integration events are published through an Outbox after commit.

Initial integration events:
- `RoleCreated`
- `RolePermissionsChanged`
- `RoleAssignmentGranted`
- `RoleAssignmentRevoked`
- `PolicyVersionPublished`
- `PolicyBindingActivated`
- `PolicyBindingDeactivated`
- `ResourceGrantCreated`
- `ResourceGrantRevoked`

Events must carry identifiers, versions and correlation metadata. Do not include passwords, tokens, raw document content or full sensitive attribute bags.

## 6. Cross-module dependencies

Governance may consume:
- `IUserStatusQuery` from Identity.Contracts;
- `IMembershipAccessQuery` from Organizations.Contracts;
- resource metadata contracts from the owning resource module.

Resource modules consume only `Governance.Contracts`.

No direct table reads across schemas. No cross-module foreign keys. No shared DbContext.
