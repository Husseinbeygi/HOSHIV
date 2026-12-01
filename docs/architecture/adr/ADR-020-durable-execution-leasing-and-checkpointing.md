# ADR-020: Durable Execution with Lease-Based Claiming and Checkpointing

- Status: Proposed
- Related: [ADR-019](ADR-019-react-engine.md), [ADR-021](ADR-021-tool-invocation-and-idempotency.md), [recovery-and-checkpointing](../../modules/agents-orchestration/orchestration/recovery-and-checkpointing.md)

## Context

Executions span model calls and external tool calls that can take tens of seconds. Holding a database transaction open across those calls is unacceptable (connection starvation, lock retention, long vacuum risk). An in-memory execution cannot survive a process restart. Yet the system must support All-in-One (single process) and Split Host (Web Host plus Worker Host) from the same solution.

Crash recovery must answer two questions deterministically: who owns an execution right now, and what is the last known committed point.

## Decision

1. **Every execution is a durable row.** `orchestration.agent_executions` holds current state, pins, budget summary and lease columns. No execution state exists only in memory.
2. **No database transaction is held across a model call or a tool call.** A step is: claim and load, commit state transition, perform the external call outside the transaction, then commit the step result. A short transaction covers only the state change.
3. **Lease-based claiming.** A worker claims an execution by an atomic conditional update setting `lease_owner_id`, `lease_expires_at = now() + 20s` and incrementing `lease_fencing_token`. Only the holder of the current fencing token may write step results. A stale worker that resumes after its lease expired is rejected by the fencing-token predicate.
4. **Heartbeat every 5 s.** Lease expiry (20 s) is the crash detector; there is no separate liveness protocol.
5. **Append-only steps with idempotent transitions.** `execution_steps` has unique `(execution_id, step_sequence)`; writing the same step twice is a no-op via `ON CONFLICT DO NOTHING` followed by a read.
6. **Checkpoint per completed step.** `execution_checkpoints` stores the last committed `step_sequence` plus the loop counter snapshot needed to resume. Checkpoints are written in the same transaction as the step result.
7. **Retry with exponential backoff and jitter** for transient failures, bounded by attempt counters per step kind; exhaustion moves the execution to dead-letter.
8. **Cancellation is a durable flag**, not a thread abort. The executor observes `cancel_requested_at` and the cancellation epoch at every stage boundary.

## Alternatives

1. **In-memory execution with database persistence only at the end.** Rejected: loses work on restart and cannot enforce budgets across hosts.
2. **Database transaction spanning the whole loop.** Rejected: unacceptable lock and connection hold times.
3. **Message-queue-only coordination with no execution row.** Rejected: the durable record must exist even if the broker is lost, and V1 must work offline with PostgreSQL alone.
4. **Advisory-lock exclusivity.** Rejected in favor of fencing tokens because a resumed stale worker could still write after a lock is released; fencing tokens make stale writes impossible.

## Consequences

Positive:
- Restart-safe in both deployment modes; deterministic ownership via fencing tokens.
- No long transactions.

Negative:
- Every step requires at least two round trips.
- Recovery logic must be tested with fault injection.

## Security implications
- Only the worker service identity holds leases; it is an infrastructure identity and cannot substitute for user authorization ([ADR-018](ADR-018-execution-identity-and-on-behalf-of-authorization.md)).
- Dead-lettered executions retain their authorization decision references for review.

## Operational implications
- Split Host: the Worker host owns the pump; All-in-One: the same pump runs as a hosted service. Both use identical code paths.
- Operators need a dead-letter inspection and replay procedure.
- Workers must have synchronized clocks (NTP) for lease expiry correctness.

## Open questions
- Whether the pump should use `FOR UPDATE SKIP LOCKED` polling or PostgreSQL `LISTEN/NOTIFY`. Proposal: polling with `SKIP LOCKED` in V1, notify as a latency optimization later.
