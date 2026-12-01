# Model Runtime Benchmark Plan

## Purpose
Select the first local runtime adapter based on measured fit, not familiarity or popularity.

## Workload
Use the same model artifacts and quantization where supported. Include:
- Persian question answering.
- English question answering.
- Persian/English mixed content.
- RAG answer grounded in supplied context.
- Prompt-injection resistance as an application-level test (not a model-only score).
- Tool selection and strict JSON/schema output.
- Streaming and cancellation.
- Long-context degradation.
- Concurrent requests.

## Metrics
- Quality: human-reviewed answer correctness and faithfulness.
- Retrieval-grounded faithfulness and citation precision.
- Tool-call exact-match / schema-validity rate.
- Time to first token.
- End-to-end latency.
- Tokens per second.
- Peak RAM/VRAM and CPU utilization.
- Concurrent request throughput.
- Startup and model-load time.
- Offline deployment complexity.
- Adapter maintenance and license compatibility.

## Candidate runtime families
Candidates may include Ollama, llama.cpp-based servers, vLLM, ONNX Runtime, and .NET-native inference options. This is a candidate list, not a commitment.

## Method
1. Freeze a representative model and dataset.
2. Record hardware and software versions.
3. Run warm and cold tests.
4. Run single-user and concurrent tests.
5. Record failures and unsupported capabilities, not only average speed.
6. Publish raw results and a short decision report.
7. Select one initial adapter; keep at least one alternative on the roadmap.

## Decision rule
A runtime that is fast but fails required tool calling, offline operation, licensing, or hardware constraints is not an acceptable MVP choice.
