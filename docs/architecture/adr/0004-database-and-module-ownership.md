# ADR-0004: Database and Module Ownership

- Status: Accepted
- Date: 2026-11-29

## Context
A modular monolith can degrade into a distributed monolith if modules share persistence entities and query each other's tables.

## Decision
Use PostgreSQL with schema and DbContext ownership per module. No cross-module foreign keys, EF navigation properties, or direct table access. Cross-module communication uses contracts and explicit application-level queries/events.

## Consequences
- Stronger boundaries and clearer migration ownership.
- Some cross-module queries require projections or orchestration.
- Consistency across modules must be designed explicitly.
