using MySqlConnector;
using Serve100.Game;
using Serve100.Infrastructure.Storage;
using WeeklyRules = Serve100.Game.Client110AdvancedDungeonWeeklyRules;

namespace Serve100.Tests;

internal static partial class MySqlLocalEntryTests
{
    private static async Task DeleteWithDirectReward(uint dungeon, uint item, bool reset)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var token = deadline.Token;
        await using var fixture = await MySqlTestDatabase.CreateAsync();
        await using var lease = await Activate(fixture, 40);
        ILocalEntryStore store = new MySqlStateStore(lease);
        IClient110AdvancedDungeonStore advanced = (IClient110AdvancedDungeonStore)store;
        var roster = await Roster(store, Guid.NewGuid());
        roster = Commit(await store.PrepareCreateAsync(roster, "雪山", Template, 100, token));
        roster = Commit(await store.PrepareCreateAsync(roster, "白河", Template, 101, token));
        var actor = roster.Characters[0];
        var now = new DateTimeOffset(2026, 12, 30, 21, 59, 59, TimeSpan.Zero);
        long week = WeeklyRules.CurrentWeek(now);
        long current = reset ? WeeklyRules.CurrentWeek(now.AddSeconds(1)) : week;
        var run = Guid.NewGuid();
        var drop = new Client110DirectDrop(item, dungeon == WeeklyRules.GaeBolgF4DungeonId ? 180u : 1u);
        var reward = new Client110DirectReward(run, actor.Id, dungeon, week, (uint)now.ToUnixTimeSeconds(),
            dungeon == WeeklyRules.GaeBolgF4DungeonId ? 400u : 0u, 0, [drop]);
        await advanced.MutateWeeklyAsync(roster.Account, previous => WeeklyRules.NormalizeForWeek(
            WeeklyRules.ReserveDirectReward(previous, reward), current), token);

        roster = Commit(await store.PrepareDeleteCharacterAsync(roster, roster.Characters[1], token));
        Check.Equal(actor.Id, roster.Characters.Single().Id);
        await Check.ThrowsAsync<LocalCharacterDeleteBlockedException>(async () =>
        {
            using var blocked = await store.PrepareDeleteCharacterAsync(roster, actor, token);
        });

