using System.Data.Common;
using System.Data;
using System.Text.RegularExpressions;
using DashLane.Services;
using Microsoft.EntityFrameworkCore;

namespace DashLane.Data;

public static class DatabaseInitializer
{
    private static readonly (string Name, string Type)[] AddedColumns =
    {
        ("IsAdmin", "INTEGER NOT NULL DEFAULT 0"),
        ("IsFlagged", "INTEGER NOT NULL DEFAULT 0"),
        ("FlagReason", "TEXT"),
        ("FlaggedAtUtc", "TEXT"),
        ("IsSuspended", "INTEGER NOT NULL DEFAULT 0"),
        ("GoogleSubjectId", "TEXT NULL"),
        ("SessionVersion", "INTEGER NOT NULL DEFAULT 0"),
        ("DeletedUtc", "TEXT NULL"),
        ("EmergencyContactEmail", "TEXT NULL"),
        ("DocumentCheckDecision", "TEXT NULL"),
        ("DocumentCheckSummary", "TEXT NULL"),
        ("DocumentCheckId", "TEXT NULL"),
        ("DocumentCheckedUtc", "TEXT NULL"),
    };

    /// <summary>Columns that older databases created as NOT NULL but the model now allows to be empty.</summary>
    private static readonly string[] NowNullable = { "PasswordHash" };

