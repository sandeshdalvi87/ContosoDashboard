using ContosoDashboard.Data;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace ContosoDashboard.Tests.Data;

public sealed class DatabaseMigrationTests
{
    [Fact]
    public async Task Fresh_database_receives_the_document_schema_and_seed_data()
    {
        using var directory = new TemporaryDirectory();
        var path = Path.Combine(directory.Path, "fresh.db");
        await using var context = CreateContext(path);

        await DatabaseInitializer.InitializeAsync(context);

        Assert.Equal(4, await context.Users.CountAsync());
        Assert.Equal(1, await context.Projects.CountAsync());
        Assert.Equal(3, await context.Tasks.CountAsync());
        Assert.True(await context.Database.CanConnectAsync());
        Assert.Empty(await context.Documents.ToListAsync());
    }

    [Fact]
    public async Task Matching_EnsureCreated_database_is_backed_up_and_upgraded_without_losing_records()
    {
        using var directory = new TemporaryDirectory();
        var path = Path.Combine(directory.Path, "existing.db");
        await CreateLegacyDatabaseAsync(path);
        await using var context = CreateContext(path);

        await DatabaseInitializer.InitializeAsync(context);

        Assert.Equal("preserved@example.test", (await context.Users.SingleAsync()).Email);
        Assert.Equal("Preserved project", (await context.Projects.SingleAsync()).Name);
        Assert.Equal("Preserved task", (await context.Tasks.SingleAsync()).Title);
        Assert.True(await context.Database.CanConnectAsync());
        Assert.True(Directory.GetFiles(directory.Path, "*.pre-document-migration.bak").Length == 1);

        await using var connection = new SqliteConnection($"Data Source={path};Mode=ReadOnly");
        await connection.OpenAsync();
        await using var check = connection.CreateCommand();
        check.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name IN ('Documents', 'DocumentTags', 'Teams', 'TeamMembers', 'DocumentShares', 'TaskDocuments', 'DocumentActivities', 'ScanJobs', 'OutboxMessages')";
        Assert.Equal(9L, (long)(await check.ExecuteScalarAsync())!);
    }

    [Fact]
    public async Task Incompatible_database_is_rejected_without_schema_changes_or_backup()
    {
        using var directory = new TemporaryDirectory();
        var path = Path.Combine(directory.Path, "incompatible.db");
        await using (var connection = new SqliteConnection($"Data Source={path}"))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = "CREATE TABLE Users (UserId INTEGER PRIMARY KEY, WrongColumn TEXT)";
            await command.ExecuteNonQueryAsync();
        }

