# Enterprise AI Platform — Architecture Foundation

> Working title: `ProjectName` (product name intentionally undecided)

This repository pack defines Phase 0: product boundaries, MVP scope, architecture, module ownership, security posture, deployment model, threat model, and initial architecture decision records.

## Decisions already confirmed

- Audience: both developers/technical teams and enterprises.
- Authentication: both local identity and external OIDC identity providers.
- Model runtime: provider/runtime abstraction first; concrete runtime selection follows an evidence-based benchmark.
- Product shape: open source, self-hosted, local-first, offline-capable, enterprise-governed.
- Implementation: .NET/C#, one Solution, Modular Monolith, Blazor UI.
- Deployment: All-in-One first; preserve the option to run a separate Worker host from the same Solution.
- No domain microservices in the initial architecture.

## How to use these documents

1. Review `docs/product/product-vision.md` and `docs/product/mvp-scope.md`.
2. Review `docs/architecture/architecture-overview.md` and `module-boundaries.md`.
3. Review all ADRs. Amend or supersede decisions explicitly; do not silently contradict them.
4. Review `docs/security/security-architecture.md` and `threat-model.md`.
5. Approve Phase 0 exit criteria before implementation starts.

## Status vocabulary

- **Proposed**: recommended, not yet accepted.
- **Accepted**: explicitly agreed and binding until superseded by an ADR.
- **Deferred**: intentionally postponed; not an implicit commitment.
- **Rejected**: considered and ruled out for stated reasons.

## Important implementation rule

The architecture is not a license to build every planned module immediately. Implement the smallest vertical slice that proves the core architecture. Do not create empty projects for every future capability.