        IClient110AdvancedDungeonStore cold = new MySqlStateStore(lease);
        var saved = await cold.ReadWeeklyAsync(roster.Account, token);
        var pending = saved.DirectRewards.Single();
        Check.True(!pending.Delivered && pending.RunId == run && pending.CharacterId == actor.Id
            && pending.Week == week && pending.Items.Single() == drop);
        Check.Equal(current, saved.Week);
        Check.Equal(reset, current != week);
        await cold.MutateWeeklyAsync(roster.Account, previous =>
            WeeklyRules.MarkDirectRewardDelivered(previous, actor.Id, run), token);
        var deleted = Commit(await store.PrepareDeleteCharacterAsync(roster, actor, token));
        Check.True(deleted.Characters.IsEmpty);
        var after = await advanced.ReadWeeklyAsync(roster.Account, token);
        if (reset)
            Check.True(after.DirectRewards.IsEmpty);
        else
        {
            var receipt = after.DirectRewards.Single();
            Check.True(receipt.Delivered && receipt.RunId == run && receipt.CharacterId == actor.Id);
            Check.Equal((byte)1, WeeklyRules.ReadUsage(after, week, actor.Id, dungeon).RewardUsed);
        }
    }

    private static async Task DeleteWithNoblesseBoard(bool victory)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var token = deadline.Token;
        await using var fixture = await MySqlTestDatabase.CreateAsync();
        await using var lease = await Activate(fixture, 40);
        ILocalEntryStore store = new MySqlStateStore(lease);
        IClient110AdvancedDungeonStore advanced = (IClient110AdvancedDungeonStore)store;
        var roster = await Roster(store, Guid.NewGuid());
        roster = Commit(await store.PrepareCreateAsync(roster, "雪山", Template, 100, token));
        roster = Commit(await store.PrepareCreateAsync(roster, "白河", Template, 101, token));
        var owner = roster.Characters[0];
        var member = roster.Characters[1];

        // The ending movie returns to room 4 before loot allocation. A legacy
        // snapshot may identify recipients through the reward slots alone.
        var board = new Client110NoblessePersistedState
        {
            ActiveCharacterId = owner.Id, RunCounter = 3, RewardRunId = Guid.NewGuid(),
            RoomState = victory ? (byte)4 : (byte)1, BoardInitialized = !victory, LastRunSucceeded = victory,
            Members = victory ? [] : [new(member.Id, 100, 0, 100, 100)],
            RewardSlots = victory ? [new(member.Id, 1)] : [],
            LootItems = victory ? [new(10348851, 1, new byte[188])] : []
        };
        await advanced.MutateNoblesseAsync(roster.Account, _ => board, token);
        foreach (var target in new[] { member, owner })
            await Check.ThrowsAsync<LocalCharacterDeleteBlockedException>(async () =>
            {
                using var blocked = await store.PrepareDeleteCharacterAsync(roster, target, token);
            });

        IClient110AdvancedDungeonStore cold = new MySqlStateStore(lease);
        var restored = await cold.ReadNoblesseAsync(roster.Account, token);
        Check.Equal(board.RewardRunId, restored.RewardRunId);
        Check.Equal(board.RoomState, restored.RoomState);
        Check.Equal(board.LootItems.Length, restored.LootItems.Length);
        await advanced.MutateNoblesseAsync(roster.Account, current => current with
        {
            RoomState = 4, BoardInitialized = false, LastRunSucceeded = false, LootItems = []
        }, token);
        roster = Commit(await store.PrepareDeleteCharacterAsync(roster, member, token));
        Check.Equal(owner.Id, roster.Characters.Single().Id);
        Check.True(Commit(await store.PrepareDeleteCharacterAsync(roster, owner, token)).Characters.IsEmpty);
    }

    private static async Task DeleteNoblesseReserve()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var token = deadline.Token;
        await using var fixture = await MySqlTestDatabase.CreateAsync();
        await using var lease = await Activate(fixture, 40);
        ILocalEntryStore store = new MySqlStateStore(lease);
        IClient110AdvancedDungeonStore advanced = (IClient110AdvancedDungeonStore)store;
        var roster = await Roster(store, Guid.NewGuid());
        roster = Commit(await store.PrepareCreateAsync(roster, "雪山", Template, 100, token));
        roster = Commit(await store.PrepareCreateAsync(roster, "白河", Template, 101, token));
        var owner = roster.Characters[0];
        var reserve = roster.Characters[1];
        var run = Guid.NewGuid();
        var week = WeeklyRules.CurrentWeek(new DateTimeOffset(2026, 12, 28, 1, 0, 0, TimeSpan.Zero));
        await advanced.MutateWeeklyAsync(roster.Account, previous =>
            WeeklyRules.RecordEntry(previous, week, owner.Id, WeeklyRules.NoblesseBoardFinalDungeonId), token);
        await advanced.MutateNoblesseAsync(roster.Account, _ => new Client110NoblessePersistedState
        {
            ActiveCharacterId = owner.Id, RunCounter = 7, RewardRunId = run, CurrentAreaIndex = 11,
            BoardInitialized = true, RoomState = 1, SelectedTeamIndex = 0,
            Teams = [new(0, [owner.Id, -1, -1, -1]), new(2, [reserve.Id, -1, owner.Id, -1]),
                new(9, [-1, owner.Id, -1, reserve.Id])],
            Members = [new(owner.Id, 81, 0, 62, 100)]
        }, token);

        async Task Verify(bool deleted)
        {
            ILocalEntryStore fresh = new MySqlStateStore(lease);
            var restored = await fresh.ReadLocalEntryAsync(roster.OwnerGuid, roster.Epoch, token);
            Check.Equal(!deleted, restored.Characters.Any(c => c.Id == reserve.Id));
            var cold = (IClient110AdvancedDungeonStore)fresh;
            var board = await cold.ReadNoblesseAsync(roster.Account, token);
            Check.True(board.BoardInitialized && board.RoomState == 1 && board.RewardRunId == run
                && board.ActiveCharacterId == owner.Id && board.CurrentAreaIndex == 11 && board.RunCounter == 7);
            Check.Equal(81u, board.Members.Single().CurHp);
            Check.True(board.Teams.Select(t => t.Index).SequenceEqual(new[] { 0, 2, 9 }));
            int slot = deleted ? -1 : reserve.Id;
            Check.True(board.Teams[0].MemberCharacNos.SequenceEqual(new int[] { owner.Id, -1, -1, -1 }));
            Check.True(board.Teams[1].MemberCharacNos.SequenceEqual(new int[] { slot, -1, owner.Id, -1 }));
            Check.True(board.Teams[2].MemberCharacNos.SequenceEqual(new int[] { -1, owner.Id, -1, slot }));
            var weekly = await cold.ReadWeeklyAsync(roster.Account, token);
            Check.Equal((byte)1, WeeklyRules.ReadUsage(weekly, week, owner.Id, WeeklyRules.NoblesseBoardFinalDungeonId).EntryUsed);
        }

        await using var db = await fixture.Factory.OpenAsync(token);
        using var sql = db.CreateCommand();
        sql.CommandText = """
            CREATE TRIGGER fail_board_cleanup BEFORE UPDATE ON foundation_state FOR EACH ROW BEGIN
                IF OLD.`key`='client110-noblesse:v1:account:local' THEN
                    SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT='synthetic board cleanup failure';
                END IF;
            END
            """;
        await sql.ExecuteNonQueryAsync(token);
        try
        {
            await Check.ThrowsAsync<LocalEntryPersistenceException>(async () =>
            {
                using var failed = await store.PrepareDeleteCharacterAsync(roster, reserve, token);
            });
        }
        finally
        {
            sql.CommandText = "DROP TRIGGER fail_board_cleanup";
            await sql.ExecuteNonQueryAsync(token);
        }
        await Verify(false);
        using (var abandoned = await store.PrepareDeleteCharacterAsync(roster, reserve, token))
            Check.Equal(owner.Id, abandoned.Proposed.Characters.Single().Id);
        await Verify(false);
        var committed = Commit(await store.PrepareDeleteCharacterAsync(roster, reserve, token));
        Check.Equal(owner.Id, committed.Characters.Single().Id);
        await Verify(true);
    }

    private static async Task DeleteCharacter()
    {
        await using var fixture = await MySqlTestDatabase.CreateAsync();
        await using var lease = await Activate(fixture, 40);
        ILocalEntryStore store = new MySqlStateStore(lease);
        var roster = await Roster(store, Guid.NewGuid());
        roster = Commit(await store.PrepareCreateAsync(roster, "雪山", Template, 100, default));
        roster = Commit(await store.PrepareCreateAsync(roster, "白河", Template, 101, default));
        var target = roster.Characters[1];
        var sibling = roster.Characters[0];

        var selected = Commit(await store.PrepareSaveAsync(roster,
            roster with { Phase = LocalEntryPhase.Selected, Selected = target }, false, default));
        await Check.ThrowsAsync<LocalEntryLeaseException>(async () =>
        {
            using var invalid = await store.PrepareDeleteCharacterAsync(selected, target, default);
        });
        roster = Commit(await store.PrepareSaveAsync(selected,
            selected with { Phase = LocalEntryPhase.CharacterList, Selected = null }, false, default));

        var other = Commit(await store.PrepareLoginAsync(Guid.NewGuid(), "cloud:2", default));
        other = Commit(await store.PrepareSaveAsync(other, other with { Phase = LocalEntryPhase.CharacterList }, false, default));
        await Check.ThrowsAsync<LocalEntryLeaseException>(async () =>
        {
            using var foreign = await store.PrepareDeleteCharacterAsync(other, target, default);
        });

        await using var db = await fixture.Factory.OpenAsync(default);
        using var sql = db.CreateCommand();
        sql.Parameters.AddWithValue("@id", target.Id);
        sql.Parameters.AddWithValue("@sibling", sibling.Id);
        sql.CommandText = """
            INSERT INTO local_guilds(id,name,name_key,master_id,mark,created) VALUES(1,'guild',X'6775696c64',@sibling,1,0);
            INSERT INTO local_character_receipt_appends(character_id,append_no,receipts_json) VALUES(@id,1,X'7b7d')
            """;
        await sql.ExecuteNonQueryAsync();
        await using (var approval = await db.BeginTransactionAsync())
        {
            sql.Transaction = approval;
            sql.CommandText = "INSERT INTO local_guild_members(character_id,guild_id,grade) VALUES(@id,1,1)";
            await sql.ExecuteNonQueryAsync();
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var deleting = store.PrepareDeleteCharacterAsync(roster, target, deadline.Token).AsTask();
            try
            {
                await Task.Delay(100);
                Check.True(!deleting.IsCompleted, "Deletion passed a competing FK holder before guild approval committed");
                await approval.CommitAsync();
                await Check.ThrowsAsync<LocalCharacterDeleteBlockedException>(async () =>
                {
                    using var blocked = await deleting;
                });
            }
            finally
            {
                deadline.Cancel();
                sql.Transaction = null;
            }
        }
        sql.CommandText = """
            DELETE FROM local_guild_members WHERE character_id=@id;
            DELETE FROM local_guilds WHERE id=1;
            CREATE TRIGGER fail_character_delete BEFORE DELETE ON local_entry_characters FOR EACH ROW
            SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT='synthetic character delete failure'
            """;
        await sql.ExecuteNonQueryAsync();
        await Check.ThrowsAsync<LocalEntryPersistenceException>(async () =>
        {
            using var failed = await store.PrepareDeleteCharacterAsync(roster, target, default);
        });
        sql.CommandText = """
            SELECT (SELECT COUNT(*) FROM local_character_receipt_appends WHERE character_id=@id)
                 + (SELECT COUNT(*) FROM local_character_receipts WHERE character_id=@id)
                 + (SELECT COUNT(*) FROM local_name_reservations WHERE character_id=@id)
            """;
        Check.Equal(2L, Convert.ToInt64(await sql.ExecuteScalarAsync()));
        var unchanged = await store.ReadLocalEntryAsync(roster.OwnerGuid, roster.Epoch, default);
        Check.True(unchanged.Characters.Select(character => character.Id).SequenceEqual(new[] { sibling.Id, target.Id }));

        sql.CommandText = """
            DROP TRIGGER fail_character_delete;
            INSERT INTO local_raid_attempts(
                raid_id,character_id,account,raid_type,source_identity,admission_manifest,admission_receipt,runtime_lease,
                retry_policy_json,policy_json,admitted_day_start,admitted_week_start,day_start,week_start,state,credited)
            VALUES(REPEAT('a',32),@id,'local',3,REPEAT('b',64),REPEAT('c',64),'{}',REPEAT('d',32),'{}','{}',100,0,100,0,0,0)
            """;
        await sql.ExecuteNonQueryAsync();
        await Check.ThrowsAsync<LocalCharacterDeleteBlockedException>(async () =>
        {
            using var active = await store.PrepareDeleteCharacterAsync(roster, target, default);
        });
        sql.CommandText = """
            UPDATE local_raid_attempts SET state=2,credited=1 WHERE character_id=@id;
            INSERT INTO local_raid_reward_entitlements(raid_id,character_id,account,pending,entitlement_json)
            VALUES(REPEAT('a',32),@id,'local',1,'{}')
            """;
        await sql.ExecuteNonQueryAsync();
        await Check.ThrowsAsync<LocalCharacterDeleteBlockedException>(async () =>
        {
            using var pending = await store.PrepareDeleteCharacterAsync(roster, target, default);
        });
        sql.CommandText = """
            UPDATE local_raid_reward_entitlements SET pending=0 WHERE character_id=@id;
            INSERT INTO local_raid_bidding_auctions(raid_id,revision,phase,creation_json,auction_json)
            VALUES(REPEAT('a',32),0,1,JSON_OBJECT('Members',JSON_ARRAY(JSON_OBJECT('Uid',@id))),'{}')
            """;
        await sql.ExecuteNonQueryAsync();
        await Check.ThrowsAsync<LocalCharacterDeleteBlockedException>(async () =>
        {
            using var bidding = await store.PrepareDeleteCharacterAsync(roster, target, default);
        });
        sql.CommandText = """
            UPDATE local_raid_bidding_auctions SET phase=3;
            INSERT INTO local_raid_bidding_credits(credit_key,raid_id,character_id,account,kind,gold,claimed,credit_json)
            VALUES('synthetic-credit',REPEAT('a',32),@id,'local',2,5000,0,'{}')
            """;
        await sql.ExecuteNonQueryAsync();
        await Check.ThrowsAsync<LocalCharacterDeleteBlockedException>(async () =>
        {
            using var unclaimed = await store.PrepareDeleteCharacterAsync(roster, target, default);
        });
        sql.CommandText = """
            UPDATE local_raid_bidding_credits SET claimed=1 WHERE character_id=@id;
            INSERT INTO local_raid_phase_reward_credits(character_id,raid_type,stage_index,day_start,raid_id)
            VALUES(@id,3,4,100,REPEAT('a',32));
            INSERT INTO local_raid_shared_currency_credits(
                raid_id,stage_index,character_id,account,item_id,week_start,requested,granted,policy_identity,clip_json)
            VALUES(REPEAT('a',32),4,@id,'local',10308807,0,25,24,REPEAT('e',64),'{}')
            """;
        await sql.ExecuteNonQueryAsync();
        using (var abandoned = await store.PrepareDeleteCharacterAsync(roster, target, default))
            Check.Equal(sibling.Id, abandoned.Proposed.Characters.Single().Id);
        var deleted = Commit(await store.PrepareDeleteCharacterAsync(roster, target, default));
        Check.Equal(sibling.Id, deleted.Characters.Single().Id);
        await Check.ThrowsAsync<LocalEntryLeaseException>(async () =>
        {
            using var duplicate = await store.PrepareDeleteCharacterAsync(roster, target, default);
        });
        sql.CommandText = """
            INSERT INTO local_guilds(id,name,name_key,master_id,mark,created) VALUES(1,'guild',X'6775696c64',@sibling,1,0);
            """;
        await sql.ExecuteNonQueryAsync();
        sql.CommandText = "INSERT INTO local_guild_members(character_id,guild_id,grade) VALUES(@id,1,1)";
        await Check.ThrowsAsync<MySqlException>(async () => await sql.ExecuteNonQueryAsync());
        var relogged = await Roster(store, Guid.NewGuid());
        Check.Equal(sibling.Id, relogged.Characters.Single().Id);
        Check.True(!await store.IsLocalNameAvailableAsync(relogged, target.Name, default));
        sql.CommandText = "UPDATE local_character_id_sequence SET high_water=@sibling WHERE account='local'";
        await sql.ExecuteNonQueryAsync();
        var added = Commit(await store.PrepareCreateAsync(relogged, "长风", Template, 102, default));
        var replacement = added.Characters.Single(character => character.Id != sibling.Id);
        Check.Equal(target.StorageSlot, replacement.StorageSlot);
        Check.True(replacement.Id > target.Id);
        sql.CommandText = """
            SELECT (SELECT COUNT(DISTINCT character_id) FROM local_raid_attempts
                    WHERE account='local' AND raid_type=3 AND admitted_day_start=100),
                   (SELECT SUM(granted) FROM local_raid_shared_currency_credits
                    WHERE account='local' AND week_start=0 AND item_id=10308807),
                   (SELECT SUM(gold) FROM local_raid_bidding_credits WHERE raid_id=REPEAT('a',32)),
                   (SELECT COUNT(*) FROM local_raid_reward_entitlements WHERE character_id=@id AND pending=0),
                   (SELECT COUNT(*) FROM local_raid_phase_reward_credits WHERE character_id=@id)
            """;
        await using var history = await sql.ExecuteReaderAsync();
        Check.True(await history.ReadAsync());
        Check.Equal(1L, history.GetInt64(0));
        Check.Equal(24L, history.GetInt64(1));
        Check.Equal(5000L, history.GetInt64(2));
        Check.Equal(1L, history.GetInt64(3));
        Check.Equal(1L, history.GetInt64(4));
    }
}
