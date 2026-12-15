---
description: "Dependency-ordered implementation tasks for document upload and management"
---

# Tasks: Document Upload and Management

**Input**: `specs/001-document-upload-management/plan.md`, `spec.md`, `research.md`, `data-model.md`, `contracts/document-management.md`, and `quickstart.md`
**Tests**: FR-031 explicitly requires repeatable verification; write the story tests before implementation and verify they fail for the intended reason.
**Paths**: Relative to the repository root. `[P]` marks tasks that can run concurrently once their stated prerequisites are complete and do not edit the same files.

## Phase 1: Setup

- [X] T001 Create the .NET 10 isolated Functions project and queue-trigger dependencies in `ContosoDashboard.ScanWorker/ContosoDashboard.ScanWorker.csproj`, with a project reference to the application assembly for shared services.
- [X] T002 [P] Create the .NET 10 test project and application/worker references in `ContosoDashboard.Tests/ContosoDashboard.Tests.csproj`, including integration and EF provider test dependencies.
- [X] T003 [P] Configure offline local Functions and Azurite queue settings, retry limits, and example non-secret configuration in `ContosoDashboard.ScanWorker/host.json` and `ContosoDashboard.ScanWorker/local.settings.example.json`.
- [X] T004 [P] Document separately provisioned ClamAV signatures, Functions runtime, Azurite, Windows ARM64 compatibility checks, private storage and offline prerequisites in `specs/001-document-upload-management/quickstart.md`.

## Phase 2: Foundational — blocks all stories

**Purpose**: Establish durable shared state, non-destructive schema evolution, authorization and replaceable infrastructure.

- [X] T005 Implement document persistence types in `ContosoDashboard/Models/Document.cs` and `ContosoDashboard/Models/DocumentTag.cs`, enforcing the canonical definitions in `data-model.md`: `Document.DocumentId`, `Document.OwnerId`, `Document.ProjectId`, `Document.Title`, `Document.Description`, `Document.Category`, `Document.OriginalFileName`, `Document.ContentType`, `Document.FileSize`, `Document.StorageKey`, `Document.CreatedAt`, `Document.UpdatedAt`, `Document.State`, `DocumentTag.DocumentId`, and `DocumentTag.Tag`; represent current and pending versions separately.
- [X] T006 [P] Implement team, membership and share entities in `ContosoDashboard/Models/Team.cs`, `ContosoDashboard/Models/TeamMember.cs`, and `ContosoDashboard/Models/DocumentShare.cs`, applying `data-model.md` definitions for `Team.TeamId`, `Team.Name`, `TeamMember.TeamId`, `TeamMember.UserId`, `DocumentShare.Document`, `DocumentShare.User`, `DocumentShare.Team`, `DocumentShare.Sharer`, and `DocumentShare.CreatedAt`, including exclusive recipient and uniqueness rules.
- [X] T007 [P] Implement task-link and durable audit entities in `ContosoDashboard/Models/TaskDocument.cs` and `ContosoDashboard/Models/DocumentActivity.cs`, applying `data-model.md` definitions for `TaskDocument.TaskId`, `TaskDocument.DocumentId`, `DocumentActivity.Actor`, `DocumentActivity.DocumentIdentifier`, `DocumentActivity.Action`, `DocumentActivity.Time`, and `DocumentActivity.Outcome`; retain audit identity after deletion without retaining bytes.
- [X] T008 [P] Implement durable scan and outbox entities in `ContosoDashboard/Models/ScanJob.cs` and `ContosoDashboard/Models/OutboxMessage.cs`, applying `data-model.md` definitions for `ScanJob.Id`, `ScanJob.DocumentId`, `ScanJob.CandidateVersionId`, `ScanJob.QuarantineKey`, `ScanJob.State`, `ScanJob.AttemptCount`, `ScanJob.LeaseExpiry`, `ScanJob.Timestamps`, `OutboxMessage.Id`, `OutboxMessage.ScanJobId`, `OutboxMessage.DispatchState`, and `OutboxMessage.Timestamps`; persist an opaque external job token plus reconciliation and cleanup state.
- [X] T009 Map the entities, relationships, uniqueness rules and query indexes from T005–T008 in `ContosoDashboard/Data/ApplicationDbContext.cs`; use provider-compatible concurrency checks and preserve existing mappings.
- [X] T010 Create a checked baseline and additive document migration in `ContosoDashboard/Data/Migrations/`; implement backup, exact existing-schema validation and safe baseline of matching `EnsureCreated` databases in `ContosoDashboard/Data/DatabaseInitializer.cs`, and use it in `ContosoDashboard/Program.cs` without deleting existing data.
- [X] T011 [P] Add migration verification in `ContosoDashboard.Tests/Data/DatabaseMigrationTests.cs` for a fresh database, preserved existing users/projects/tasks, backup, and visible rejection of incompatible schemas.
- [X] T012 Define private versioned storage, queue dispatch and scanner interfaces and typed outcomes in `ContosoDashboard/Services/IDocumentStorage.cs`, `ContosoDashboard/Services/IScanQueue.cs`, and `ContosoDashboard/Services/IMalwareScanner.cs`; isolate local and cloud implementations.
- [X] T013 Implement private GUID-keyed local quarantine and published storage with idempotent cleanup and no web-root exposure in `ContosoDashboard/Services/LocalDocumentStorage.cs`.
- [X] T014 Implement server-side claims-based document authorization in `ContosoDashboard/Services/DocumentAuthorizationService.cs`: current owner, project membership, direct share or current team membership for reads; owner-only management; separately authorize project-manager deletion and administrator operations without administrator content bypass.
- [X] T015 [P] Implement durable activity recording without sensitive bytes or private paths in `ContosoDashboard/Services/DocumentActivityService.cs`, including denied preview/download attempts and deletion-safe identifiers.
- [X] T016 Add local dependency injection and settings for SQLite, storage, queue and scanner in `ContosoDashboard/Program.cs` and `ContosoDashboard/appsettings.json`; keep training authentication explicit and secrets out of configuration.

