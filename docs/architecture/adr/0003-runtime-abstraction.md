# ADR-0003: Model Runtime Abstraction Before Runtime Selection

- Status: Accepted
- Date: 2026-11-29

## Context
The platform must remain provider/runtime independent and support local-first operation. Runtime trade-offs depend on hardware, model, quantization, language, tool calling, throughput, and deployment constraints.

## Decision
Define capability-based model contracts first. Select the initial runtime only after a reproducible benchmark against representative workloads. Keep concrete provider/runtime SDKs inside adapter projects.

## Benchmark dimensions
- Persian and English answer quality.
- RAG faithfulness and citation adherence.
- Tool-call correctness and structured output.
- Streaming and cancellation behavior.
- Context-window behavior.
- Latency: time-to-first-token and end-to-end.
- Throughput under concurrent requests.
- RAM/VRAM/CPU requirements.
- Offline installation and operational maturity.
- License and redistribution constraints.

## Consequences
- Avoids premature dependency on a popular runtime.
- Requires a benchmark harness and representative evaluation set.
- Capability differences must be explicit; do not pretend all adapters behave identically.
