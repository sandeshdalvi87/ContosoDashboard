using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using System.Data.Common;

namespace ContosoDashboard.Data;

/// <summary>
/// Applies the document schema without recreating or replacing an existing database.
/// Legacy EnsureCreated databases are baselined only after their complete core schema
/// has been checked and backed up.
/// </summary>
public static class DatabaseInitializer
{
    private static readonly Type[] LegacyEntityTypes =
    [
        typeof(Models.User),
        typeof(Models.Project),
        typeof(Models.TaskItem),
        typeof(Models.TaskComment),
        typeof(Models.Notification),
        typeof(Models.ProjectMember),
        typeof(Models.Announcement)
    ];

    public static async Task InitializeAsync(
        ApplicationDbContext context,
        CancellationToken cancellationToken = default)
    {
        var connectionString = context.Database.GetConnectionString()
            ?? throw new InvalidOperationException("The database connection string is unavailable.");
        var connectionOptions = new SqliteConnectionStringBuilder(connectionString);
        var databasePath = connectionOptions.DataSource;

        if (string.IsNullOrWhiteSpace(databasePath) ||
            databasePath.Equals(":memory:", StringComparison.OrdinalIgnoreCase) ||
            !File.Exists(Path.GetFullPath(databasePath)))
        {
            await context.Database.MigrateAsync(cancellationToken);
            return;
        }

        var connection = (SqliteConnection)context.Database.GetDbConnection();
        await connection.OpenAsync(cancellationToken);
        try
        {
            var migrationIds = context.Database.GetMigrations().ToHashSet(StringComparer.Ordinal);
            var appliedMigrations = (await context.Database.GetAppliedMigrationsAsync(cancellationToken))
                .ToArray();
            if (appliedMigrations.Any(id => !migrationIds.Contains(id)))
            {
                throw new InvalidOperationException(
                    "The existing database contains migration records unknown to this application. No schema changes were applied.");
            }

            if (appliedMigrations.Length > 0)
            {
                await context.Database.MigrateAsync(cancellationToken);
                return;
            }

            await ValidateLegacySchemaAsync(context, connection, cancellationToken);

            var backupPath = CreateBackupPath(databasePath);
            await using (var backup = new SqliteConnection(
                new SqliteConnectionStringBuilder { DataSource = backupPath }.ToString()))
            {
                await backup.OpenAsync(cancellationToken);
                connection.BackupDatabase(backup);
            }

            await RecordLegacyBaselineAsync(context, connection, cancellationToken);
            await context.Database.MigrateAsync(cancellationToken);
        }
        finally
        {
            await connection.CloseAsync();
        }
    }

    private static string CreateBackupPath(string databasePath)
    {
        var fullPath = Path.GetFullPath(databasePath);
        var directory = Path.GetDirectoryName(fullPath)
            ?? throw new InvalidOperationException("The database path has no parent directory.");
        var name = Path.GetFileName(fullPath);
        var timestamp = DateTime.UtcNow.ToString("yyyyMMddTHHmmssfffZ");
        var candidate = Path.Combine(directory, $"{name}.{timestamp}.pre-document-migration.bak");
        var suffix = 0;
        while (File.Exists(candidate))
        {
            suffix++;
            candidate = Path.Combine(directory, $"{name}.{timestamp}.{suffix}.pre-document-migration.bak");
        }

        return candidate;
    }

    private static async Task ValidateLegacySchemaAsync(
        ApplicationDbContext context,
        SqliteConnection connection,
        CancellationToken cancellationToken)
    {
        var actualTables = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        await using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT name FROM sqlite_master WHERE type = 'table' AND name NOT LIKE 'sqlite_%'";
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                var name = reader.GetString(0);
                if (!name.Equals("__EFMigrationsHistory", StringComparison.OrdinalIgnoreCase))
                {
                    actualTables.Add(name);
                }
            }
        }

        var expectedTables = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var clrType in LegacyEntityTypes)
        {
            var entity = context.Model.FindEntityType(clrType)
                ?? throw new InvalidOperationException($"Legacy entity '{clrType.Name}' is missing from the EF model.");
            var tableName = entity.GetTableName()
                ?? throw new InvalidOperationException($"Legacy entity '{clrType.Name}' has no table mapping.");
            expectedTables.Add(tableName);
            if (!actualTables.Contains(tableName))
            {
                throw new InvalidOperationException(
                    $"The existing database is incompatible: expected legacy table '{tableName}' is missing. No schema changes were applied.");
            }

            await ValidateColumnsAsync(context, connection, entity, tableName, cancellationToken);
        }

        if (!actualTables.SetEquals(expectedTables))
        {
            var unexpected = actualTables.Except(expectedTables, StringComparer.OrdinalIgnoreCase);
            throw new InvalidOperationException(
                $"The existing database is incompatible: unexpected or partially migrated tables were found ({string.Join(", ", unexpected)}). No schema changes were applied.");
        }
    }

    private static async Task ValidateColumnsAsync(
        ApplicationDbContext context,
        SqliteConnection connection,
        IEntityType entity,
        string tableName,
        CancellationToken cancellationToken)
    {
        var storeObject = StoreObjectIdentifier.Table(tableName, entity.GetSchema());
        var expectedColumns = entity.GetProperties()
            .Select(property => property.GetColumnName(storeObject))
            .Where(name => name is not null)
            .Cast<string>()
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var actualColumns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        await using var command = connection.CreateCommand();
        command.CommandText = $"PRAGMA table_info(\"{tableName.Replace("\"", "\"\"")}\")";
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            actualColumns.Add(reader.GetString(1));
        }

        if (!actualColumns.SetEquals(expectedColumns))
        {
            var missing = expectedColumns.Except(actualColumns, StringComparer.OrdinalIgnoreCase);
            var extra = actualColumns.Except(expectedColumns, StringComparer.OrdinalIgnoreCase);
            throw new InvalidOperationException(
                $"The existing database is incompatible: table '{tableName}' columns do not match the known EnsureCreated schema. Missing: [{string.Join(", ", missing)}]; unexpected: [{string.Join(", ", extra)}]. No schema changes were applied.");
        }
    }

    private static async Task RecordLegacyBaselineAsync(
        ApplicationDbContext context,
        SqliteConnection target,
        CancellationToken cancellationToken)
    {
        var migrationIds = context.Database.GetMigrations().ToArray();
        if (migrationIds.Length < 2 || !migrationIds[0].EndsWith("_InitialBaseline", StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                "The legacy database cannot be baselined because the expected checked baseline and additive document migrations are missing.");
        }

        await using var transaction = await target.BeginTransactionAsync(cancellationToken);
        try
        {
            await using (var history = target.CreateCommand())
            {
                history.Transaction = (SqliteTransaction)transaction;
                history.CommandText = """
                    CREATE TABLE IF NOT EXISTS "__EFMigrationsHistory" (
                        "MigrationId" TEXT NOT NULL CONSTRAINT "PK___EFMigrationsHistory" PRIMARY KEY,
                        "ProductVersion" TEXT NOT NULL
                    );
                    INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
                    VALUES ($migrationId, $productVersion);
                    """;
                history.Parameters.AddWithValue("$migrationId", migrationIds[0]);
                history.Parameters.AddWithValue(
                    "$productVersion",
                    typeof(DbContext).Assembly.GetName().Version?.ToString(3) ?? "10.0.0");
                await history.ExecuteNonQueryAsync(cancellationToken);
            }

            await transaction.CommitAsync(cancellationToken);
        }
        catch
        {
            await transaction.RollbackAsync(cancellationToken);
            throw;
        }
    }
}
