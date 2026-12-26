using System.Collections.Immutable;
using System.Reflection;
using MySqlConnector;
using Serve100.Game;
using Serve100.Infrastructure.Storage;

namespace Serve100.Tests;

internal static partial class MySqlRaidTests
{
    private static async Task Admission()
    {
        foreach(int count in new[]{4,16})
        {
            await using var f=await Fixture.Create(count);
            using(var write=await f.Store.PrepareSharedRaidAdmissionAsync(f.Request,default))
            {Check.Equal(count,write.Members.Length);await f.AssertUnchanged();write.Commit();}
            Check.Equal((long)count,f.Scalar("SELECT COUNT(*) FROM local_raid_attempts"));
            using(var replay=await f.Store.PrepareSharedRaidAdmissionAsync(f.Request,default))
            {Check.True(replay.Replay);Check.True(replay.Members.All(m=>m.Assets.Items.Single().Count==2));replay.Commit();}
            Check.True(await f.Store.ReadCommittedAdmissionAsync(f.Request,default) is not null);
        }
    }
    private static async Task Rollback()
    {
        await using var f=await Fixture.Create(4);
        using(await f.Store.PrepareSharedRaidAdmissionAsync(f.Request,default)) { }
        await f.AssertUnchanged();Check.Equal(0L,f.Scalar("SELECT COUNT(*) FROM local_raid_attempts"));
        f.Sql($"CREATE TRIGGER fail_raid BEFORE UPDATE ON local_entry_characters FOR EACH ROW BEGIN IF OLD.id={f.Request.Members[^1].Identity.Uid} THEN SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT='synthetic final member failure'; END IF; END");
        try{await Check.ThrowsAsync<LocalEntryPersistenceException>(async()=>{using var bad=await f.Store.PrepareSharedRaidAdmissionAsync(f.Request,default);});}
        finally{f.Sql("DROP TRIGGER fail_raid");}
        await f.AssertUnchanged();Check.Equal(0L,f.Scalar("SELECT COUNT(*) FROM local_raid_attempts"));
        using var cancel=new CancellationTokenSource();
        using(var write=await f.Store.PrepareSharedRaidAdmissionAsync(f.Request,cancel.Token))
        {cancel.Cancel();Check.Throws<OperationCanceledException>(()=>write.Commit());}
        await f.AssertUnchanged();Check.Equal(0L,f.Scalar("SELECT COUNT(*) FROM local_raid_attempts"));
    }
    private static MySqlWriteTransaction Transaction(object prepared)
    {
        for(Type? type=prepared.GetType();type is not null;type=type.BaseType)
            foreach(var field in type.GetFields(BindingFlags.Instance|BindingFlags.Public|BindingFlags.NonPublic))
            {
                var value=field.GetValue(prepared);
                if(value is MySqlWriteTransaction write)return write;
                if(value is IPreparedLocalAssetsWrite or IPreparedLocalRaidSharedAdmissionWrite)return Transaction(value);
            }
        throw new InvalidOperationException("Prepared handle has no actual MySQL transaction");
    }
    private static async Task UnknownCommit()
    {
        await using var f=await Fixture.Create(4);
        using var write=await f.Store.PrepareSharedRaidAdmissionAsync(f.Request,default);
        var actual=Transaction(write);actual.Transaction.Commit();Exception? observed=null;
        try{write.Commit();}catch(Exception error){observed=error;}
        Check.True(observed is not null&&observed is not LocalEntryPersistenceException);
        Check.True(ReferenceEquals(observed,typeof(MySqlWriteTransaction).GetField("_commitFailure",BindingFlags.Instance|BindingFlags.NonPublic)!.GetValue(actual)));
        write.Dispose();
        foreach(var member in f.Request.Members)
        {using var takeover=await f.Store.PrepareLoginAsync(Guid.NewGuid(),member.Identity.Account,default);takeover.Commit();}
        Check.True(await f.Store.ReadCommittedAdmissionAsync(f.Request,default) is not null);
        await Check.ThrowsAsync<LocalEntryLeaseException>(async()=>{await f.Store.ReadSharedRaidAdmissionAsync(f.Request,default);});
        Check.Equal(4L,f.Scalar("SELECT COUNT(*) FROM local_raid_attempts WHERE state=0"));
    }
    private static async Task HardSirocoWeekly()
    {
        var catalog = Client110ChnWeeklyMissionTests.RealCatalog.Value;
        var weekly = catalog is null ? Client110ChnWeeklyMissionTests.RaidCatalog() : catalog with { HardSirocoEnabled = true };
        await using var f = await Fixture.Create(3, twoStages: true, weekly: weekly);
        var runtime = await CommittedRewardRuntime(f);
        var members = f.Request.Members;
        var phaseClears = members.ToImmutableDictionary(m => m.Identity.Uid, _ => 2u);
        var counters = runtime.Participation with
        {
            PhaseClears = runtime.Participation.PhaseClears.SetItem(0, phaseClears)
        };
        runtime = runtime with { Participation = counters,
            CompletedPhases = runtime.CompletedPhases.SetItem(0, runtime.CompletedPhases[0] with { Participation = counters }) };
        async Task AssertProgress(bool committed)
        {
            var cold = new MySqlStateStore(f.Lease);
            foreach (var member in members)
            {
                var state = (await cold.ReadClient110ChnWeeklyMissionAsync(member.ExpectedAccount, default))!;
                bool credited = committed && member.Identity.Uid != members[^1].Identity.Uid;
                var slot = state.FindCharacter(member.Identity.Uid)!.Slots[2];
                Check.Equal(credited, slot.IsCleared);
                Check.Equal((ushort)(credited ? 1 : 0), slot.Progress);
                Check.Equal(credited ? 2L : 1L, state.OperationSequence);
            }
        }
        using (var first = await f.Store.PrepareSharedRaidCompletionAsync(new(runtime, 0), default)) first.Commit();
        await AssertProgress(false);
        var firstPhase = runtime.CompletedPhases[0];
        // All three qualified for phase 0. In phase 1 only two reach the required two clears.
        var finalCounts = counters with
        {
            PhaseClears = counters.PhaseClears.Add(1, phaseClears.SetItem(members[^1].Identity.Uid, 1))
        };
        var finalPhase = firstPhase with
        {
            Participation = finalCounts,
            Stage = firstPhase.Stage with { Scope = firstPhase.Stage.Scope with { StageIndex = 1, PhaseGeneration = 2 } },
            CompletedAt = firstPhase.CompletedAt.AddMinutes(1)
        };
        runtime = runtime with { Participation = finalCounts, CompletedPhases = runtime.CompletedPhases.Add(1, finalPhase) };
        f.Sql($"CREATE TRIGGER fail_weekly BEFORE INSERT ON local_raid_reward_entitlements FOR EACH ROW BEGIN IF NEW.character_id={members[^1].Identity.Uid} THEN SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT='last participant failure'; END IF; END");
        try { await Check.ThrowsAsync<LocalEntryPersistenceException>(async () =>
            { using var bad = await f.Store.PrepareSharedRaidCompletionAsync(new(runtime, 1), default); }); }
        finally { f.Sql("DROP TRIGGER fail_weekly"); }
        await AssertProgress(false);
        using (var committed = await f.Store.PrepareSharedRaidCompletionAsync(new(runtime, 1), default))
        {
            Check.True(committed.Completion is { Mode: LocalRaidMode.Hard, StageIndex: 1 });
            Check.True(committed.Completion.Members.Single(m => m.Member.Uid == members[^1].Identity.Uid)
                is { ClearCount: 1, Eligible: false });
            committed.Commit();
        }
        await AssertProgress(true);
        using (var replay = await f.Store.PrepareSharedRaidCompletionAsync(new(runtime, 1), default))
        { Check.True(replay.Replay); replay.Commit(); }
        await AssertProgress(true);
        if (catalog is not null)
            await VerifyWeeklyReward(f, members[0], weekly, finalPhase.CompletedAt);
    }

