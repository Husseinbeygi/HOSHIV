# ADR-0002: Local Identity and OIDC

- Status: Accepted
- Date: 2026-11-29

## Context
The platform must be approachable for developers and small installations while supporting enterprise identity federation.

## Decision
Support both Local Identity and external OIDC authentication. Both resolve to a canonical internal principal. The platform acts as an OIDC Relying Party, not an Identity Provider. Authorization is performed by the platform's Governance module, not by blindly trusting external role claims.

## Consequences
- Local deployments can start without an external identity system.
- Enterprises can federate authentication.
- Claim mapping and issuer configuration become security-sensitive administration.
- SAML, SCIM, LDAP synchronization, and IdP functionality are deferred.
