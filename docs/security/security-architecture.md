# Security Architecture

## 1. Security objectives

- Prevent unauthorized disclosure of organizational data.
- Prevent unauthorized tool execution and outbound data transfer.
- Preserve tenant/organization isolation.
- Make security decisions deterministic and auditable.
- Minimize sensitive data in logs, traces, and model context.
- Support offline and restricted-network operation.

## 2. Identity model

Authentication methods:
- Local Identity.
- External OIDC provider(s).

Both map to a canonical internal principal:
- Internal user ID.
- Organization memberships.
- Account state.
- Authentication method and external issuer/subject mapping.
- Authentication assurance metadata where available.

Never use email address as the durable external identity key. Use issuer + subject for OIDC linkage. Normalize and validate issuer configuration. Validate signature, issuer, audience, expiry, nonce/state, and redirect URI. Use Authorization Code Flow with PKCE for interactive clients. Do not implement implicit flow.

OIDC integration does not mean the platform becomes an Identity Provider. SAML, SCIM, LDAP/AD synchronization, and enterprise provisioning are deferred unless demanded by validated users.

## 3. Authorization model

Use RBAC plus ABAC:
- Subject: user, organization membership, service identity.
- Resource: agent, source, document, chunk, tool, model profile, conversation.
- Action: read, create, update, publish, execute, retrieve, export, administer.
- Context: organization, classification, purpose, request origin, current policy.
- Obligations: redact, restrict model route, prevent export, limit fields, require approval.

The Governance module provides a deterministic PDP. Enforcement points must exist at:
1. API/use-case entry.
2. Agent resolution and publication.
3. Knowledge source/document access.
4. Retrieval before context assembly.
5. Tool invocation before side effects.
6. Model/embedding/other egress before outbound transfer.
7. Administrative export and trace inspection.

Fail closed for protected data and sensitive side effects if policy evaluation is unavailable.

## 4. Data classification

Initial taxonomy:

| Level | Default handling |
|---|---|
| Public | May use approved local or remote models subject to organization policy |
| Internal | Local by default; remote only with explicit policy |
| Confidential | Local only by default; remote only after explicit authorization and approved redaction |
| Restricted | Local-only, tightly scoped access |
| Top Secret | Deny external processing; require isolated deployment and explicit operational controls |

Classification is metadata, not authorization by itself. Access still requires subject/resource/action policy evaluation.

Classification applies to sources, documents, chunks, tool inputs/outputs, conversation messages, and model requests where derived from protected content. Use conservative inheritance; a chunk must not become less restricted than its source unless an authorized declassification workflow explicitly says so.

## 5. Egress control

All outbound data paths must be inventoried and governed:
- Chat completion.
- Embeddings.
- Reranking.
- OCR/document extraction services.
- External REST/MCP tools.
- Web retrieval/crawling.
- Telemetry/export.
- Package/model downloads and update checks.

For each egress request, evaluate:
- Destination allowlist and transport security.
- Data classification.
- Organization policy.
- Model/tool approval.
- Redaction obligations.
- Data residency.
- User/agent authorization.
- Request size and rate limits.

The default for unapproved destinations is deny. Local runtime calls still require endpoint validation to prevent SSRF and unexpected network access.

## 6. Secrets

- Never commit secrets or place them in source control.
- Store secrets outside agent prompts and ordinary database fields.
- Use environment variables or mounted secret files for initial self-hosted deployment; document limitations.
- Encrypt persisted provider credentials with a deployment-specific key-management strategy before production.
- Never return secrets to the browser after initial write.
- Redact credentials from logs, exceptions, traces, and diagnostics.
- Define rotation and backup/restore procedures.

## 7. Tool execution

- Authorize before invocation.
- Validate arguments against a strict schema.
- Enforce destination allowlists, DNS/IP checks, timeouts, response-size limits, and cancellation.
- Prevent access to loopback, link-local, metadata endpoints, and private network ranges unless explicitly allowed by administrator policy.
- Treat tool output as untrusted input.
- Tool output must not override system policy or instructions.
- Record tool identity, destination, policy result, timing, and outcome.
- Arbitrary third-party code must not execute inside the Host process.

## 8. Prompt injection and untrusted content

- Retrieved documents, tool outputs, and user messages are untrusted data.
- Delimit and label retrieved content; never merge it into system policy.
- Model instructions cannot grant access, alter permissions, or approve egress.
- Tool selection proposed by a model is only a request; the application validates and authorizes it.
- Do not rely on prompt wording as a security boundary.
- Use deterministic output validation and policy checks for sensitive actions.

## 9. Audit and privacy

Audit security-relevant events:
- Authentication success/failure and identity-link changes.
- Role/membership/policy changes.
- Agent publication and configuration changes.
- Classification changes and declassification.
- Access denials.
- Tool and egress authorization decisions.
- Sensitive exports and trace payload access.

Keep audit metadata minimal but sufficient. Protect audit integrity and restrict deletion. Define retention per deployment. Do not store raw prompts/documents by default.
