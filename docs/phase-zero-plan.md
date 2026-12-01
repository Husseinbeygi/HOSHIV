# Phase 0 — Architecture Foundation Plan

## Goal
Reach an implementation-ready baseline with agreed scope, boundaries, security invariants, deployment assumptions, and executable architecture rules.

## Work packages

### P0.1 Product and MVP definition
Deliverables:
- Product vision.
- Target personas.
- MVP scope and non-goals.
- Demonstration scenario and acceptance criteria.

Exit:
- Both target audiences are described.
- MVP is limited to one end-to-end workflow.
- Non-goals are explicit.

### P0.2 Architecture and module boundaries
Deliverables:
- Architecture overview.
- Module ownership matrix.
- Dependency rules.
- Data ownership and event rules.

Exit:
- Each initial module has one clear owner and responsibility.
- No cross-module persistence access is permitted.
- All-in-One and optional Split Host are defined.

### P0.3 Security design
Deliverables:
- Authentication and canonical principal model.
- Authorization decision flow.
- Classification model.
- Egress control inventory.
- Threat model and security invariants.

Exit:
- Every protected path has an identified enforcement point.
- Unauthorized retrieval is tested before model-context construction.
- Tool and model egress are policy-controlled.

### P0.4 Runtime and retrieval evaluation plan
Deliverables:
- Model capability contract proposal.
- Runtime benchmark specification.
- Persian/English evaluation dataset plan.
- Retrieval evaluation metrics and test corpus.

Exit:
- Runtime selection is explicitly deferred until benchmark results.
- Evaluation workload represents the MVP, not synthetic toy prompts only.

### P0.5 Operational design
Deliverables:
- All-in-One deployment definition.
- Offline asset provisioning plan.
- Configuration and secret model.
- Backup/restore outline.
- Observability conventions.

Exit:
- Offline means are testable.
- No silent cloud fallback is allowed.
- Backup restore is included in release readiness.

### P0.6 Architecture fitness
Deliverables:
- Solution/project layout.
- Architecture test plan.
- CI build/test plan.
- ADR review.

Exit:
- Dependency rules can be enforced automatically.
- The team agrees on which projects are created for the first vertical slice.
- No empty-project scaffolding for all future modules.

## Phase 0 completion checklist

- [ ] Product vision approved.
- [ ] MVP scope approved.
- [ ] Architecture overview reviewed.
- [ ] Module boundaries reviewed.
- [ ] Security architecture reviewed.
- [ ] Threat model reviewed.
- [ ] Deployment model reviewed.
- [ ] Runtime benchmark plan approved.
- [ ] ADRs accepted or amended.
- [ ] MVP acceptance criteria testable.
- [ ] First vertical slice implementation plan approved.

## Recommended next phase

Phase 1 should create the repository and a buildable skeleton, then implement identity and organization context plus the first architecture tests. Do not begin with a large UI build.
