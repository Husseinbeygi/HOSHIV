# ADR-0005: Local-First and Offline-Capable Product

- Status: Accepted
- Date: 2026-11-29

## Context
The product must remain useful in restricted networks and must not silently depend on public cloud services.

## Decision
Core runtime capabilities must be available locally. External model/provider usage is optional and subject to Governance and egress policy. Offline support is defined as successful operation after all required images, packages, models, and assets are provisioned and public internet is blocked.

## Consequences
- Asset manifests and offline installation documentation are mandatory.
- No implicit cloud fallback.
- Updates and model downloads are explicit administrative operations.
- Air-gap claims must be validated by network-denial tests.
