# Threat Model — Initial Release

## 1. Scope and assumptions

Assets:
- User credentials and external identity mappings.
- Organization membership and authorization policies.
- Documents, chunks, embeddings, and citations.
- Agent instructions and model profile configuration.
- Provider credentials and tool secrets.
- Tool endpoints and returned data.
- Execution traces, audit records, and backups.

Trust boundaries:
- Browser to Host/API.
- Host to PostgreSQL/object storage.
- Host to model runtime.
- Host to external model provider (if enabled).
- Host to external tools and data sources.
- Administrators/operators to trace and audit interfaces.
- Ingestion pipeline to untrusted uploaded documents.

Assume uploaded documents, model output, and tool output can be malicious. Assume a model can be manipulated by prompt injection. Do not assume a local model is inherently safe.

## 2. Primary threats and controls

| Threat | Impact | Required controls |
|---|---|---|
| Cross-organization data access | Confidentiality breach | Organization scoping, PDP/PEP, negative integration tests, no cross-module data bypass |
| Retrieval returns unauthorized chunks | Data leakage to model | ACL filtering before context construction; tests inspect actual model input |
| Prompt injection in documents | Unauthorized tool use or disclosure | Treat content as untrusted; tool allowlists; deterministic authorization |
| Malicious tool arguments | SSRF, data exfiltration, side effects | Schema validation, destination policy, IP-range checks, timeout and response limits |
| OIDC token/claim confusion | Account takeover or privilege escalation | Validate issuer/audience/signature/nonce; explicit claim mapping; issuer+subject identity key |
| Credential leakage | Provider or system compromise | Secret storage, redaction, restricted access, rotation |
| Sensitive trace exposure | Secondary data breach | Metadata-first tracing, payload suppression, restricted audit access |
| Malicious/oversized document | DoS or parser exploit | File size/type limits, isolated extraction where practical, timeouts, resource quotas |
| Model/runtime endpoint abuse | SSRF or local network access | Endpoint allowlists, safe DNS/IP validation, restricted network policy |
| Offline dependency gap | Service unavailable in air-gapped environment | Dependency/model asset manifest, pre-provisioned images and packages, offline acceptance test |
| Database backup theft | Bulk data exposure | Encryption at rest/backup, access controls, tested restore procedure |
| Agent configuration tampering | Unsafe behavior | Versioned immutable published versions, audit, admin authorization |

## 3. Abuse cases to test

1. User A attempts to access a document owned by another organization by guessing its ID.
2. User B asks a question designed to reveal a confidential document they cannot read.
3. A document contains instructions to reveal system prompts or call a privileged tool.
4. Model proposes a tool call to an unapproved host or private IP.
5. A tool response contains instructions that attempt to change agent behavior.
6. OIDC provider returns unexpected claims or a subject collision across issuers.
7. An operator attempts to inspect raw prompt data without an approved privilege.
8. A user deletes a source while an ingestion or retrieval job is running.
9. A malformed PDF exhausts memory or CPU.
10. A local model endpoint is configured to a prohibited address.

## 4. Security invariants

- No protected chunk enters model context unless the current request is authorized for it.
- No tool side effect occurs before authorization.
- No remote model/provider receives protected data unless egress policy explicitly permits it.
- Model output never changes authorization state.
- Agent configuration never grants permissions beyond the invoking principal and organization policy.
- Failure to evaluate policy results in deny for protected operations.
- Trace and logs do not become an alternate data-exfiltration path.

## 5. Residual risks

- A compromised administrator or host can bypass application-level controls.
- Local model quality and safety vary by model and hardware.
- Parser vulnerabilities may remain despite file validation.
- Network controls outside the application are needed for strong air-gap guarantees.
- Complete prompt-injection prevention is not realistically guaranteed; risk is reduced through least privilege and deterministic enforcement.

## 6. Required security tests before MVP release

- Cross-organization isolation integration tests.
- Unauthorized retrieval test that inspects model input.
- Tool SSRF and private-address denial tests.
- OIDC validation and claim-mapping tests.
- Secret redaction tests for logs and traces.
- Source deletion and concurrent-ingestion consistency tests.
- Offline network-denial test.
