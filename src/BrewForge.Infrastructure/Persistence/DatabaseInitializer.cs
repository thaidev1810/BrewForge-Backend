using System.Data;
using System.Reflection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace BrewForge.Infrastructure.Persistence;

/// <summary>
/// Brings an empty database to the schema of <c>db/migrations</c> and then
/// seeds it. Safe to run on every start and from several instances at once:
/// the first script is applied only when the schema is missing, the later
/// ones can be applied any number of times, all under an advisory lock, and
/// the seed only inserts what is not there yet.
/// </summary>
public sealed class DatabaseInitializer(BrewForgeDbContext db, DataSeeder seeder,
    ILogger<DatabaseInitializer> logger)
{
    private const long AdvisoryLockKey = 0x42726577466F7267; // "BrewForg"
    private const string ResourcePrefix = "migrations/";

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        await ApplySchemaAsync(cancellationToken);
        await seeder.SeedAsync(cancellationToken);
    }

    public async Task ApplySchemaAsync(CancellationToken cancellationToken = default)
    {
        var connection = db.Database.GetDbConnection();
        var opened = connection.State != ConnectionState.Open;
        if (opened) await connection.OpenAsync(cancellationToken);
        try
        {
            await ExecuteAsync($"SELECT pg_advisory_lock({AdvisoryLockKey})");
            try
            {
                // The first script creates the schema and runs once. Every later
                // script is written to be safe to run again, so it is applied on
                // each start and a database created earlier catches up.
                var scripts = ReadScripts();
                var pending = await SchemaExistsAsync() ? scripts.Skip(1) : scripts;
                foreach (var (name, sql) in pending)
                {
                    logger.LogInformation("Applying database script {Script}", name);
                    // 032 predates the repeatable-script convention for this constraint.
                    // Preserve its recorded SQL/checksum while making reapplication atomic.
                    var executable = name == "032_training_policy_transition_exception.sql"
                        ? "ALTER TABLE enrollment DROP CONSTRAINT IF EXISTS ck_enrollment_transition_exception_complete;\n" + sql
                        : sql;
                    await ExecuteAsync(executable);
                }
                // BE-04: every script now stands in the database (001 too, when it was there already), each as
                // the build carries it. Recorded so GET /system/info can tell a database that lacks one.
                foreach (var (name, sql) in scripts)
                {
                    await RecordAsync(name, SystemInfoReader.Checksum(sql));
                }
            }
            finally
            {
                // A transport failure already releases the session lock. Do not mask the original
                // migration/connection failure with a second "Connection is not open" while unlocking.
                if (connection.State == ConnectionState.Open)
                    await ExecuteAsync($"SELECT pg_advisory_unlock({AdvisoryLockKey})");
            }
        }
        finally
        {
            if (opened) await connection.CloseAsync();
        }

        async Task ExecuteAsync(string sql)
        {
            await using var command = connection.CreateCommand();
            command.CommandText = sql;
            await command.ExecuteNonQueryAsync(cancellationToken);
        }

        async Task RecordAsync(string name, string checksum)
        {
            await using var command = connection.CreateCommand();
            command.CommandText = """
                INSERT INTO schema_script_log (name, checksum) VALUES (@name, @checksum)
                ON CONFLICT (name) DO UPDATE SET checksum = EXCLUDED.checksum, applied_at = now()
                WHERE schema_script_log.checksum <> EXCLUDED.checksum
                """;
            AddParameter(command, "name", name);
            AddParameter(command, "checksum", checksum);
            await command.ExecuteNonQueryAsync(cancellationToken);
        }

        static void AddParameter(System.Data.Common.DbCommand command, string name, string value)
        {
            var parameter = command.CreateParameter();
            parameter.ParameterName = name;
            parameter.Value = value;
            command.Parameters.Add(parameter);
        }

        async Task<bool> SchemaExistsAsync()
        {
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT to_regclass('public.role') IS NOT NULL";
            return (bool)(await command.ExecuteScalarAsync(cancellationToken))!;
        }
    }

    /// <summary>The embedded copies of <c>db/migrations/*.sql</c>, in name order.</summary>
    public static IReadOnlyList<(string Name, string Sql)> ReadScripts()
    {
        var assembly = Assembly.GetExecutingAssembly();
        return
        [
            .. assembly.GetManifestResourceNames()
                .Where(name => name.StartsWith(ResourcePrefix, StringComparison.Ordinal))
                .Order(StringComparer.Ordinal)
                .Select(name =>
                {
                    using var stream = assembly.GetManifestResourceStream(name)!;
                    using var reader = new StreamReader(stream);
                    return (name[ResourcePrefix.Length..], reader.ReadToEnd());
                }),
        ];
    }
}