**Checkpoint**: Fresh and verified existing databases can migrate without data loss; shared interfaces and authorization are available.

## Phase 3: User Story 1 — Upload and Securely Store a Document (P1, MVP)

**Goal**: Accept valid files into quarantine and expose them only after a clean asynchronous scan.
**Independent test**: Sign in, upload a supported file, observe pending/scanning, and download it only after a clean verdict; invalid files or scanner outages fail closed.

### Tests

- [X] T017 [P] [US1] Add upload/endpoint contract tests in `ContosoDashboard.Tests/Documents/UploadContractTests.cs` for multiple files, metadata, size/type/content validation, safe filenames, readiness, authorized polling/download, unavailable scanner, and pending or failed content denial.
- [X] T018 [P] [US1] Add queue and scanner integration tests in `ContosoDashboard.Tests/Scanning/ScanLifecycleTests.cs` for ClamAV verdicts and malformed/timeout/signature errors, duplicate deliveries, lease expiry, outbox replay, transient retries, poison handling, stale jobs, interrupted publication and cleanup.
- [ ] T019 [P] [US1] Add offline end-to-end verification in `ContosoDashboard.Tests/Documents/OfflineUploadTests.cs` using local Functions, Azurite, SQLite, private storage and a provisioned scanner, including failure and restart recovery.

### Implementation

