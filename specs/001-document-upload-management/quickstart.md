# Quickstart Validation: Document Management

This is a validation guide for the planned feature; these capabilities are not yet implemented.

## Prerequisites

- .NET 10 SDK and Windows ARM64 (or another supported local development environment).
- A separately installed local ClamAV daemon and signature database, configured for loopback-only
  access and an `INSTREAM` size limit greater than 25 MiB. Provision signatures in advance for
  offline use. Confirm readiness and the chosen signature-health policy before testing.
- Azure Functions Core Tools v4 and Azurite, provisioned before disconnecting. Verify their
  availability and compatibility on the actual Windows ARM64 setup. The web app, worker, SQLite
  and private quarantine directory run on the same local host. Start Azurite's queue endpoint
  before starting the Functions host; the worker's local settings use
  `AzureWebJobsStorage=UseDevelopmentStorage=true` and `FUNCTIONS_WORKER_RUNTIME=dotnet-isolated`.
  Copy `ContosoDashboard.ScanWorker/local.settings.example.json` to `local.settings.json` only
  for local use, and never commit local settings or secrets.
- Back up any existing SQLite database and private document directory. Never reset a database
  containing data you want to keep.

## Build and setup

From the repository root, after implementation:

```powershell
dotnet build .\ContosoDashboard\ContosoDashboard.csproj
dotnet build .\ContosoDashboard.ScanWorker\ContosoDashboard.ScanWorker.csproj
dotnet test .\ContosoDashboard.Tests\ContosoDashboard.Tests.csproj
dotnet run --project .\ContosoDashboard\ContosoDashboard.csproj
```

Start Azurite's queue service and the local Functions host separately; for example, run
`azurite --queue --location <private-local-data-directory>` and
`func host start --script-root .\ContosoDashboard.ScanWorker`. Confirm the host, queue and scanner
are ready before uploading. The example worker configuration sets a dequeue limit of five and a
30-second visibility timeout; verify that terminal failure and retry handling are observable.
Do not point local training at a live Azure account.

Validate a fresh database and an existing `EnsureCreated` database containing user, task, and
project records. Confirm migration preserves those records and rejects an incompatible schema
without deleting it.

## Verification scenarios

1. Sign in with a sample account; upload a valid file, observe Pending/Scanning, and verify it
   cannot be downloaded or previewed until clean. Then verify metadata, download, and PDF/image
   preview. Reject unsupported and over-25-MiB files.
2. Stop the scanner or use a safe antivirus test fixture. Verify blocked uploads and replacements,
   clear errors, no published file, and preservation of the old file after failed replacement.
3. Verify personal privacy, explicit user sharing, live team/project membership changes, and
   denial through list, search, preview, and direct download. Confirm only administrators manage
   teams and receive aggregate activity reports.
4. Attach documents to a task in the same project. Confirm owner approval is required to expose a
   personal document; reject cross-project attachments and tasks without a project.
5. Test confirmed deletion, audit records, notifications, and recovery after interrupted
   filesystem operations. Verify uploaded files are unavailable as static URLs.
6. With network access disabled after provisioning, repeat core workflows and verify UI assets load.
   Record hardware, sample files, and timings for the 25-MiB upload, 500-document list, search,
   and preview targets in the specification.
7. Interrupt queue dispatch, worker processing, scanning and publication; verify outbox replay,
   retries, poison handling, duplicate delivery, stale replacements and cleanup do not lose jobs
   or expose unscanned bytes. Verify pending replacements preserve the previous clean file.
8. For the optional Azure-hosted path, verify private blob and database access from both hosts,
   managed-identity permissions and scanner connectivity in an isolated test environment; local
   SQLite and local paths must not be used as shared cloud state.
