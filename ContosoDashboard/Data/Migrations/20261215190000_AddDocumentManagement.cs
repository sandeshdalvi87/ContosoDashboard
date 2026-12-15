using ContosoDashboard.Data;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace ContosoDashboard.Data.Migrations;

[DbContext(typeof(ApplicationDbContext))]
[Migration("20261215190000_AddDocumentManagement")]
public sealed class AddDocumentManagement : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            CREATE TABLE IF NOT EXISTS "DocumentActivities" (
                "DocumentActivityId" INTEGER NOT NULL CONSTRAINT "PK_DocumentActivities" PRIMARY KEY AUTOINCREMENT,
                "DocumentId" INTEGER NULL,
                "DocumentIdentifier" TEXT NOT NULL,
                "Actor" TEXT NULL,
                "Action" TEXT NOT NULL,
                "Time" TEXT NOT NULL,
                "Outcome" TEXT NOT NULL
            );
            CREATE TABLE IF NOT EXISTS "Teams" (
                "TeamId" INTEGER NOT NULL CONSTRAINT "PK_Teams" PRIMARY KEY AUTOINCREMENT,
                "Name" TEXT NOT NULL
            );
            CREATE TABLE IF NOT EXISTS "Documents" (
                "DocumentId" INTEGER NOT NULL CONSTRAINT "PK_Documents" PRIMARY KEY AUTOINCREMENT,
                "OwnerId" INTEGER NOT NULL,
                "ProjectId" INTEGER NULL,
                "Title" TEXT NOT NULL,
                "Description" TEXT NULL,
                "Category" TEXT NOT NULL,
                "OriginalFileName" TEXT NOT NULL,
                "ContentType" TEXT NOT NULL,
                "FileSize" INTEGER NOT NULL,
                "StorageKey" TEXT NOT NULL,
                "CurrentVersionId" TEXT NOT NULL,
                "PendingVersionId" TEXT NULL,
                "PendingStorageKey" TEXT NULL,
                "PendingOriginalFileName" TEXT NULL,
                "PendingContentType" TEXT NULL,
                "PendingFileSize" INTEGER NULL,
                "CreatedAt" TEXT NOT NULL,
                "UpdatedAt" TEXT NOT NULL,
                "State" INTEGER NOT NULL,
                "ConcurrencyVersion" INTEGER NOT NULL,
                CONSTRAINT "FK_Documents_Projects_ProjectId" FOREIGN KEY ("ProjectId") REFERENCES "Projects" ("ProjectId") ON DELETE RESTRICT,
                CONSTRAINT "FK_Documents_Users_OwnerId" FOREIGN KEY ("OwnerId") REFERENCES "Users" ("UserId") ON DELETE RESTRICT
            );
            CREATE TABLE IF NOT EXISTS "TeamMembers" (
                "TeamId" INTEGER NOT NULL,
                "UserId" INTEGER NOT NULL,
                "AddedAt" TEXT NOT NULL,
                CONSTRAINT "PK_TeamMembers" PRIMARY KEY ("TeamId", "UserId"),
                CONSTRAINT "FK_TeamMembers_Teams_TeamId" FOREIGN KEY ("TeamId") REFERENCES "Teams" ("TeamId") ON DELETE CASCADE,
                CONSTRAINT "FK_TeamMembers_Users_UserId" FOREIGN KEY ("UserId") REFERENCES "Users" ("UserId") ON DELETE CASCADE
            );
            CREATE TABLE IF NOT EXISTS "DocumentShares" (
                "DocumentShareId" INTEGER NOT NULL CONSTRAINT "PK_DocumentShares" PRIMARY KEY AUTOINCREMENT,
                "DocumentId" INTEGER NOT NULL,
                "UserId" INTEGER NULL,
                "TeamId" INTEGER NULL,
                "SharerId" INTEGER NOT NULL,
                "CreatedAt" TEXT NOT NULL,
                CONSTRAINT "CK_DocumentShare_ExactlyOneRecipient" CHECK (("UserId" IS NOT NULL AND "TeamId" IS NULL) OR ("UserId" IS NULL AND "TeamId" IS NOT NULL)),
                CONSTRAINT "FK_DocumentShares_Documents_DocumentId" FOREIGN KEY ("DocumentId") REFERENCES "Documents" ("DocumentId") ON DELETE CASCADE,
                CONSTRAINT "FK_DocumentShares_Teams_TeamId" FOREIGN KEY ("TeamId") REFERENCES "Teams" ("TeamId") ON DELETE CASCADE,
                CONSTRAINT "FK_DocumentShares_Users_SharerId" FOREIGN KEY ("SharerId") REFERENCES "Users" ("UserId") ON DELETE RESTRICT,
                CONSTRAINT "FK_DocumentShares_Users_UserId" FOREIGN KEY ("UserId") REFERENCES "Users" ("UserId") ON DELETE CASCADE
            );
            CREATE TABLE IF NOT EXISTS "DocumentTags" (
                "DocumentId" INTEGER NOT NULL,
                "Tag" TEXT NOT NULL,
                CONSTRAINT "PK_DocumentTags" PRIMARY KEY ("DocumentId", "Tag"),
                CONSTRAINT "FK_DocumentTags_Documents_DocumentId" FOREIGN KEY ("DocumentId") REFERENCES "Documents" ("DocumentId") ON DELETE CASCADE
            );
            CREATE TABLE IF NOT EXISTS "ScanJobs" (
                "Id" INTEGER NOT NULL CONSTRAINT "PK_ScanJobs" PRIMARY KEY AUTOINCREMENT,
                "DocumentId" INTEGER NOT NULL,
                "CandidateVersionId" TEXT NOT NULL,
                "QuarantineKey" TEXT NOT NULL,
                "ExternalJobToken" TEXT NOT NULL,
                "State" INTEGER NOT NULL,
                "AttemptCount" INTEGER NOT NULL,
                "ConcurrencyVersion" INTEGER NOT NULL,
                "LeaseExpiry" TEXT NULL,
                "CreatedAt" TEXT NOT NULL,
                "UpdatedAt" TEXT NOT NULL,
                "CompletedAt" TEXT NULL,
                "CleanupPending" INTEGER NOT NULL,
                "LastErrorCode" TEXT NULL,
                CONSTRAINT "FK_ScanJobs_Documents_DocumentId" FOREIGN KEY ("DocumentId") REFERENCES "Documents" ("DocumentId") ON DELETE RESTRICT
            );
            CREATE TABLE IF NOT EXISTS "TaskDocuments" (
                "TaskId" INTEGER NOT NULL,
                "DocumentId" INTEGER NOT NULL,
                "CreatedAt" TEXT NOT NULL,
                CONSTRAINT "PK_TaskDocuments" PRIMARY KEY ("TaskId", "DocumentId"),
                CONSTRAINT "FK_TaskDocuments_Documents_DocumentId" FOREIGN KEY ("DocumentId") REFERENCES "Documents" ("DocumentId") ON DELETE CASCADE,
                CONSTRAINT "FK_TaskDocuments_Tasks_TaskId" FOREIGN KEY ("TaskId") REFERENCES "Tasks" ("TaskId") ON DELETE CASCADE
            );
            CREATE TABLE IF NOT EXISTS "OutboxMessages" (
                "Id" INTEGER NOT NULL CONSTRAINT "PK_OutboxMessages" PRIMARY KEY AUTOINCREMENT,
                "ScanJobId" INTEGER NOT NULL,
                "DispatchState" INTEGER NOT NULL,
                "CreatedAt" TEXT NOT NULL,
                "UpdatedAt" TEXT NOT NULL,
                "DispatchedAt" TEXT NULL,
                CONSTRAINT "FK_OutboxMessages_ScanJobs_ScanJobId" FOREIGN KEY ("ScanJobId") REFERENCES "ScanJobs" ("Id") ON DELETE CASCADE
            );
            CREATE UNIQUE INDEX IF NOT EXISTS "IX_Teams_Name" ON "Teams" ("Name");
            CREATE INDEX IF NOT EXISTS "IX_TeamMembers_UserId" ON "TeamMembers" ("UserId");
            CREATE INDEX IF NOT EXISTS "IX_Documents_Category_CreatedAt" ON "Documents" ("Category", "CreatedAt");
            CREATE INDEX IF NOT EXISTS "IX_Documents_OwnerId_CreatedAt" ON "Documents" ("OwnerId", "CreatedAt");
            CREATE INDEX IF NOT EXISTS "IX_Documents_ProjectId" ON "Documents" ("ProjectId");
            CREATE UNIQUE INDEX IF NOT EXISTS "IX_Documents_StorageKey" ON "Documents" ("StorageKey");
            CREATE UNIQUE INDEX IF NOT EXISTS "IX_DocumentShares_DocumentId_TeamId" ON "DocumentShares" ("DocumentId", "TeamId") WHERE "TeamId" IS NOT NULL;
            CREATE UNIQUE INDEX IF NOT EXISTS "IX_DocumentShares_DocumentId_UserId" ON "DocumentShares" ("DocumentId", "UserId") WHERE "UserId" IS NOT NULL;
            CREATE INDEX IF NOT EXISTS "IX_DocumentShares_SharerId" ON "DocumentShares" ("SharerId");
            CREATE INDEX IF NOT EXISTS "IX_DocumentShares_TeamId" ON "DocumentShares" ("TeamId");
            CREATE INDEX IF NOT EXISTS "IX_DocumentShares_UserId" ON "DocumentShares" ("UserId");
            CREATE INDEX IF NOT EXISTS "IX_DocumentActivities_DocumentIdentifier" ON "DocumentActivities" ("DocumentIdentifier");
            CREATE INDEX IF NOT EXISTS "IX_DocumentActivities_Time_Action" ON "DocumentActivities" ("Time", "Action");
            CREATE INDEX IF NOT EXISTS "IX_ScanJobs_State_LeaseExpiry" ON "ScanJobs" ("State", "LeaseExpiry");
            CREATE UNIQUE INDEX IF NOT EXISTS "IX_ScanJobs_DocumentId_CandidateVersionId" ON "ScanJobs" ("DocumentId", "CandidateVersionId");
            CREATE UNIQUE INDEX IF NOT EXISTS "IX_ScanJobs_ExternalJobToken" ON "ScanJobs" ("ExternalJobToken");
            CREATE INDEX IF NOT EXISTS "IX_TaskDocuments_DocumentId" ON "TaskDocuments" ("DocumentId");
            CREATE INDEX IF NOT EXISTS "IX_OutboxMessages_DispatchState_CreatedAt" ON "OutboxMessages" ("DispatchState", "CreatedAt");
            CREATE UNIQUE INDEX IF NOT EXISTS "IX_OutboxMessages_ScanJobId" ON "OutboxMessages" ("ScanJobId");
            """);
    }

    // Document bytes and audit records must not be deleted by rolling a schema migration back.
    protected override void Down(MigrationBuilder migrationBuilder)
    {
    }
}
