# ADR-025: Conversation Turn Concurrency — One Active Turn per Session

- Status: Proposed
- Related: [ADR-017](ADR-017-session-snapshot-semantics.md), [ADR-020](ADR-020-durable-execution-leasing-and-checkpointing.md), [conversations-api](../../modules/agents-orchestration/api/conversations-api.md)

## Context

A session has an ordered message history and an ordered execution history. Two turns executing concurrently on one session would interleave tool calls and messages, produce non-deterministic context windows, and make the history unreadable.

A single conversation cannot safely execute multiple turns in parallel; that must be an explicit rule rather than an accidental consequence of optimistic concurrency.

## Decision

1. **At most one active turn per session.** Enforced by a unique partial index in Orchestration on `(session_id)` where status is one of `Queued`, `Running`, `WaitingForModel`, `WaitingForTool`, `WaitingForApproval`.
2. **Submission semantics (V1)** — a second message sent while a turn is active is rejected with HTTP 409 `conversation_turn_in_progress` and an `activeExecutionId`. The client can adopt the active stream or wait.
3. **Optimistic guard.** Conversations increments `turn_epoch` per accepted message; a stale submission with an older epoch is rejected even if the Orchestration index has not yet been observed (defense in depth across modules without a cross-schema transaction).
4. **No silent queueing in V1.** Optional FIFO queueing is documented as a deferred enhancement (requires an explicit `enqueue` flag, a queue table and fairness rules).
5. **Cancellation frees the turn** only when the execution reaches a terminal state; a cancelled execution is terminal.

## Alternatives

1. **Parallel turns per session with message ordering by sequence.** Rejected: context-window construction becomes non-deterministic and tool side effects can interleave unpredictably.
2. **Single global lock per user.** Rejected: too coarse; blocks unrelated sessions.
3. **Queue everything with no rejection.** Rejected for V1: hides latency from clients and complicates cancellation semantics.

## Consequences

Positive:
- Deterministic history and context.
- Simple client contract with a clear error.

Negative:
- Power users cannot open parallel branches from one session in V1; they create additional sessions.

## Security implications
- No security-bearing change; prevents confused ordering that could otherwise cause a stale-context authorization mismatch.
- The active-turn error does not disclose other users' activity.

## Operational implications
- The unique index is the operational safety net for Split Host races.
- Stuck turns (for example a crashed worker) must be released by lease expiry, not by an administrator clearing a flag.
