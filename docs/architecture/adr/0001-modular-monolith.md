# ADR-0001: Modular Monolith

- Status: Accepted
- Date: 2026-11-29

## Context
The product needs multiple bounded capabilities but is being built by a small team and must be self-hostable with low operational complexity.

## Decision
Use a Modular Monolith in one .NET Solution. Enforce module boundaries through project references, contracts, schema ownership, and architecture tests. Start with one Host process. Allow a separate Worker process later without turning domain modules into microservices.

## Consequences
Positive:
- Simpler deployment and local development.
- In-process use-case calls without internal HTTP.
- Clear path to split operational workloads later.
- Lower distributed transaction and observability burden.

Negative:
- Requires discipline to prevent shared-database coupling.
- Scaling individual modules independently is not available initially.
- A process failure affects multiple modules in All-in-One mode.