        await using var context = CreateContext(path);
        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => DatabaseInitializer.InitializeAsync(context));

        Assert.Contains("incompatible", exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(Directory.GetFiles(directory.Path, "*.pre-document-migration.bak"));
        await using var verify = new SqliteConnection($"Data Source={path};Mode=ReadOnly");
        await verify.OpenAsync();
        await using var read = verify.CreateCommand();
        read.CommandText = "SELECT name FROM sqlite_master WHERE type='table' AND name='Documents'";
        Assert.Null(await read.ExecuteScalarAsync());
    }

    private static ApplicationDbContext CreateContext(string path)
    {
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseSqlite($"Data Source={path}")
            .Options;
        return new ApplicationDbContext(options);
    }

    private static async Task CreateLegacyDatabaseAsync(string path)
    {
        await using var connection = new SqliteConnection($"Data Source={path}");
        await connection.OpenAsync();
        string[] statements =
        [
            """
            CREATE TABLE "Users" (
                "UserId" INTEGER NOT NULL PRIMARY KEY AUTOINCREMENT,
                "Email" TEXT NOT NULL, "DisplayName" TEXT NOT NULL, "Department" TEXT NULL,
                "JobTitle" TEXT NULL, "Role" INTEGER NOT NULL, "ProfilePhotoUrl" TEXT NULL,
                "AvailabilityStatus" INTEGER NOT NULL, "CreatedDate" TEXT NOT NULL,
                "LastLoginDate" TEXT NULL, "PhoneNumber" TEXT NULL,
                "EmailNotificationsEnabled" INTEGER NOT NULL, "InAppNotificationsEnabled" INTEGER NOT NULL
            )
            """,
            """
            CREATE TABLE "Projects" (
                "ProjectId" INTEGER NOT NULL PRIMARY KEY AUTOINCREMENT,
                "Name" TEXT NOT NULL, "Description" TEXT NULL, "ProjectManagerId" INTEGER NOT NULL,
                "StartDate" TEXT NOT NULL, "TargetCompletionDate" TEXT NULL, "Status" INTEGER NOT NULL,
                "CreatedDate" TEXT NOT NULL, "UpdatedDate" TEXT NOT NULL
            )
            """,
            """
            CREATE TABLE "Tasks" (
                "TaskId" INTEGER NOT NULL PRIMARY KEY AUTOINCREMENT,
                "Title" TEXT NOT NULL, "Description" TEXT NULL, "Priority" INTEGER NOT NULL,
                "Status" INTEGER NOT NULL, "DueDate" TEXT NULL, "AssignedUserId" INTEGER NOT NULL,
                "CreatedByUserId" INTEGER NOT NULL, "ProjectId" INTEGER NULL,
                "CreatedDate" TEXT NOT NULL, "UpdatedDate" TEXT NOT NULL
            )
            """,
            """
            CREATE TABLE "TaskComments" (
                "CommentId" INTEGER NOT NULL PRIMARY KEY AUTOINCREMENT,
                "TaskId" INTEGER NOT NULL, "UserId" INTEGER NOT NULL,
                "CommentText" TEXT NOT NULL, "CreatedDate" TEXT NOT NULL
            )
            """,
            """
            CREATE TABLE "Notifications" (
                "NotificationId" INTEGER NOT NULL PRIMARY KEY AUTOINCREMENT,
                "UserId" INTEGER NOT NULL, "Title" TEXT NOT NULL, "Message" TEXT NOT NULL,
                "Type" INTEGER NOT NULL, "Priority" INTEGER NOT NULL, "IsRead" INTEGER NOT NULL,
                "CreatedDate" TEXT NOT NULL
            )
            """,
            """
            CREATE TABLE "ProjectMembers" (
                "ProjectMemberId" INTEGER NOT NULL PRIMARY KEY AUTOINCREMENT,
                "ProjectId" INTEGER NOT NULL, "UserId" INTEGER NOT NULL,
                "Role" TEXT NOT NULL, "AssignedDate" TEXT NOT NULL
            )
            """,
            """
            CREATE TABLE "Announcements" (
                "AnnouncementId" INTEGER NOT NULL PRIMARY KEY AUTOINCREMENT,
                "Title" TEXT NOT NULL, "Content" TEXT NOT NULL, "CreatedByUserId" INTEGER NOT NULL,
                "PublishDate" TEXT NOT NULL, "ExpiryDate" TEXT NULL, "IsActive" INTEGER NOT NULL
            )
            """,
            """
            INSERT INTO "Users" ("UserId", "Email", "DisplayName", "Role", "AvailabilityStatus",
                "CreatedDate", "EmailNotificationsEnabled", "InAppNotificationsEnabled")
            VALUES (91, 'preserved@example.test', 'Preserved User', 0, 0, '2026-01-01T00:00:00Z', 1, 1)
            """,
            """
            INSERT INTO "Projects" ("ProjectId", "Name", "ProjectManagerId", "StartDate", "Status",
                "CreatedDate", "UpdatedDate")
            VALUES (91, 'Preserved project', 91, '2026-01-01T00:00:00Z', 1, '2026-01-01T00:00:00Z', '2026-01-01T00:00:00Z')
            """,
            """
            INSERT INTO "Tasks" ("TaskId", "Title", "Priority", "Status", "AssignedUserId",
                "CreatedByUserId", "ProjectId", "CreatedDate", "UpdatedDate")
            VALUES (91, 'Preserved task', 1, 0, 91, 91, 91, '2026-01-01T00:00:00Z', '2026-01-01T00:00:00Z')
            """
        ];

        foreach (var statement in statements)
        {
            await using var command = connection.CreateCommand();
            command.CommandText = statement;
            await command.ExecuteNonQueryAsync();
        }
    }

    private sealed class TemporaryDirectory : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(
            System.IO.Path.GetTempPath(),
            "ContosoDashboard.Tests",
            Guid.NewGuid().ToString("N"));

        public TemporaryDirectory() => Directory.CreateDirectory(Path);

        public void Dispose()
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(Path))
            {
                Directory.Delete(Path, recursive: true);
            }
        }
    }
}
