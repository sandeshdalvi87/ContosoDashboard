# Implementation Plan: Document Upload and Management

**Branch**: `main` | **Date**: 2026-12-15 | **Spec**: [spec.md](./spec.md)
**Feature directory**: `specs/001-document-upload-management`

## Summary

Add offline document upload, search, sharing, task and project integration, and audit reporting.
After upload, a queue-triggered Azure Function scans quarantined files asynchronously before
publication. Training uses local Functions, Azurite, SQLite, private local files, and a separately
installed ClamAV scanner; the Azure-hosted path uses private shared storage and a shared database.
Administrators manage teams and members.

## Technical Context

**Language/Version**: C# / .NET 10  
**Primary Dependencies**: ASP.NET Core Blazor Server, .NET isolated Azure Functions, Azure Queue
Storage SDK/trigger, Azurite locally, separately installed ClamAV  
**Storage**: Local SQLite, private filesystem and Azurite queues; cloud path: Azure SQL, private
Blob Storage and Azure Queue Storage  
**Testing**: New focused automated tests and repeatable browser/integration checks  
**Target Platform**: Windows ARM64; retain compatibility with supported .NET desktop hosts  
**Project Type**: Server-rendered, interactive web application  
**Performance Goals**: Transfer 25 MB to quarantine in 30 seconds; scanning and publication are
asynchronous and separately measured; list 500 documents and search within 2 seconds; preview
within 3 seconds under documented test conditions  
**Constraints**: Offline application use; fail-closed malware scans; mock authentication only;
existing database contents must not be silently discarded  
**Scale/Scope**: Initial acceptance at 500 documents; six categories; files up to 25 MB

## Constitution Check

**Before research: PASS, conditional on implementation checks.**

- **Training and offline**: Keep mock authentication and require a separately provisioned local
  scanner with locally available signatures, a local Functions host, and Azurite. Remove runtime
  reliance on external CDN assets. First-time provisioning is an explicit prerequisite.
- **Authorization**: Enforce document ownership, current project/team membership, explicit shares,
  and administrator-only team and report operations server-side. Department is not membership.
- **Layering**: Add interfaces for private file storage and scanner access; keep Blazor UI separate
  from services and persistence.
- **Verification**: Cover successful and failed operations, membership changes, input limits,
  data preservation, scanner failures, and target performance. No production-readiness claim.
- **Existing limitations**: Project managers are not automatically project members in the current
  model. Respect the spec's explicit read rule; project-manager deletion is a separate permission.

**After design: PASS, subject to validating scanner provisioning and database upgrade before
implementation acceptance.** The current application uses `EnsureCreated`; a non-destructive
transition to migrations is required, not an automatic database deletion. The Azure-hosted path
is optional and separate; training core workflows must remain offline.

## Project Structure

### Documentation

```text
specs/001-document-upload-management/
  spec.md
  plan.md
  research.md
  data-model.md
  contracts/document-management.md
  quickstart.md
  tasks.md                       # generated separately
```

### Source Code

```text
ContosoDashboard/
  Data/                          # EF mappings and migration
  Models/                        # document, team, share and audit entities
  Services/                      # authorization, documents, storage, scanning, teams
  Pages/                         # document, task, project and team-management views
  wwwroot/                       # locally served static UI assets, never documents
  Program.cs                     # dependency and database initialization
ContosoDashboard.ScanWorker/     # .NET isolated queue-triggered Azure Function
ContosoDashboard.Tests/          # new focused tests
```

**Structure Decision**: Extend existing application layers and introduce one test project. Create
an authenticated HTTP download/preview endpoint because files must not be served as static assets.

## Delivery Design

1. Establish a backed-up, verified SQLite baseline and additive migration for existing and new
   installations. Fail visibly on incompatible schema; never replace the user's database.
2. Add private quarantine storage, durable scan-job/outbox state and a queue producer. The
   queue-triggered Function uses a local ClamAV adapter to scan and publish only clean versions.
   The UI reports pending, scanning and terminal status; replacements retain the prior clean file.
3. Implement centralized resource authorization, user/team shares, administrator-managed
   membership, audit records, filtering, preview and download endpoints.
4. Add task details and document attachment UI, project views, dashboard counts, notifications,
   administrator reports, and offline static assets.
5. Run the Functions host and Azurite locally; verify ARM64 compatibility, startup and end-to-end
   retries offline. Design and validate the separate hosted path against private Azure Blob Storage
   and Azure SQL; do not assume two hosts share a local filesystem or SQLite file.
6. Validate complete user journeys and specified performance targets.

## Background Scan Lifecycle

1. Check scanner readiness at admission. Stream and validate each file into private quarantine;
   atomically persist a scan job and an outbox entry with the document/version reference. Return
   a pending status, not an availability or scan-success response.
2. An outbox dispatcher publishes only an opaque job identifier to Queue Storage; on local
   training use Azurite. A .NET isolated worker Function receives the queue trigger, claims the
   job using a database lease/version check, and scans the exact staged object.
3. On an explicit clean verdict, publish that exact version and commit the available state.
   Unsafe files are rejected and cleaned; transient failures are retried with bounded backoff.
   A terminal or poison-queue job is marked failed, reported to its owner and logged; explicit
   authorized retry or cleanup is required.
4. Treat queue delivery as at least once: duplicate or stale messages must be no-ops after a
   terminal state; atomically guard document/version transitions and do not resurrect deleted
   or superseded files. Reconcile lost queue messages, expired leases and partially completed
   filesystem/database operations after restart.
5. Locally the web app, worker, scanner, private filesystem and SQLite share a single host.
   In Azure, web and Function hosts access private Blob Storage and Azure SQL through appropriate
   service identities and least-privilege permissions. Run a separately provisioned scanner
   reachable only by the worker; verify the selected hosting model supports this topology before
   deployment. Queue payloads never contain document bytes, user data or filesystem paths.

See [research.md](./research.md), [data-model.md](./data-model.md),
[contracts](./contracts/document-management.md), and [quickstart.md](./quickstart.md).

**Spec Kit compatibility**: The repository's older PowerShell feature-path helper ignores
`.specify/feature.json`. Until that helper is updated, set
`$env:SPECIFY_FEATURE = '001-document-upload-management'` in the same PowerShell process when
running feature-specific scripts. The actual Git branch remains `main`.

## Complexity Tracking

| Addition | Why needed | Simpler alternative rejected because |
|----------|------------|--------------------------------------|
| Local scanner adapter | Mandatory malware scanning while offline | A mock or success-shaped fallback bypasses scanning |
| Function, queue and outbox | Requested asynchronous scanning with recoverable delivery | Inline scans block uploads; a queue without durable dispatch can lose jobs |
| Managed team membership | Explicit user decision and dynamic share access | Editable department fields would confer unsafe access |
| Migration baseline | Preserve an existing SQLite database | `EnsureCreated` does not update an existing schema |
