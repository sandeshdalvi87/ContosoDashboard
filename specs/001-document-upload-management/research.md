# Research: Document Upload and Management

## Local malware scanning

- **Decision**: Implement a scanner interface with a ClamAV `clamd` adapter, configured to connect
  to loopback only. Provision ClamAV and its signature database separately. Require a live scanner
  and an explicit clean verdict for each upload and replacement.
- **Rationale**: ClamAV publishes Windows ARM64 packages. The documented `INSTREAM` protocol
  streams bytes to the local daemon and distinguishes `OK`, `FOUND`, and error replies. Configure
  `StreamMaxLength` above the application's 25 MB limit. Timeouts, malformed replies, missing or
  stale/unusable signatures, and scanner outages fail closed. Define and test signature health
  policy during implementation rather than assuming daemon availability proves currency.
- **Alternatives**: A mock scanner fails the security requirement; a hosted scanner breaks offline
  operation; Defender command-line return codes can conflate clean and remediated outcomes and
  require environment-specific privileges.
- **Sources**: [ClamAV downloads](https://www.clamav.net/download),
  [clamd protocol](https://docs.clamav.net/manual/Usage/ClamdProtocol.html),
  [Microsoft Defender command line](https://learn.microsoft.com/en-us/defender-endpoint/command-line-arguments-microsoft-defender-antivirus).

## Asynchronous queue processing and hosting

- **Decision**: Use a .NET isolated Azure Function triggered by Azure Queue Storage, with Azurite
  and a local Functions host for offline training. Stage files in quarantine, record scan jobs
  and a transactional outbox, then publish only opaque job IDs. Implement leases, bounded
  retries, poison handling, idempotent state transitions and reconciliation.
- **Rationale**: Queue triggers decouple scanning from HTTP upload; outbox and reconciliation
  cover the separate SQLite/queue/filesystem failure domains. Functions retries are at-least-once;
  the documented default is five total attempts before the poison queue, so configure and test
  the chosen attempt count and delay rather than assuming exactly-once processing.
- **Azure path**: Use private Azure Blob Storage and Azure SQL shared by web and Function hosts,
  managed identities with least-privilege access, and a privately reachable provisioned scanner.
  Validate scanner placement and the chosen hosting plan before deployment. Local files and
  SQLite cannot be assumed shared across independently hosted Azure instances.
- **Alternatives**: Direct queue publication without an outbox can strand staged files; exposing
  a remote clamd socket or placing file bytes in queue messages introduces unnecessary risk.
- **Sources**: [Queue triggers](https://learn.microsoft.com/en-us/azure/azure-functions/functions-bindings-storage-queue-trigger),
  [Functions local development](https://learn.microsoft.com/en-us/azure/azure-functions/functions-develop-local),
  [.NET isolated worker](https://learn.microsoft.com/en-us/azure/azure-functions/dotnet-isolated-process-guide).

## SQLite schema evolution

- **Decision**: Introduce EF Core migrations with a checked baseline and an additive feature
  migration. Back up existing files, validate the existing schema, and explicitly baseline only
  matching `EnsureCreated` databases; abort and report mismatches. Test both existing-data and
  empty-database paths.
- **Rationale**: `EnsureCreated` does not update an existing schema and is not directly compatible
  with migrations. A migration history entry must not be inserted blindly.
- **Alternatives**: Deleting the database loses user data; continuing `EnsureCreated` leaves the
  new tables absent.
- **Sources**: [EnsureCreated](https://learn.microsoft.com/en-us/ef/core/managing-schemas/ensure-created),
  [EF migrations](https://learn.microsoft.com/en-us/ef/core/managing-schemas/migrations/).

## Authorization and teams

- **Decision**: Evaluate access against the current owner, project membership, direct shares, and
  current explicitly managed team membership. Administrators manage teams; administration alone
  does not grant document-content access. Project-manager deletion remains a separate permission.
- **Rationale**: This follows the confirmed privacy rule and avoids granting access through the
  user-editable department field.
- **Alternatives**: Department-derived access is mutable by users; snapshotting team members at
  share time fails the requirement to honor current membership.

## Storage, recovery, and offline presentation

- **Decision**: Use generated opaque names in private quarantine; asynchronously scan before
  publication. Coordinate database, queue and storage changes with explicit operation states,
  an outbox and reconciliation, preserving the old version on failed replacement. Serve authorized
  downloads through an endpoint and host required UI assets locally.
- **Rationale**: Filesystem operations cannot participate in a SQLite transaction, and existing
  host markup loads CSS and JavaScript from a CDN. Both require explicit handling to meet the
  failure and offline requirements.
- **Alternatives**: Static web-root storage bypasses authorization; a database transaction alone
  cannot guarantee file cleanup; CDN-only assets are unavailable offline.