- [X] T020 [P] [US1] Implement format-aware validation of allowed extensions, declared MIME and actual contents with bounded streaming and metadata validation in `ContosoDashboard/Services/DocumentValidationService.cs`, using the corresponding `Document` and `DocumentTag` definitions in `specs/001-document-upload-management/data-model.md`.
- [X] T021 [P] [US1] Implement the loopback-only ClamAV `INSTREAM` adapter with explicit Clean/Unsafe/Error results, timeouts, scan limits and tested signature freshness/readiness policy in `ContosoDashboard/Services/ClamAvScanner.cs`.
- [X] T022 [US1] Implement upload admission and per-file bounded quarantine staging in `ContosoDashboard/Services/DocumentUploadService.cs`: check scanner readiness, validate before acceptance, transactionally save the candidate, scan job and outbox entry, return pending status, and record recoverable cleanup on partial failures.
- [X] T023 [P] [US1] Implement the Azure Queue Storage producer and durable outbox dispatcher in `ContosoDashboard/Services/StorageQueueScanQueue.cs` and `ContosoDashboard/Services/ScanOutboxDispatcher.cs`, sending only opaque job IDs and replaying undispatched messages.
- [X] T024 [US1] Implement lease-based scan processing and compare-and-set publication in `ContosoDashboard/Services/ScanJobProcessor.cs`, rechecking exact candidate and document state before publication, preserving idempotency, and handling unsafe verdicts and bounded transient retry.
- [X] T025 [US1] Implement the isolated queue-triggered Function and poison-queue handler in `ContosoDashboard.ScanWorker/Program.cs` and `ContosoDashboard.ScanWorker/ScanDocumentFunction.cs`; configure worker DI, bounded retries and auditable terminal failure with owner notification.
- [X] T026 [US1] Implement periodic and startup reconciliation of lost or undispatched messages, expired leases, interrupted publication and failed storage cleanup in `ContosoDashboard/Services/ScanReconciliationService.cs` and register it in `ContosoDashboard/Program.cs` and `ContosoDashboard.ScanWorker/Program.cs`.
- [X] T027 [US1] Implement owner-authorized scan-status polling plus reauthorized download and PDF/image preview endpoints in `ContosoDashboard/Program.cs` and `ContosoDashboard/Services/DocumentContentService.cs`, with safe content disposition, MIME sniffing protection, indistinguishable unauthorized/missing responses and access auditing.
- [X] T028 [US1] Build multi-file upload, per-file progress, pending/scanning/result feedback and authorized download in `ContosoDashboard/Pages/Documents.razor`; integrate notification and document navigation in `ContosoDashboard/Shared/NavMenu.razor`.
- [X] T029 [US1] Record upload and project-member notifications only for currently authorized recipients in `ContosoDashboard/Services/DocumentUploadService.cs` and `ContosoDashboard/Services/NotificationService.cs`; deliver terminal scan failures visibly to the owner.

**Checkpoint**: A clean scan is the only route to publication; an unavailable scanner never yields success.

## Phase 4: User Story 2 — Find and Organize Documents (P1)

**Goal**: Search, filter, sort and preview only documents the caller can currently access.
**Independent test**: Seed documents across users, projects, categories, tags and shares; verify list, search and preview return only authorized matches.

### Tests

- [X] T030 [P] [US2] Add list, search and content-access tests in `ContosoDashboard.Tests/Documents/DocumentSearchTests.cs` for every filter/sort, case-insensitive tags, project and uploader search, membership revocation, personal privacy and administrator non-bypass.
- [X] T031 [P] [US2] Add preview/download contract tests in `ContosoDashboard.Tests/Documents/DocumentContentTests.cs` for PDF/image preview, safe headers, denied-attempt audit, static URL denial and reauthorization on each request.

### Implementation

- [X] T032 [US2] Implement authorization-filtered My Documents, project and shared queries, title/date/category/size sorting, category/project/date filters and title/description/tag/uploader/project search in `ContosoDashboard/Services/DocumentQueryService.cs`; expose owner-only pending metadata without revealing other users' candidates.
- [X] T033 [US2] Implement document list, search, filters, sorting, project details and PDF/image preview in `ContosoDashboard/Pages/Documents.razor` and `ContosoDashboard/Pages/ProjectDetails.razor`, using the authorized content endpoints.
- [X] T034 [P] [US2] Add local document list and preview styling in `ContosoDashboard/wwwroot/css/site.css` without loading uploaded files as static assets.

**Checkpoint**: Search and preview honor current authorization even for previously shared or project-linked documents.

## Phase 5: User Story 3 — Manage and Share an Owned Document (P2)

**Goal**: Manage metadata, scan replacements, share, administer teams and permanently delete documents.
**Independent test**: Upload a document, edit and replace it, share with a user/team, verify current membership and notification, then confirm deletion and physical cleanup.

### Tests

- [X] T035 [P] [US3] Add metadata, replacement, deletion and recovery tests in `ContosoDashboard.Tests/Documents/DocumentManagementTests.cs`, including failed replacement preserving the previous version, stale scan races, deletion confirmation and retryable byte-removal failures.
- [X] T036 [P] [US3] Add sharing, membership and authorization tests in `ContosoDashboard.Tests/Documents/DocumentSharingTests.cs`, including current-member revocation, unique recipients, notifications, administrator-only team mutations and project-manager delete without implicit read.

