# Data Model: Document Upload and Management

All new primary keys are integers. Times are UTC. Required fields are non-null unless noted.
Lengths below are validation and persistence limits for this feature.

## Document

| Field | Constraints |
|-------|-------------|
| DocumentId | Integer primary key |
| OwnerId | Required existing User; immutable |
| ProjectId | Nullable existing Project; a document belongs to at most one project |
| Title | Required, 1–255 characters after trimming |
| Description | Optional, at most 2,000 characters |
| Category | Required text: Project Documents, Team Resources, Personal Files, Reports, Presentations, or Other |
| OriginalFileName | Required display name, 1–255 characters; never a storage path |
| ContentType | Required validated MIME type, at most 255 characters |
| FileSize | Integer bytes, 1 through 26,214,400 inclusive |
| StorageKey | Required unique server-generated opaque key; not user supplied |
| CreatedAt, UpdatedAt | Required UTC timestamps |
| State | PendingScan, Scanning, Available, Rejected, ScanFailed, or Deleting; only Available can be viewed/downloaded |

Use indexes for owner/date, project, category/date, and unique storage key. New uploads require a
valid type, size, title, and category; file replacement changes file-derived metadata only after a
successful scan and publication.

For replacements, maintain the currently available document version separately from its pending
candidate; only a clean scan of that exact candidate may atomically switch the current version.
An unsafe or failed candidate does not change the current file or metadata.

## DocumentTag

DocumentId plus normalized tag form a unique pair. Tag is required, 1–100 characters. Search uses
case-insensitive matching consistent with SQLite behavior and is always authorization-filtered.

## Team and TeamMember

Team has integer TeamId and required unique name (1–100 characters). TeamMember links one existing
Team and User; `(TeamId, UserId)` is unique. Only administrators can create or change teams and
membership. Removing membership immediately removes access granted solely through that team.

## DocumentShare

Each share links a document to exactly one existing user or team, with sharer and UTC creation
time. Enforce unique document/user and document/team pairs separately. Only the owner may share.
Team access is evaluated using current membership, not a copied membership snapshot.

## TaskDocument

Links an existing TaskItem and Document; `(TaskId, DocumentId)` is unique. Both must refer to the
same project. A task without a project cannot have documents attached. A personal document may
be associated with a task's project only after its owner confirms expanded access. A document
already associated with a different project cannot be attached.

## DocumentActivity

Store actor, document identifier, action, UTC time, and outcome; include upload, download, delete,
share, and denied preview/download attempts. Preserve audit records after document deletion using
an immutable identifier and appropriate nullable relationship or snapshot; do not retain file bytes.
Only administrators can access aggregate reports.

## ScanJob and OutboxMessage

ScanJob has an integer ID, DocumentId, immutable candidate/version ID, opaque quarantine key,
state (Pending, Scanning, Clean, Rejected, Failed), attempt count, lease expiry and UTC timestamps.
OutboxMessage has an integer ID, scan job ID, dispatch state and timestamps. Persist job creation
and its outbox entry in the same database transaction. Queue messages contain only the opaque
job ID; they do not carry file bytes, storage paths, or personal data.

Use compare-and-set state and version checks for claims and publication, so duplicate deliveries,
expired leases, deletion and superseded replacement jobs cannot publish stale files. Persist
enough storage/cleanup state to reconcile after interruptions or failed queue publication.
Deletion makes content inaccessible immediately and permanently removes stored bytes with
retryable, visible failure handling. Do not rely on a database transaction to roll back storage
or queue operations.