    // Exercise the four real weekly rewards and the claim transaction after the raid has committed.
    private static async Task VerifyWeeklyReward(Fixture f, LocalRaidSharedAdmissionMember member,
        Client110ChnWeeklyMissionCatalogData weekly, DateTimeOffset now)
    {
        var current = await Refresh(f, member);
        var account = current.ExpectedAccount;
        var assets = current.BeforeAssets;
        var state = (await f.Store.ReadClient110ChnWeeklyMissionAsync(account, default))!;
        var claim = new Client110ChnWeeklyMissionCommand(0, Client110ChnWeeklyMissionOperation.ClaimReward);
        Client110ChnWeeklyMissionPlan? Plan(Client110ChnWeeklyMissionCommand command) =>
            Client110ChnWeeklyMissionRules.Plan(command, account, assets, state, weekly, null, now).Plan;
        Check.True(Plan(claim) is null);
        // Dark Temple advances both 26 and 35. Then finish Exile (36) and the remaining proper clears (35).
        foreach (uint id in Enumerable.Repeat(100000179u, 12).Concat(Enumerable.Repeat(100000386u, 2))
            .Concat(Enumerable.Repeat(100002950u, 10)))
        {
            var plan = Plan(new(0, Client110ChnWeeklyMissionOperation.RecordDungeonClear, DungeonId: id))!;
            using var saved = await f.Store.PrepareClient110ChnWeeklyMissionAsync(account, assets, plan, default);
            saved.Commit();
            (account, assets, state) = (saved.ProposedAccount, saved.ProposedAssets, plan.Next);
        }

        var reward = Plan(claim)!;
        Check.True(reward.MailDelivered);
        using (var rolledBack = await f.Store.PrepareClient110ChnWeeklyMissionAsync(account, assets, reward, default)) { }
        var cold = new MySqlStateStore(f.Lease);
        Check.True((await cold.ReadLocalEntryAsync(account.OwnerGuid, account.Epoch, default)).Selected!.Gameplay.Mailbox.Mails.IsEmpty);
        Check.True(Client110ChnWeeklyMissionRules.SameState(state, (await cold.ReadClient110ChnWeeklyMissionAsync(account, default))!));
        using (var committed = await f.Store.PrepareClient110ChnWeeklyMissionAsync(account, assets, reward, default))
            committed.Commit();
        account = await cold.ReadLocalEntryAsync(account.OwnerGuid, account.Epoch, default);
        assets = await cold.ReadAssetsAsync(account, default);
        state = (await cold.ReadClient110ChnWeeklyMissionAsync(account, default))!;
        var mails = account.Selected!.Gameplay.Mailbox.Mails;
        Check.Equal(4, mails.Length);
        Check.Equal(1, mails.Count(m => m.Attachments.Single().Asset.Template.TemplateId == 490018344));
        Check.True(state.FindCharacter(member.Identity.Uid)!.IsRewarded);
        Check.True(Plan(claim) is null);
    }

