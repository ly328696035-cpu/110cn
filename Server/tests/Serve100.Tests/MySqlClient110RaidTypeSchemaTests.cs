using MySqlConnector;
using Serve100.Infrastructure.Storage;

namespace Serve100.Tests;

internal static class MySqlClient110RaidTypeSchemaTests
{
    public static IEnumerable<(string, Func<Task>)> Cases()
    {
        yield return ("110CN MySQL raid types preserve fresh cloud activation and first writer proof", FreshActivation);
        yield return ("110CN MySQL raid types create, upgrade and resume without touching accounts or ledgers", Upgrade);
        yield return ("110CN MySQL raid types refuse drift, reversed checks and an incorrect writer identity", RefuseDrift);
    }

    private static readonly string[] Modules = CloudAccountSchema.Manifest.Split(',');
    private const string OldAttempt = """
        ALTER TABLE local_raid_attempts DROP CHECK local_raid_attempts_chk_2,
            ADD CONSTRAINT local_raid_attempts_chk_2 CHECK (raid_type IN (3,6,7))
        """;
    private const string OldCredit = """
        ALTER TABLE local_raid_phase_reward_credits DROP CHECK local_raid_phase_reward_credits_chk_1,
            ADD CONSTRAINT local_raid_phase_reward_credits_chk_1 CHECK (raid_type IN (3,6,7))
        """;
    private const string Active16 = """
        UPDATE s9a1_storage_state SET format_version=16,phase='Active',
            write_admission_opened=1,writer_generation=24 WHERE singleton=1
        """;

