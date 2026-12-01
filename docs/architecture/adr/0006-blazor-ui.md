# ADR-0006: Blazor Web App

- Status: Accepted
- Date: 2026-11-29

## Context
The implementation preference is a .NET-centric codebase with a maintainable administrative and user interface.

## Decision
Use Blazor Web App with server interactivity for the initial UI. UI calls application use cases in-process; external consumers use REST APIs. Use SignalR-backed streaming/progress where appropriate.

## Consequences
- Keeps the primary application stack in .NET.
- Requires attention to circuit lifetime, reconnection, memory use, and scale-out.
- Browser must never receive provider secrets.
