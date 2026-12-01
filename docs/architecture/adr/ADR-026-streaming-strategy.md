# ADR-026: Streaming Strategy — SSE as a Projection of Durable State

- Status: Proposed
- Related: [ADR-024](ADR-024-execution-trace-storage.md), [orchestration-api](../../modules/agents-orchestration/api/orchestration-api.md), [architecture overview](../architecture-overview.md)

## Context

Users need token-level feedback and tool-progress updates. Streaming must not become the execution's source of truth: a dropped browser connection must not lose work, and a reconnecting client must not see a divergent history.

All-in-One serves streaming from the same process that runs the pump. Split Host may run the pump in the Worker, so the Web Host needs a durable source to replay from.

## Decision

1. **SSE for external clients** at `GET /api/v1/executions/{executionId}/events` and `GET /api/v1/sessions/{sessionId}/stream`. SSE is chosen over WebSockets because the traffic is server-to-client, text-oriented and works through standard HTTP infrastructure.
2. **The event stream is a projection.** Every event is derived from durable records (execution state transitions, appended steps, message deltas persisted by Conversations). The pump writes durable state first, then publishes to an in-process notifier (All-in-One) or re-reads records on a timer (Split Host).
3. **`Last-Event-ID` replay.** Event ids are monotonic per execution (`execution_id:sequence`); a reconnecting client resumes from the last acknowledged id, with replay served from persisted steps.
4. **Bounded buffer.** Token deltas are coalesced and persisted at most every 250 ms or 1 KB, so reconnection loses at most one coalescing window of cosmetic partial text; the authoritative final message is always persisted.
5. **Blazor UI does not consume its own REST stream.** Server-interactive components call application contracts in-process and render from the same notifier.
6. **Streaming never carries authorization decisions.** If an execution transitions to `WaitingForApproval`, the stream reports the approval requirement but the approval action happens through the REST approval endpoint.

## Alternatives

1. **WebSockets.** Rejected for V1: bidirectional capability is not needed, and SSE has simpler proxy and reconnect semantics.
2. **Polling only.** Rejected: poor perceived latency for token streaming.
3. **Streaming straight from the model adapter to the browser with no persistence.** Rejected: violates durability and replay requirements.

## Consequences

Positive:
- Durable, replayable streaming that survives disconnects and host topology changes.
- Simple client implementation with built-in reconnect.

Negative:
- Coalescing adds tens of milliseconds of latency.
- Event schemas become a public contract requiring versioning discipline.

## Security implications
- The stream endpoint is authorized like the corresponding read endpoint (CP-05/CP-06); an execution's stream is invisible to unauthorized principals.
- No secrets or unredacted payloads in stream frames; classify-aware filtering applies to deltas.

## Operational implications
- Proxies must disable response buffering for the SSE route.
- Split Host adds a bounded re-read interval; the web tier stays stateless.