    private static async Task CompletionAndClaim()
    {
        await using var f=await Fixture.Create(4);var runtime=await CommittedRewardRuntime(f);
        f.Sql($"CREATE TRIGGER fail_raid_reward BEFORE INSERT ON local_raid_reward_entitlements FOR EACH ROW BEGIN IF NEW.character_id={f.Request.Members[^1].Identity.Uid} THEN SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT='synthetic last entitlement failure'; END IF; END");
        try{await Check.ThrowsAsync<LocalEntryPersistenceException>(async()=>{using var bad=await f.Store.PrepareSharedRaidCompletionAsync(new(runtime,0),default);});}
        finally{f.Sql("DROP TRIGGER fail_raid_reward");}
        Check.Equal(0L,f.Scalar("SELECT COUNT(*) FROM local_raid_completions"));
        Check.Equal(0L,f.Scalar("SELECT COUNT(*) FROM local_raid_reward_entitlements"));
        Check.Equal(0L,f.Scalar("SELECT COUNT(*) FROM local_raid_phase_reward_credits"));
        using(var complete=await f.Store.PrepareSharedRaidCompletionAsync(new(runtime,0),default))complete.Commit();
        using(var replay=await f.Store.PrepareSharedRaidCompletionAsync(new(runtime,0),default)){Check.True(replay.Replay);replay.Commit();}
        var member=f.Request.Members[0];var account=await f.Store.ReadLocalEntryAsync(member.Identity.OwnerGuid,member.Identity.Epoch,default);
        var assets=await f.Store.ReadAssetsAsync(account,default);var entitlement=(await f.Store.ReadSharedRaidRewardsAsync(account,default)).Single();
        Check.True(await f.Store.HasPendingRaidRewardAsync(account,default));
        var claim=LocalRaidRewardRules.Claim(account,assets,entitlement,0);
        using(var prepared=await f.Store.PrepareSharedRaidRewardClaimAsync(claim,default))
        {prepared.Commit();account=prepared.ProposedAccount;assets=prepared.ProposedAssets;}
        Check.True(assets.Receipts[claim.ReceiptKey].Grants.All(grant=>grant.InstanceId!=Guid.Empty));
        Check.Equal(0,(await f.Store.ReadSharedRaidRewardsAsync(account,default)).Length);
        Check.True(!await f.Store.HasPendingRaidRewardAsync(account,default));
        var prior=assets;entitlement=entitlement with {ClaimedPhases=entitlement.ClaimedPhases.Add(0)};
        using var repeat=await f.Store.PrepareSharedRaidRewardClaimAsync(LocalRaidRewardRules.Claim(account,assets,entitlement,0),default);
        Check.True(LocalItemRules.SameAssets(prior,repeat.ProposedAssets));repeat.Commit();
    }
    private static async Task Recovery(bool weeklyTicket)
    {
        await using var f=await Fixture.Create(4,weeklyTicket:weeklyTicket);
        using(var write=await f.Store.PrepareSharedRaidAdmissionAsync(f.Request,default))write.Commit();
        long old=f.Lease.Generation;await f.Lease.DisposeAsync();
        await using var next=await MySqlWriteLease.AcquireAsync(f.Database.Factory,await DatabaseId(f),default);
        Check.True(next.Generation>old);var cold=new MySqlStateStore(next);cold.BindRaidRewardCatalog(f.Rewards);
        await Check.ThrowsAsync<InvalidOperationException>(async()=>{using var blocked=await cold.PrepareSharedRaidAdmissionAsync(f.Request,default);});
        var recovered=await cold.RecoverSharedRaidAttemptsAsync();Check.Equal(1,recovered.Raids);Check.Equal(4,recovered.Members);
        Check.Equal(4L,f.Scalar("SELECT COUNT(*) FROM local_raid_attempts WHERE state=1"));
        Check.Equal(4L,f.Scalar("SELECT COUNT(*) FROM local_raid_reward_entitlements WHERE pending=1"));
        Check.Equal(0,(await cold.RecoverSharedRaidAttemptsAsync()).Raids);
        Check.True(await cold.ReadCommittedAdmissionAsync(f.Request,default) is not null);
        foreach(var member in f.Request.Members)
        {var account=await cold.ReadLocalEntryAsync(member.Identity.OwnerGuid,member.Identity.Epoch,default);Check.Equal(2U,(await cold.ReadAssetsAsync(account,default)).Items.Single().Count);}
    }
    private static async Task<Guid> DatabaseId(Fixture f)
    {await using var db=await f.Database.Factory.OpenAsync(default);return(await MySqlSchemaMigrations.ReadStateAsync(db,null,"",default))!.DatabaseId;}
    private static async Task BrokenRecovery()
    {
        await using var f=await Fixture.Create(2);
        using(var write=await f.Store.PrepareSharedRaidAdmissionAsync(f.Request,default))write.Commit();
        f.Sql($"DELETE FROM local_character_receipt_appends WHERE character_id={f.Request.Members[^1].Identity.Uid}");
        await f.Lease.DisposeAsync();await using var next=await MySqlWriteLease.AcquireAsync(f.Database.Factory,await DatabaseId(f),default);
        var cold=new MySqlStateStore(next);cold.BindRaidRewardCatalog(f.Rewards);
        await Check.ThrowsAsync<InvalidDataException>(async()=>{await cold.RecoverSharedRaidAttemptsAsync();});
        Check.Equal(2L,f.Scalar("SELECT COUNT(*) FROM local_raid_attempts WHERE state=0"));
        Check.Equal(0L,f.Scalar("SELECT COUNT(*) FROM local_raid_reward_entitlements"));
        await Check.ThrowsAsync<InvalidOperationException>(async()=>{using var blocked=await cold.PrepareSharedRaidAdmissionAsync(f.Request,default);});
    }
    private static async Task PendingPages()
    {
        await using var f=await Fixture.Create(1);var runtime=await CommittedRewardRuntime(f,clear:false);
        using(var close=await f.Store.PrepareSharedRaidFailureAsync(runtime,default))close.Commit();
        var member=f.Request.Members[0];var account=await f.Store.ReadLocalEntryAsync(member.Identity.OwnerGuid,member.Identity.Epoch,default);
        var entitlement=(await f.Store.ReadSharedRaidRewardsAsync(account,default)).Single();
        using(var db=await f.Database.Factory.OpenAsync(default))
        {
            for(int i=1;i<=65;i++)
            {
                Guid raid=Guid.ParseExact(i.ToString("x32"),"N");using var seed=db.CreateCommand();
                seed.CommandText="""
                    INSERT INTO local_raid_attempts SELECT @raid,character_id,account,raid_type,source_identity,admission_manifest,
                        admission_receipt,runtime_lease,retry_policy_json,retry_grant_json,policy_json,admitted_day_start,
                        admitted_week_start,day_start,week_start,state,credited,close_manifest FROM local_raid_attempts WHERE raid_id=@old;
                    INSERT INTO local_raid_reward_entitlements(raid_id,character_id,account,pending,entitlement_json)
                        VALUES(@raid,@uid,@account,1,@json)
                    """;
                seed.Parameters.AddWithValue("@raid",raid.ToString("N"));seed.Parameters.AddWithValue("@old",runtime.RaidId.ToString("N"));
                seed.Parameters.AddWithValue("@uid",member.Identity.Uid);seed.Parameters.AddWithValue("@account",account.Account);
                seed.Parameters.AddWithValue("@json",LocalRaidRewardRules.Freeze(entitlement with {RaidId=raid}));await seed.ExecuteNonQueryAsync();
            }
        }
        var first=await f.Store.ReadSharedRaidRewardsPageAsync(account,null,default);Check.Equal(64,first.Length);
        var tail=await f.Store.ReadSharedRaidRewardsPageAsync(account,first[^1].RaidId,default);Check.Equal(2,tail.Length);
        Check.Equal(66,first.Concat(tail).Select(row=>row.RaidId).Distinct().Count());
        using(var takeover=await f.Store.PrepareLoginAsync(Guid.NewGuid(),account.Account,default))takeover.Commit();
        await Check.ThrowsAsync<LocalEntryLeaseException>(async()=>{await f.Store.HasPendingRaidRewardAsync(account,default);});
        await Check.ThrowsAsync<LocalEntryLeaseException>(async()=>{await f.Store.ReadSharedRaidRewardsPageAsync(account,null,default);});
    }
}
