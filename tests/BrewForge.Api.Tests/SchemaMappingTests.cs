using BrewForge.Api.Tests.Infrastructure;
using BrewForge.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace BrewForge.Api.Tests;

/// <summary>
/// The schema in db/migrations is authoritative. These tests hold the code to
/// it: the migrations create exactly what the developer pack promises and what
/// was added to it since, and
/// every entity maps column for column onto its table - no invented column,
/// no forgotten one.
/// </summary>
[Collection(ApiCollection.Name)]
public sealed class SchemaMappingTests(BrewForgeApiFactory factory)
{
    [Fact]
    public async Task Migrations_create_the_78_tables_184_foreign_keys_and_7_triggers()
    {
        var (tables, foreignKeys, triggers) = await factory.WithDbAsync(async db => (
            await ScalarAsync(db, """SELECT count(*)::int AS "Value" FROM information_schema.tables WHERE table_schema = 'public' AND table_type = 'BASE TABLE'"""),
            await ScalarAsync(db, """SELECT count(*)::int AS "Value" FROM information_schema.table_constraints WHERE table_schema = 'public' AND constraint_type = 'FOREIGN KEY'"""),
            await ScalarAsync(db, """SELECT count(DISTINCT trigger_name)::int AS "Value" FROM information_schema.triggers WHERE trigger_schema = 'public'""")));

        // The 34 tables and 62 foreign keys of the developer pack; the practical video with its three
        // foreign keys (002); notifications and push subscriptions with one each (003); categories and
        // branch audits (004: 4 tables, 7 foreign keys); products, question bank, practical schedule and
        // settings (005: 4 tables, 8 foreign keys); the impact run header (006: 1 table, no foreign key);
        // the variants of a version and their ingredients, frozen by two triggers of their own (008); the
        // pictures of a lesson (009); feedback on a recipe (011); progress per lesson (012: 1 table, 3
        // foreign keys). 007 and 010 only add columns. The POS import idempotency ledger, keyed by user
        // and key, with a foreign key to the user (016: 1 table, 1 foreign key). Stock receipts and counts
        // for ingredient loss control, each with three foreign keys (019: 2 tables, 6 foreign keys). Retraining
        // obligations of corrective actions, with six foreign keys (020: 1 table, 6 foreign keys). The log of
        // schema scripts applied, for GET /system/info (022: 1 table, no foreign key).
        // 027 adds seven version-scoped trainer qualification tables and 25 foreign keys.
        // 028 adds the branch manager who confirmed a launch (1 foreign key, G-13).
        // 029 adds two review tables with three foreign keys, and freezes each cycle's
        // regulation reference with one foreign key. 032 adds the transition approver foreign key.
        Assert.Equal(78, tables);
        Assert.Equal(184, foreignKeys);
        Assert.Equal(7, triggers);
    }

    [Fact]
    public async Task Scripts_after_the_first_can_be_applied_again_to_a_database_that_has_them()
    {
        var before = await factory.RowCountsAsync();

        await using (var scope = factory.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<DatabaseInitializer>().ApplySchemaAsync();
        }

        // Nothing is created twice and nothing is lost: this is what every start of the API does.
        Assert.Equal(before, await factory.RowCountsAsync());
    }

    [Fact]
    public async Task Migration_015_clears_duplicate_revocations_of_an_older_database_before_building_its_index()
    {
        // A database from before 015: no unique index, and the race it closes has left two revocations of a token.
        var tokenId = Random.Shared.NextInt64(1L << 40, long.MaxValue);
        await factory.WithDbAsync(async db =>
        {
            await db.Database.ExecuteSqlRawAsync("DROP INDEX IF EXISTS ux_refresh_token_single_revoke");
            await db.Database.ExecuteSqlAsync(
                $"INSERT INTO audit_log (entity_type, entity_id, action) VALUES ('RefreshToken', {tokenId}, 'REVOKE'), ('RefreshToken', {tokenId}, 'REVOKE')");
        });

        await using (var scope = factory.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<DatabaseInitializer>().ApplySchemaAsync();
        }

        var (revocations, indexBuilt, trigger) = await factory.WithDbAsync(async db => (
            await ScalarAsync(db, $"SELECT count(*)::int AS \"Value\" FROM audit_log WHERE entity_type = 'RefreshToken' AND action = 'REVOKE' AND entity_id = {tokenId}"),
            await ScalarAsync(db, "SELECT count(*)::int AS \"Value\" FROM pg_indexes WHERE indexname = 'ux_refresh_token_single_revoke'"),
            await db.Database.SqlQueryRaw<string>("SELECT tgenabled::text AS \"Value\" FROM pg_trigger WHERE tgname = 'trg_audit_log_no_update'").SingleAsync()));

        Assert.Equal(1, revocations);   // the earliest kept, the duplicate gone
        Assert.Equal(1, indexBuilt);
        Assert.Equal("O", trigger);     // the append-only trigger is enabled again
    }

    [Fact]
    public async Task Every_entity_maps_column_for_column_onto_its_table()
    {
        var problems = await factory.WithDbAsync(async db =>
        {
            var found = new List<string>();
            foreach (var entity in db.Model.GetEntityTypes())
            {
                var table = entity.GetTableName()!;
                var actual = await db.Database
                    .SqlQuery<string>($"SELECT column_name AS \"Value\" FROM information_schema.columns WHERE table_schema = 'public' AND table_name = {table}")
                    .ToListAsync();
                if (actual.Count == 0)
                {
                    found.Add($"{entity.ClrType.Name}: table '{table}' does not exist");
                    continue;
                }

                // xmin is a Postgres system column (the row version used as a concurrency token);
                // it is a real column but information_schema.columns never lists it, so leave it out.
                var mapped = entity.GetProperties().Select(p => p.GetColumnName()).Where(c => c != "xmin").ToList();
                found.AddRange(mapped.Except(actual).Select(c => $"{table}.{c}: mapped by {entity.ClrType.Name} but not in the schema"));
                found.AddRange(actual.Except(mapped).Select(c => $"{table}.{c}: in the schema but not mapped by {entity.ClrType.Name}"));
            }
            return found;
        });

        Assert.True(problems.Count == 0, string.Join(Environment.NewLine, problems));
    }

    [Fact]
    public async Task Every_entity_can_be_read_through_its_mapping()
    {
        await factory.WithDbAsync(async db =>
        {
            foreach (var entity in db.Model.GetEntityTypes())
            {
                // Materialising one row exercises every column type and every enum code.
                var query = (IQueryable<object>)typeof(DbContext).GetMethod(nameof(DbContext.Set), Type.EmptyTypes)!
                    .MakeGenericMethod(entity.ClrType).Invoke(db, null)!;
                await query.IgnoreQueryFilters().Take(1).ToListAsync();
            }
        });
    }

    [Fact]
    public async Task Eight_roles_of_the_enumeration_are_seeded()
    {
        var roles = await factory.WithDbAsync(db =>
            db.Database.SqlQuery<string>($"SELECT role_name AS \"Value\" FROM role ORDER BY role_name").ToListAsync());

        Assert.Equal(
        [
            "ADMIN", "BRANCH_MANAGER", "QUALITY_AUDITOR", "RD_MANAGER", "RD_SPECIALIST", "TRAINEE", "TRAINER",
            "TRAINING_MANAGER",
        ], roles);
    }

    private static Task<int> ScalarAsync(DbContext db, string sql) =>
        db.Database.SqlQueryRaw<int>(sql).SingleAsync();
}
