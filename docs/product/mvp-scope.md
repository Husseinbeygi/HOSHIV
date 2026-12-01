# MVP Scope and Acceptance Criteria

## 1. MVP objective

Prove a complete, secure, observable, local-first AI knowledge workflow. The MVP should be small enough to finish and rigorous enough to demonstrate real AI Systems Engineering.

## 2. In-scope capabilities

### Foundation
- .NET 10 LTS baseline, subject to support-status verification at implementation start.
- One `.sln` and Modular Monolith.
- Blazor Web App with server interactivity.
- PostgreSQL; pgvector is an implementation candidate for the first vector store.
- Docker Compose deployment.
- OpenTelemetry traces, metrics, and structured logs.
- Local Identity.
- External OIDC login integration as a separately testable capability.
- Configuration and secret handling suitable for self-hosted deployments.

### Agents and conversations
- Create, update, publish, and version a basic virtual agent.
- Agent configuration includes system instructions, permitted knowledge sources, permitted tools, model profile, and execution limits.
- Create conversation sessions and persist messages.
- Pin execution to immutable agent and model-profile versions for reproducibility.
- Re-evaluate current authorization on every request; session snapshots do not freeze permissions.

### Knowledge and retrieval
- Upload PDF and plain-text/Markdown documents.
- Extract text and preserve page/section provenance where available.
- Normalize text while retaining original text for citations.
- Chunk, embed, and index content.
- Apply classification and access metadata to sources/chunks.
- Retrieve only authorized chunks before constructing model context.
- Return citations tied to source and page/section metadata.
- Support document re-indexing and deletion with derived-data cleanup.

### Model abstraction
- Capability-based model contracts for chat completion and embeddings.
- Streaming where the selected adapter supports it.
- Explicit capability discovery: tool calling, structured output, streaming, context window, embedding dimensions, and cancellation support.
- Runtime adapter selected after benchmark; do not hard-code a runtime assumption into domain logic.

### Tools
- One controlled REST tool adapter.
- Tool definition includes input schema, output schema, timeout, allowed destination, and policy requirements.
- Authorize tool invocation before execution.
- Record request metadata, outcome, duration, and failure category.
- No arbitrary plugin code in the application process.

### Governance and observability
- Basic RBAC and resource-level authorization.
- Classification labels and deny-by-default retrieval.
- Central outbound/egress decision point for model and tool requests.
- Trace spans for identity, agent resolution, policy decisions, retrieval, model invocation, and tool invocation.
- Raw prompt/document/tool payloads are not stored in ordinary logs.
- Secure trace payload storage is deferred unless a specific debugging requirement justifies it.

## 3. Explicitly out of scope for MVP

- Multi-agent autonomous delegation.
- Visual workflow designer.
- Full MCP server/client ecosystem.
- Arbitrary plugin marketplace and sandbox runtime.
- Broad database connectors (SQL Server, MySQL, etc.).
- Website crawling at scale.
- Real-time streaming ingestion.
- Advanced reranking and multi-stage retrieval optimization.
- Full DLP suite with comprehensive Persian NER.
- Enterprise SCIM provisioning.
- Fine-grained ABAC policy authoring UI.
- Multi-region or high-availability deployment.
- Billing, metering, and commercial SaaS tenant management.

## 4. Demonstration scenario

1. Administrator creates users and a knowledge collection.
2. Administrator uploads a Persian PDF and classifies it as `Confidential`.
3. Administrator grants access to User A and denies User B.
4. User A asks a question; the answer includes citations to the PDF.
5. User B asks the same question and receives no protected content.
6. Trace shows the policy decision and retrieval filtering without revealing the protected source text to an unauthorized operator.
7. Disable public internet after provisioning; the local workflow continues.

## 5. Acceptance criteria

- **AC-01 Build**: clean checkout builds in CI with pinned SDK and deterministic dependency restore where feasible.
- **AC-02 Install**: documented Docker Compose deployment reaches healthy status from a clean host.
- **AC-03 Offline**: after images, packages, model artifacts, and required assets are provisioned, the demonstration succeeds with outbound internet blocked.
- **AC-04 Identity**: Local Identity login works; OIDC login can be configured against a standards-compliant test IdP.
- **AC-05 Authorization**: unauthorized source chunks are filtered before prompt/context construction.
- **AC-06 Non-disclosure**: tests verify that denied content does not appear in model input, response, citations, or ordinary logs.
- **AC-07 Citations**: answer citations resolve to the original source and correct page/section metadata.
- **AC-08 Tool security**: unauthorized tool invocation is denied before network execution.
- **AC-09 Traceability**: one execution can be followed end-to-end using a correlation/trace identifier.
- **AC-10 Provider isolation**: application/domain modules do not reference concrete provider SDKs.
- **AC-11 Architecture**: automated tests reject forbidden cross-module dependencies.
- **AC-12 Deletion**: deleting a source removes or invalidates chunks, embeddings, retrieval entries, and relevant caches according to retention policy.

## 6. Release gate

Do not call the MVP complete if it only produces plausible answers. The authorization-negative test, offline test, citation test, and trace inspection are mandatory release gates.
