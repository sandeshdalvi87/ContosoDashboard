# Document Management Contracts

These are behavioral contracts for implementation, not existing endpoints.

## Access and management

- Authenticated user identity is derived from server claims, not request-supplied user IDs.
- List, search, preview, and download return only documents the caller owns, is explicitly shared
  with, can access through a current team share, or can access as a current project member.
  Administrator status alone is not a content-access bypass.
- Only owners edit metadata, replace files, and share. Owners and the relevant project manager
  may delete after confirmation. Only administrators manage teams and view activity reports.
- Revoking a share or removing team/project membership immediately affects subsequent requests.
  Unauthorized and missing resources must not disclose protected metadata or storage paths.

## Upload and replacement

- Accept supported PDF, Word, Excel, PowerPoint, text, JPEG and PNG files up to 25 MiB each;
  validate both declared type and actual content using format-appropriate checks.
- Stream into private temporary storage with a server-generated name and bounded size. Obtain a
  clean local-scanner verdict before making the document generally visible or allowing download;
  its owner may see private pending status and metadata. Reject unsafe,
  unknown, timed-out, and unavailable scanner results with a visible error; never log file bytes.
- Return per-file upload and asynchronous scan status, not a clean verdict at enqueue time. A
  pending or failed candidate is inaccessible for preview/download. Failed upload leaves no
  available document or orphaned bytes; failed replacement preserves the previous available file
  and metadata. Persist and reconcile cleanup state for failures or process interruption.

## Task association

- Upload/attach requires an authorized task with a project. A document already in another project
  is rejected. Associating a personal document requires its owner's explicit confirmation after
  being told project members will gain access; cancellation leaves access unchanged.
- Recheck authorization and project membership at commit to avoid stale confirmation races.

## Download and preview

- Provide authenticated HTTP GET endpoints for document download and PDF/image preview.
  Reauthorize on every request before opening bytes. Set validated content type and safe
  `Content-Disposition`; prevent MIME sniffing and avoid exposing private filesystem paths.
- Record access and denied attempts. Never make uploaded content available through static files.

## Scanner adapter

- Input: bounded file stream; output: explicit Clean, Unsafe, or Error/Unavailable result.
  Only Clean permits publication. Enforce a timeout and reject unexpected/malformed replies.
- For the ClamAV adapter, connect only to the configured local daemon, use `INSTREAM`, and provide
  a readiness check covering scanner and signature availability. A disconnected daemon, scan
  limit failure, signature failure, or timeout must be surfaced, not treated as clean.

## Queue and worker

- Persist candidate/job and outbox entry transactionally before dispatch. Publish a message
  containing only the opaque job ID. Use an Azure Storage queue trigger; Azurite supplies the
  queue in offline training. Status polling must authorize the owner and reveal no private paths.
- Claim work atomically with a lease; recheck candidate identity and job/document state before
  publishing. Repeated or stale messages cannot publish twice, overwrite a newer candidate, or
  restore a deleted document.
- Retry transient failures with bounded delay and attempts; process poison messages into a
  terminal failed state, notify the owner and retain auditable diagnostics. Reconcile undispatched
  outbox entries, expired leases and interrupted cleanup. A missing scanner never produces Clean.
- The hosted Azure path uses private shared blob storage and Azure SQL for cross-host data access,
  with least-privilege managed identities and an independently provisioned scanner. A queue
  message is not a storage credential and must not expose file content or personal information.

## Administration and notifications

- Team create/update and membership add/remove require the Administrator role and enforce unique
  membership. Share and project-upload notifications target currently authorized recipients.
- Audit reports expose aggregate upload types, uploaders and access patterns to administrators;
  report access does not imply access to document contents.