### Implementation

- [X] T037 [US3] Implement owner-only metadata/tag changes and replacement admission in `ContosoDashboard/Services/DocumentManagementService.cs`, using the canonical `Document.Title`, `Document.Description`, `Document.Category`, `DocumentTag.Tag` and file metadata definitions in `specs/001-document-upload-management/data-model.md`; retain the old available version until the exact candidate is clean.
- [X] T038 [US3] Implement confirmed owner/project-manager deletion with immediate denial, durable cleanup retries and deletion audit in `ContosoDashboard/Services/DocumentDeletionService.cs`; prevent in-flight workers from restoring deleted content.
- [X] T039 [P] [US3] Implement administrator-only team creation, edits and membership changes with current-membership checks in `ContosoDashboard/Services/TeamManagementService.cs` and `ContosoDashboard/Pages/TeamManagement.razor`.
- [X] T040 [US3] Implement owner-only direct/team sharing, revocation, recipient notification and Shared with Me queries in `ContosoDashboard/Services/DocumentSharingService.cs`, using current membership and the uniqueness rules in `specs/001-document-upload-management/data-model.md`.
- [X] T041 [US3] Add metadata editing, replacement status, share/revoke controls, shared list and deletion confirmation in `ContosoDashboard/Pages/Documents.razor`; never expose owner-only actions as authorization substitutes.

**Checkpoint**: Failed or stale replacements preserve the previous clean file; deletion permanently removes bytes with observable recovery.

## Phase 6: User Story 4 — Attach Documents to Work (P2)

**Goal**: Link existing or newly uploaded documents to a task's project without silently expanding access.
**Independent test**: On an authorized project task upload and attach files; verify owner-confirmed personal association, rejection of cross-project links and blocking of tasks without a project.

### Tests

- [X] T042 [P] [US4] Add task association tests in `ContosoDashboard.Tests/Documents/TaskDocumentTests.cs` for upload and attachment, missing project, cross-project rejection, personal owner confirmation/cancellation, non-owner denial, duplicate links and authorization/membership changes at commit.

### Implementation

- [X] T043 [US4] Implement project-consistent task document queries and atomic association in `ContosoDashboard/Services/TaskDocumentService.cs`, enforcing `TaskDocument.TaskId` and `TaskDocument.DocumentId` as defined in `specs/001-document-upload-management/data-model.md` and rechecking task/document permissions at commit.
- [X] T044 [US4] Integrate task-context upload, existing-document selection, project-access warning and owner-only confirmation in `ContosoDashboard/Pages/Tasks.razor`, using `ContosoDashboard/Services/DocumentUploadService.cs` and `ContosoDashboard/Services/TaskDocumentService.cs`; clearly block tasks without projects.

**Checkpoint**: A canceled, unauthorized or cross-project association cannot change a document's access.

## Phase 7: User Story 5 — Review Recent Documents and Activity (P3)

**Goal**: Show relevant recent documents and counts, and administrator-only aggregate audit reports.
**Independent test**: Seed activity, verify the user's five latest documents and count, then verify reports for an administrator and denial to other roles.

### Tests

- [ ] T045 [P] [US5] Add dashboard and reporting tests in `ContosoDashboard.Tests/Documents/DocumentReportingTests.cs` for user-scoped recent items/counts, upload types, active uploaders, access patterns, retained deletion audit and non-admin denial.

### Implementation

- [ ] T046 [P] [US5] Implement user-scoped document count and five latest documents in `ContosoDashboard/Services/DashboardService.cs` and display them in `ContosoDashboard/Pages/Index.razor`.
- [ ] T047 [P] [US5] Implement server-authorized aggregate activity reports in `ContosoDashboard/Services/DocumentReportService.cs` and `ContosoDashboard/Pages/DocumentReports.razor`; report access must not grant document-content access.

**Checkpoint**: Dashboard visibility remains user-scoped and reports remain administrator-only.

## Phase 8: Polish & Cross-Cutting Concerns