    public static async Task InitializeAsync(DashLaneContext db)
    {
        await db.Database.EnsureCreatedAsync();

        var connection = db.Database.GetDbConnection();
        var alreadyOpen = connection.State == ConnectionState.Open;
        if (!alreadyOpen) await connection.OpenAsync();
        try
        {
            // An existing database may contain account/Identity tables but no ride schema.
            // Add missing EF tables without dropping or replacing unrelated tables.
            var schema = db.Database.GenerateCreateScript()
                .Replace("CREATE TABLE ", "CREATE TABLE IF NOT EXISTS ")
                .Replace("CREATE INDEX ", "CREATE INDEX IF NOT EXISTS ")
                .Replace("CREATE UNIQUE INDEX ", "CREATE UNIQUE INDEX IF NOT EXISTS ");
            var statements = schema.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            foreach (var statement in statements.Where(sql => sql.StartsWith("CREATE TABLE ")))
                await ExecuteAsync(connection, statement);
            var columns = await ReadColumnsAsync(connection);

            foreach (var (name, type) in AddedColumns.Where(column => !columns.ContainsKey(column.Name)))
            {
                await ExecuteAsync(connection, $"ALTER TABLE \"Members\" ADD COLUMN \"{name}\" {type}");
            }

            if (NowNullable.Any(name => columns.TryGetValue(name, out var notNull) && notNull))
            {
                await RelaxNotNullAsync(connection);
            }

            await ExecuteAsync(connection,
                "CREATE UNIQUE INDEX IF NOT EXISTS \"IX_Members_GoogleSubjectId\" ON \"Members\" (\"GoogleSubjectId\") WHERE \"GoogleSubjectId\" IS NOT NULL");

            // EnsureCreated only initializes empty databases. Apply missing SQLite tables and indexes
            // from the EF model after upgrading the existing Members table.
            await using var transaction = await connection.BeginTransactionAsync();
            await using (var checkColumn = connection.CreateCommand())
            {
                checkColumn.Transaction = transaction;
                checkColumn.CommandText = "SELECT COUNT(*) FROM pragma_table_info('Members') WHERE name = 'DocumentAutoCheckDecision'";
                if (Convert.ToInt64(await checkColumn.ExecuteScalarAsync()) == 0)
                {
                    await ExecuteAsync(connection, "ALTER TABLE Members ADD COLUMN DocumentAutoCheckDecision TEXT NULL", transaction);
                    // Older rows used the same field for automated checks and staff decisions.
                    await ExecuteAsync(connection, """
                        UPDATE Members
                        SET DocumentAutoCheckDecision = DocumentCheckDecision,
                            DocumentCheckDecision = NULL, OnboardingCompletedUtc = NULL
                        WHERE COALESCE(DocumentType, '') <> 'Demo identity'
                          AND COALESCE(DocumentCheckSummary, '') <> 'Approved by staff.'
                          AND COALESCE(DocumentCheckSummary, '') <> 'Staff rejected this document. Upload a replacement.'
                          AND (COALESCE(DocumentCheckSummary, '') NOT LIKE 'Manual admin override:%'
                               OR COALESCE(DocumentFileName, '') = '')
                        """, transaction);
                }
            }
            foreach (var (table, column, type) in new[]
            {
                ("DriverProfiles", "VerificationStatus", "TEXT NOT NULL DEFAULT 'Pending'"),
                ("DriverProfiles", "ReviewNotes", "TEXT"),
                ("DriverProfiles", "ReviewedUtc", "TEXT"),
                ("DriverProfiles", "ReviewedByMemberId", "INTEGER"),
                ("RideBookings", "PickupAddress", "TEXT"),
                ("RideBookings", "PostedRideId", "TEXT"),
                ("RideBookings", "ScheduledDepartureUtc", "TEXT"),
                ("RideBookings", "DestinationAddress", "TEXT"),
                ("PostedRides", "OriginLatitude", "REAL"),
                ("PostedRides", "OriginLongitude", "REAL"),
                ("PostedRides", "DestinationLatitude", "REAL"),
                ("PostedRides", "DestinationLongitude", "REAL"),
                ("PostedRides", "DistanceKm", "TEXT"),
                ("PostedRides", "DurationMin", "TEXT"),
                ("Vehicles", "Year", "INTEGER"),
                ("DriverProfiles", "LicenseNumber", "TEXT"),
                ("DriverProfiles", "LicenseExpiry", "TEXT"),
                ("DriverProfiles", "LicenseDocumentUrl", "TEXT"),
                ("DriverProfiles", "VerificationReviewedUtc", "TEXT"),
                ("DriverProfiles", "LocationUpdatedUtc", "TEXT"),
                ("RideBookings", "QuotedFare", "TEXT"),
                ("RideBookings", "IncludedTax", "TEXT"),
                ("RideBookings", "PickupInstructions", "TEXT"),
                ("RideBookings", "DriverNote", "TEXT"),
                ("RideBookings", "PickupEtaUtc", "TEXT"),
                ("RideBookings", "ArrivedUtc", "TEXT"),
                ("RideBookings", "StartedUtc", "TEXT"),
                ("RideBookings", "CompletedUtc", "TEXT"),
                ("RideBookings", "CancelledUtc", "TEXT"),
                ("RideBookings", "CancellationFee", "TEXT"),
                ("TripIncidents", "AlertSentUtc", "TEXT"),
                ("TripIncidents", "ContactEmail", "TEXT"),
                ("TripIncidents", "ContactAlertSentUtc", "TEXT"),
                ("TripIncidents", "ResolvedUtc", "TEXT"),
                ("TripIncidents", "ResolvedByMemberId", "INTEGER"),
                ("ReviewFeedback", "IsDriver", "INTEGER NOT NULL DEFAULT 0"),
                ("PaymentTransactions", "Discount", "TEXT"),
                ("Promotions", "EligibleRiderId", "INTEGER")
            })
            {
                await using var command = connection.CreateCommand();
                command.Transaction = transaction;
                command.CommandText = $"SELECT COUNT(*) FROM pragma_table_info('{table}') WHERE name = '{column}'";
                if (Convert.ToInt64(await command.ExecuteScalarAsync()) == 0)
                {
                    await ExecuteAsync(connection, $"ALTER TABLE \"{table}\" ADD COLUMN \"{column}\" {type}", transaction);
                    if (table == "DriverProfiles" && column == "VerificationStatus")
                        await ExecuteAsync(connection, "UPDATE DriverProfiles SET VerificationStatus = 'Approved' WHERE LicenseVerified = 1 AND BackgroundCheckVerified = 1", transaction);
                }
            }
            await ExecuteAsync(connection, "DROP INDEX IF EXISTS \"IX_ReviewFeedback_RideBookingId\"", transaction);
            foreach (var statement in statements.Where(sql => !sql.StartsWith("CREATE TABLE ")))
                await ExecuteAsync(connection, statement, transaction);
            // Seed only reference rates. Never seed credentials, demo accounts or live bookings.
            foreach (var rate in FareSchedule.Rates)
            {
                await using var command = connection.CreateCommand();
                command.Transaction = transaction;
                command.CommandText = "INSERT OR IGNORE INTO FareRates (Tier, BaseFee, PerKm, PerMin, Minimum, Capacity) VALUES ($tier, $base, $km, $min, $minimum, $capacity)";
                foreach (var (name, value) in new (string, object)[] { ("$tier", (int)rate.Tier),
                    ("$base", rate.BaseFee), ("$km", rate.PerKm), ("$min", rate.PerMin),
                    ("$minimum", rate.Minimum), ("$capacity", rate.Capacity) })
                {
                    var parameter = command.CreateParameter(); parameter.ParameterName = name;
                    parameter.Value = value; command.Parameters.Add(parameter);
                }
                await command.ExecuteNonQueryAsync();
            }
            // Upgrade rows that still hold the previous defaults; admin-edited rates are left alone.
            foreach (var legacy in FareSchedule.LegacyRates.Concat(FareSchedule.PreviousRates))
            {
                var current = FareSchedule.Find(legacy.Tier)!;
                await using var command = connection.CreateCommand();
                command.Transaction = transaction;
                command.CommandText = "UPDATE FareRates SET BaseFee = $base, PerKm = $km, PerMin = $min, Minimum = $minimum " +
                    "WHERE Tier = $tier AND CAST(BaseFee AS REAL) = $oldBase AND CAST(PerKm AS REAL) = $oldKm " +
                    "AND CAST(PerMin AS REAL) = $oldMin AND CAST(Minimum AS REAL) = $oldMinimum AND Capacity = $oldCapacity";
                foreach (var (name, value) in new (string, object)[] { ("$tier", (int)current.Tier),
                    ("$base", current.BaseFee), ("$km", current.PerKm), ("$min", current.PerMin), ("$minimum", current.Minimum),
                    ("$oldBase", (double)legacy.BaseFee), ("$oldKm", (double)legacy.PerKm),
                    ("$oldMin", (double)legacy.PerMin), ("$oldMinimum", (double)legacy.Minimum), ("$oldCapacity", legacy.Capacity) })
                {
                    var parameter = command.CreateParameter(); parameter.ParameterName = name;
                    parameter.Value = value; command.Parameters.Add(parameter);
                }
                await command.ExecuteNonQueryAsync();
            }
            await transaction.CommitAsync();
        }
        finally
        {
            if (!alreadyOpen) await connection.CloseAsync();
        }
    }

