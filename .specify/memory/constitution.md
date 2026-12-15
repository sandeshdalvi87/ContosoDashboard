<!--
Sync Impact Report
- Version change: [unversioned] → 1.0.0
- Modified principles: none
- Added sections: I. Training-First Scope; II. Offline-First and Cloud-Migration Ready;
  III. Defense-in-Depth Authorization; IV. Layered, Testable Architecture;
  V. Measured User Experience and Operability; Technical Standards;
  Development Workflow
- Removed sections: none
- Follow-up TODOs: TODO(RATIFICATION_DATE): record the original adoption date.
-->

# ContosoDashboard Constitution

## Core Principles

### I. Training-First Scope

All implementation and documentation MUST preserve ContosoDashboard as a clearly labeled,
self-contained training application. Local mock authentication, seed data, and simplified
offline dependencies are intentional. Production claims MUST be limited to migration guidance;
mock credentials and training-only authentication MUST NOT be represented as production-ready.
This keeps exercises reproducible and prevents students from confusing educational shortcuts
with security or operational practices.

### II. Offline-First and Cloud-Migration Ready

Core features MUST work without internet access or external cloud services. SQLite, local
filesystem storage, and other local adapters MUST remain usable by default. Infrastructure
dependencies MUST be behind interfaces and dependency injection so alternate implementations,
such as Azure SQL or Azure Blob Storage, can replace local implementations without changing
business workflows or presentation code.

### III. Defense-in-Depth Authorization

Protected pages and service operations MUST enforce authorization at the appropriate boundaries.
Role policies MUST use the existing hierarchy; resource access MUST additionally verify ownership,
project membership, or management relationships. Uploaded or shared resources MUST never become
accessible merely by knowing an identifier. The system MUST treat the mock identity provider as
training-only and MUST NOT weaken authorization checks on the assumption that the user identity is
trusted.

### IV. Layered, Testable Architecture

Changes MUST maintain separation among Blazor/Razor presentation, application services, domain
models, and EF Core data access. Service interfaces and dependency injection MUST be used for
cross-service behavior and replaceable infrastructure. State mutations MUST be asynchronous,
deterministic where practical, and validated before persistence. EF Core changes MUST use explicit
relationships and indexes for known query and access patterns.

### V. Measured User Experience and Operability

Interfaces MUST provide clear success, error, loading, and authorization feedback. Common actions
MUST be simple and responsive, and feature work MUST preserve documented performance targets when
applicable. Changes MUST include diagnostic context for failures and MUST avoid silent partial
operations. Automated or repeatable verification MUST be preferred for security boundaries,
authorization decisions, data integrity, and user-visible workflows.

## Technical Standards

- Use ASP.NET Core 10.0, Blazor Server, Razor Pages, EF Core, and SQLite for the training stack.
- Keep nullable reference types enabled and handle missing or unauthorized records explicitly.
- Store user-facing configuration in `appsettings.json` or environment configuration rather than
  source literals where runtime variation is required.
- Add database indexes only for established query or authorization access patterns.
- Files and secrets MUST be kept outside web-accessible locations; user-supplied names MUST NOT
  determine storage paths.
- Use GUID-based unique storage names for local file features, integer keys for database entities,
  and interface abstractions for replaceable storage implementations.
- Preserve compatibility with offline execution and explicit mock authentication behavior unless
  a constitution amendment changes the training scope.

## Development Workflow

- Feature specifications MUST state affected users, authorization rules, offline behavior,
  performance expectations, and test or verification strategy before implementation.
- Plans MUST begin with the simplest architecture that satisfies the specification and MUST
  justify any cross-cutting or new infrastructure dependency.
- Implementation SHOULD add tests or repeatable checks covering access control, data integrity,
  and the primary happy and failure paths.
- Pull requests and reviews MUST verify that the change preserves the constitution, does not
  introduce production-only assumptions, and reports deviations in the specification or plan.
- Complexity MUST be justified by a requirement or measurable constraint; speculative abstractions
  and major rewrites MUST NOT be added solely for future possibilities.

## Governance

The constitution supersedes informal practices for this repository. Amendments require a written
proposal describing the changed principle or standard, a semantic-version rationale, a migration
or rollout plan when existing work is affected, and review by the repository maintainer.

Semantic versions MUST follow MAJOR.MINOR.PATCH:

- MAJOR for incompatible removal or redefinition of governance or core principles.
- MINOR for a new principle or section or materially expanded guidance.
- PATCH for clarification, wording, typo, or non-semantic refinement.

The ratification date is recorded only after an authoritative adoption date is confirmed.
Every amendment MUST update the version and `Last Amended` date, and compliance reviews MUST
inspect specifications, plans, implementation changes, tests, and operational assumptions against
this constitution.

**Version**: 1.0.0 | **Ratified**: TODO(RATIFICATION_DATE): original adoption date unknown | **Last Amended**: 2026-12-15