    private static async Task FreshActivation()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = deadline.Token;
        await using var fixture = await MySqlTestDatabase.CreateAsync(token);
        var factory = fixture.Factory;
        var initial = await MySqlSchemaMigrations.PrepareAsync(factory, Modules, token, freshCloudOnly: true);
        var id = initial.DatabaseId;
        await MySqlReleaseInitialization.InitializeAsync(factory, id, token, initial.Modules);
        var first = await MySqlStorageActivation.ActivateFreshCloudAsync(factory, id, token, initial.Modules);
        Check.True(!first.Replayed);
        await using var db = await factory.OpenAsync(token);
        await Sql(db, OldCredit, token);
        await Sql(db, OldAttempt, token);
        await Sql(db, "UPDATE s9a1_storage_state SET format_version=16 WHERE singleton=1", token);
        var before = (await MySqlSchemaMigrations.ReadStateAsync(db, null, "", token))!;
        Check.Equal(before, await MySqlSchemaMigrations.EnableCloudAuthenticationAsync(factory, id, token));
        Check.Equal(16, await Version(db, token));
        Check.Equal(before, await MySqlSchemaMigrations.PrepareAsync(factory, Modules, token, id, activeCloudOnly: true));
        var replay = await MySqlStorageActivation.ActivateFreshCloudAsync(factory, id, token, initial.Modules);
        Check.Equal(first with { Replayed = true }, replay);
        await using var writer = await MySqlWriteLease.AcquireAsync(factory, id, token, initial.Modules, 1);
        Check.Equal(2L, writer.Generation);
    }

    private static async Task Upgrade()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(110));
        var token = deadline.Token;
        await using var fixture = await MySqlTestDatabase.CreateAsync(token);
        var initial = await MySqlSchemaMigrations.PrepareAsync(fixture.Factory, Modules, token, freshCloudOnly: true);
        await using var db = await fixture.Factory.OpenAsync(token);
        Check.Equal(17, await Version(db, token));
        await MySqlSchemaMigrations.ValidateBusinessTablesAsync(db, initial.Modules, token);
        await Sql(db, """
            INSERT INTO local_entry_accounts(account,phase,cera,hotkeys) VALUES ('cloud:17',5,123,X'AB12');
            INSERT INTO local_raid_character_identities(character_id,account) VALUES (17,'cloud:17')
            """, token);
        foreach (int type in new[] { 3, 6, 7 })
            await InsertRaid(db, type, token);
        await AllowedAndRejected(db, token);

        // A real v15 table set, then every committed v16 -> v17 prefix.
        foreach (int prefix in new[] { -1, 0, 1, 2 })
        {
            await Sql(db, Active16, token);
            if (prefix < 2) await Sql(db, OldCredit, token);
            if (prefix < 1) await Sql(db, OldAttempt, token);
            if (prefix == -1)
                await Sql(db, "DROP TABLE local_account_client110_keys; UPDATE s9a1_storage_state SET format_version=15", token);
            var before = (await MySqlSchemaMigrations.ReadStateAsync(db, null, "", token))!;
            await Check.ThrowsAsync<InvalidDataException>(() =>
                MySqlSchemaMigrations.PrepareAsync(fixture.Factory, Modules, token, before.DatabaseId));
            await Check.ThrowsAsync<InvalidDataException>(async () =>
            {
                await using var rejected = await MySqlWriteLease.AcquireAsync(fixture.Factory, before.DatabaseId, token);
            });
            Check.Equal(prefix < 0 ? 15 : 16, await Version(db, token));
            Check.Equal(before, await MySqlSchemaMigrations.PrepareAsync(fixture.Factory, Modules, token,
                before.DatabaseId, activeCloudOnly: true));
            Check.Equal(17, await Version(db, token));
            await MySqlSchemaMigrations.ValidateBusinessTablesAsync(db, before.Modules, token);
            Check.Equal(before, (await MySqlSchemaMigrations.ReadStateAsync(db, null, "", token))!);
            using var read = new MySqlCommand("""
                SELECT CONCAT(a.cera,'/',HEX(a.hotkeys),'/',GROUP_CONCAT(r.raid_type ORDER BY r.raid_type),
                    '/',SUM(c.stage_index),'/',COUNT(DISTINCT r.admission_receipt))
                FROM local_entry_accounts a JOIN local_raid_attempts r ON r.account=a.account
                JOIN local_raid_phase_reward_credits c ON c.raid_id=r.raid_id AND c.character_id=r.character_id AND c.raid_type=r.raid_type
                WHERE a.account='cloud:17' GROUP BY a.account,a.cera,a.hotkeys
                """, db);
            Check.Equal("123/AB12/3,6,7/3/3", Convert.ToString(await read.ExecuteScalarAsync(token)));
            await AllowedAndRejected(db, token);
        }
        var replay = await MySqlSchemaMigrations.PrepareAsync(fixture.Factory, Modules, token, initial.DatabaseId, activeCloudOnly: true);
        Check.Equal(24L, replay.WriterGeneration);
        await Check.ThrowsAsync<InvalidOperationException>(async () =>
        {
            await using var stale = await MySqlWriteLease.AcquireAsync(fixture.Factory, initial.DatabaseId, token, initial.Modules, 23);
        });
        await using var writer = await MySqlWriteLease.AcquireAsync(fixture.Factory, initial.DatabaseId, token, initial.Modules, 24);
        Check.Equal(25L, writer.Generation);
        await Check.ThrowsAsync<InvalidOperationException>(() =>
            MySqlSchemaMigrations.PrepareAsync(fixture.Factory, Modules, token, initial.DatabaseId, activeCloudOnly: true));
    }

    private static async Task RefuseDrift()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = deadline.Token;
        await using var fixture = await MySqlTestDatabase.CreateAsync(token);
        var initial = await MySqlSchemaMigrations.PrepareAsync(fixture.Factory, Modules, token);
        await using var db = await fixture.Factory.OpenAsync(token);
        await Sql(db, Active16, token);
        await Sql(db, OldAttempt, token);
        async Task Reject(Guid expected)
        {
            await Check.ThrowsAsync<InvalidDataException>(() =>
                MySqlSchemaMigrations.PrepareAsync(fixture.Factory, Modules, token, expected, activeCloudOnly: true));
            Check.Equal(16, await Version(db, token));
            await MySqlSchemaValidator.ValidateTableAsync(db,
                MySqlSchemaDefinition.Format16RaidTableWithIdentity(MySqlSchemaDefinition.RaidTables[0]), token);
        }
        await Reject(initial.DatabaseId); // The second ALTER cannot be committed alone.
        await Sql(db, OldCredit, token);
        await Reject(Guid.NewGuid());
        await Sql(db, """
            ALTER TABLE local_raid_phase_reward_credits DROP CHECK local_raid_phase_reward_credits_chk_1,
                ADD CONSTRAINT local_raid_phase_reward_credits_chk_1 CHECK (raid_type IN (3,4,6,7))
            """, token);
        await Reject(initial.DatabaseId);
        await Sql(db, OldCredit, token);
        await Sql(db, "ALTER TABLE local_account_client110_keys ADD COLUMN unexpected INT NULL", token);
        await Reject(initial.DatabaseId);
        await Sql(db, "ALTER TABLE local_account_client110_keys DROP COLUMN unexpected; DROP TRIGGER next_raid_character_identity_insert", token);
        await Reject(initial.DatabaseId);
    }

    private static async Task AllowedAndRejected(MySqlConnection db, CancellationToken token)
    {
        foreach (int type in new[] { 0, 1, 2 })
            await InsertRaid(db, type, token);
        foreach (int type in new[] { 4, 5, 8 })
        {
            await RejectCheck(() => InsertRaid(db, type, token), "local_raid_attempts_chk_2");
            await RejectCheck(() => Sql(db, $"""
                INSERT INTO local_raid_phase_reward_credits VALUES (17,{type},1,1,REPEAT('3',32))
                """, token), "local_raid_phase_reward_credits_chk_1");
        }
        await Sql(db, """
            DELETE FROM local_raid_phase_reward_credits WHERE raid_type IN (0,1,2);
            DELETE FROM local_raid_attempts WHERE raid_type IN (0,1,2)
            """, token);
    }

    private static async Task RejectCheck(Func<Task> insert, string name)
    {
        try { await insert(); }
        catch (MySqlException error)
        {
            Check.Equal(3819, error.Number);
            Check.True(error.Message.Contains(name, StringComparison.Ordinal));
            return;
        }
        throw new InvalidOperationException($"Expected a violation of {name}.");
    }

    private static Task InsertRaid(MySqlConnection db, int type, CancellationToken token)
        => Sql(db, $"""
            INSERT INTO local_raid_attempts (raid_id,character_id,account,raid_type,source_identity,admission_manifest,
                admission_receipt,runtime_lease,retry_policy_json,policy_json,admitted_day_start,admitted_week_start,day_start,week_start,state,credited)
            VALUES (REPEAT('{type}',32),17,'cloud:17',{type},REPEAT('A',64),REPEAT('B',64),JSON_OBJECT('type',{type}),
                REPEAT('C',32),JSON_OBJECT(),JSON_OBJECT(),1,1,1,1,1,1);
            INSERT INTO local_raid_phase_reward_credits VALUES (17,{type},1,1,REPEAT('{type}',32))
            """, token);

    private static async Task<int> Version(MySqlConnection db, CancellationToken token)
    {
        using var query = new MySqlCommand("SELECT format_version FROM s9a1_storage_state WHERE singleton=1", db);
        return Convert.ToInt32(await query.ExecuteScalarAsync(token));
    }

    private static async Task Sql(MySqlConnection db, string sql, CancellationToken token)
    {
        using var command = new MySqlCommand(sql, db);
        await command.ExecuteNonQueryAsync(token);
    }
}