    private static async Task<Dictionary<string, bool>> ReadColumnsAsync(DbConnection connection)
    {
        var columns = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        await using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA table_info(\"Members\")";
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            columns[reader.GetString(1)] = reader.GetInt64(3) == 1;
        }

        return columns;
    }

    /// <summary>
    /// SQLite can't change a column's NOT NULL constraint in place, so rebuild the table:
    /// copy the current definition with the constraint relaxed, move the rows, and restore the indexes.
    /// </summary>
    private static async Task RelaxNotNullAsync(DbConnection connection)
    {
        string createSql;
        await using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT sql FROM sqlite_master WHERE type = 'table' AND name = 'Members'";
            createSql = (string)(await command.ExecuteScalarAsync())!;
        }

        var indexSql = new List<string>();
        await using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT sql FROM sqlite_master WHERE type IN ('index', 'trigger') AND tbl_name = 'Members' AND sql IS NOT NULL";
            await using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                indexSql.Add(reader.GetString(0));
            }
        }

        var rebuilt = Regex.Replace(createSql,
            "^CREATE\\s+TABLE\\s+(?:IF\\s+NOT\\s+EXISTS\\s+)?(?:\"Members\"|\\[Members\\]|`Members`|Members)\\s*\\(",
            "CREATE TABLE \"Members_rebuild\" (", RegexOptions.IgnoreCase);
        foreach (var name in NowNullable)
        {
            rebuilt = Regex.Replace(rebuilt,
                $"(?:\"{name}\"|\\[{name}\\]|`{name}`|\\b{name}\\b)\\s+TEXT\\s+NOT\\s+NULL",
                $"\"{name}\" TEXT NULL", RegexOptions.IgnoreCase);
        }

        var columnList = string.Join(", ", (await ReadColumnsAsync(connection)).Keys.Select(name => $"\"{name}\""));

        await ExecuteAsync(connection, "PRAGMA foreign_keys = OFF");
        await using var transaction = await connection.BeginTransactionAsync();
        try
        {
            await ExecuteAsync(connection, rebuilt, transaction);
            await ExecuteAsync(connection, $"INSERT INTO \"Members_rebuild\" ({columnList}) SELECT {columnList} FROM \"Members\"", transaction);
            await ExecuteAsync(connection, "DROP TABLE \"Members\"", transaction);
            await ExecuteAsync(connection, "ALTER TABLE \"Members_rebuild\" RENAME TO \"Members\"", transaction);
            foreach (var sql in indexSql)
            {
                await ExecuteAsync(connection, sql, transaction);
            }

            await transaction.CommitAsync();
        }
        catch
        {
            await transaction.RollbackAsync();
            throw;
        }
        finally
        {
            await ExecuteAsync(connection, "PRAGMA foreign_keys = ON");
        }
    }

    private static async Task ExecuteAsync(DbConnection connection, string sql, DbTransaction? transaction = null)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.Transaction = transaction;
        await command.ExecuteNonQueryAsync();
    }
}