- [ ] T048 [P] Implement Azure SQL, private Blob Storage and managed-identity queue configuration shared by both hosts in `ContosoDashboard/Services/AzureDocumentStorage.cs`, `ContosoDashboard/Data/DatabaseProviderOptions.cs`, and `ContosoDashboard.ScanWorker/Program.cs`; support a privately reachable provisioned scanner via `ContosoDashboard/Services/IMalwareScanner.cs`, use least privilege and never use local SQLite/filesystem as cross-host state.
- [ ] T049 [P] Document and validate the optional Azure deployment topology, private scanner reachability, selected Function hosting plan, queue identity/RBAC, Azure SQL/Blob connectivity and isolation in `specs/001-document-upload-management/quickstart.md`; do not present training authentication as production-ready.
- [ ] T050 Replace runtime CDN references with locally served UI assets in `ContosoDashboard/Pages/_Host.cshtml` and `ContosoDashboard/wwwroot/`; verify all core pages work after disconnecting the network.
- [ ] T051 Add repeatable local and optional isolated-Azure end-to-end recovery checks in `ContosoDashboard.Tests/Scanning/HostedTopologyTests.cs`, covering shared state, least-privilege access, scanner connectivity and queue-trigger processing in each topology.
- [ ] T052 Measure quarantine transfer, 500-document list, authorized search and preview against the targets in `specs/001-document-upload-management/spec.md`; record hardware, fixtures, conditions and results in `specs/001-document-upload-management/quickstart.md`.
- [ ] T053 Run the build, focused automated tests, migration checks and all offline and optional Azure scenarios from `specs/001-document-upload-management/quickstart.md`; record results and any environment blockers in that file without resetting existing data.

## Dependencies & Execution Order

```text
Setup T001–T004
  -> Foundation T005–T016 (T005–T008 -> T009 -> T010; T012 -> T013/T016)
      -> US1 T017–T029 -> US2 T030–T034
                         -> US3 T035–T041
                         -> US4 T042–T044
                         -> US5 T045–T047
      -> Polish T048–T053 after required stories; T051 requires T048 and T049
```

- US1 is the MVP. T022 requires T020 and T021; T024 requires T022 and T023; T025 requires T024; T026 follows T023–T025; T027 requires T014 and T024; T028 follows T022 and T027.
- US2 needs US1's document lifecycle and content endpoint; its tests can use seeded shares and memberships before US3 exists. US3 and US4 build on US1; US4's tests can use seeded task/project data without US3. US5 uses the foundational audit service and can be verified with seeded US1/US3 activity.
- US2, US3, US4 and US5 can begin after US1, but coordinate edits to shared files: T033 before T041 for `Documents.razor`; T044 follows T029 for `DocumentUploadService.cs`. Avoid concurrently editing `Program.cs` or `quickstart.md`; order T048 before T051 and T049 before T052–T053.
- Test tasks are written first in each story; implementations follow the prerequisites above. T010 follows T009; T011 can be authored in parallel but its execution requires T010. T016 follows T012–T015 where registrations depend on those services.

## Parallel Examples

- **US1**: Author T017, T018 and T019 concurrently; after foundation, T020 and T021 can proceed independently, then T022; T023 can proceed independently before T024.
- **US2**: Author T030 and T031 concurrently; T034 can proceed independently of T032 and T033.
- **US3**: Author T035 and T036 concurrently; implement T039 separately while T037 or T038 proceeds.
- **US4**: T042 may be authored while T043's prerequisites are being prepared; do not begin T044 until T043 and the US1 upload service are ready.
- **US5**: T046 and T047 can be implemented concurrently after the shared foundation and relevant US1 activity exist.

## Implementation Strategy

1. Complete setup and foundation, including safe migration of existing databases.
2. Deliver US1 as the MVP and verify the full local queue-triggered, fail-closed scan path before demo.
3. Add US2, US3 and US4 in priority order or in parallel with the file coordination above; validate each using independent fixtures.
4. Add US5, then finish offline hardening, optional hosted-Azure adapters and topology verification, recovery and performance checks.
5. Keep Azure deployment optional and do not assume separately hosted processes share local disk or SQLite.
