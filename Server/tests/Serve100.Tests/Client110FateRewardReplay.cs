using System.Collections.Immutable;
using Serve100.Game;
using Serve100.Infrastructure.Resources;
using Serve100.Infrastructure.Storage;
using Serve100.Protocol;

namespace Serve100.Tests;

internal static partial class FateRulesTests
{
    private static PvfResourceProvider OpenRestored110Pvf() => new(
        Environment.GetEnvironmentVariable("DNF110_FATE_PVF_PATH")!,
        Environment.GetEnvironmentVariable("DNF110_PROFILE_PATH") ?? Path.Combine(AppContext.BaseDirectory,"Data","Client110Profile.json"),
        budgetPolicy:ResourceBudgetPolicy.Client110);

    // Both MySQL cases use the same immutable PVF snapshot. Every session, database
    // and gameplay document is owned by its individual fixture.
    private static readonly Lazy<LocalFateDefinition> Restored110 = new(() =>
    {
        using var provider=OpenRestored110Pvf();
        var catalog=new LocalFateCatalog(provider);
        Check.Equal(1,catalog.Prepare());
        return catalog.Definition!;
    });

    private static LocalFateDefinition Restored110Definition()=>Restored110.Value;

    private static ICommandExecutor Client110IntroductionOwner(MySqlStateStore store,LocalFateDefinition definition,
        ILocalQuestCatalog quests)
    {
        var towns=new LocalFateTownRoutes(TownEpisodeTests.Catalog(),new Catalog(definition));
        var progression=new LocalGameplayRulesTests.ProgressionCatalog(110);
        var entry=new LocalEntryExecutor(store,new LocalEntryTests.SyntheticTemplates(),towns,quests,progression:progression);
        return new LocalQuestsExecutor(store,quests,progression,_=>null,entry,towns,clock:()=>FirstDay);
    }

    private static async Task Client110RewardReplay()
    {
        var definition=Restored110Definition();
        using var provider=OpenRestored110Pvf();
        var quests=new LocalQuestCatalog(provider){Client110Fate=new Catalog(definition)};
        Check.Equal(2,quests.Prepare([8884,8885]));
        await using var fixture=await Fixture.Create(definition,introductions:quests);
        async Task Quest(SessionCommand command,LocalGameplayStatus expected)
        {
            var effect=await fixture.Session.SubmitAsync(command);
            var outcome=(LocalGameplayOutcome)effect.Outcome!;
            Check.True(outcome.Result==expected,$"{command.GetType().Name} expected {expected}, got {outcome.Result}: {outcome.Reason}");
        }
        async Task Travel(LocalEntryStatus expected)
        {
            var camp=definition.Town.Camp;
            var change=new LocalTownChangeCommand(camp.Town,0,camp.X,camp.Y,camp.Direction,38,1)
                {NativeNpc=true,TargetNpcId=definition.Town.CampNpc};
            var effect=await fixture.Session.SubmitAsync(change);
            Check.Equal(expected,((LocalEntryOutcome)effect.Outcome!).Status);
        }

        Check.Equal((byte)110,fixture.Character.Level);
        long gold=fixture.Assets.Gold;
        await Travel(LocalEntryStatus.Invalid);
        await Quest(new LocalQuestAcceptCommand(8885),LocalGameplayStatus.Rejected);
        await Quest(new LocalQuestAcceptCommand(8884),LocalGameplayStatus.Accepted);
        await Quest(new LocalQuestTriggerCommand(8884,0,0),LocalGameplayStatus.Progressed);
        await Quest(new LocalQuestCompleteCommand(8884),LocalGameplayStatus.Completed);
        await Quest(new LocalQuestAcceptCommand(8885),LocalGameplayStatus.Accepted);
        await Quest(new LocalQuestTriggerCommand(8885,0,0),LocalGameplayStatus.Rejected);
        await Travel(LocalEntryStatus.TownAreaChanged);
        await Quest(new LocalQuestTriggerCommand(8885,0,0),LocalGameplayStatus.Progressed);
        await Quest(new LocalQuestCompleteCommand(8885),LocalGameplayStatus.Completed);
        Check.Equal(gold+200,fixture.Assets.Gold);
        Check.True(fixture.Account.Adventure.AccountClearedQuests.IsSupersetOf(new ushort[]{8884,8885}));
        var initial=fixture.Character.Gameplay.Progression;

        var skill=definition.ShopPrices.Keys.First(p=>p.Job==fixture.Character.Job && p.Kind==1);
        var report=new LocalFateAbilityReportCommand(1,checked((uint)skill.Product),
            new PacketWriter().U32(0).U32(1).I32(skill.Product).Bytes().ToImmutableArray());
        var result=new LocalFateResultCommand([1,0,0,0,0,0,0,0]);
        var exit=new LocalFateResultExitCommand(1,2,[1,2,1]);
        await fixture.Expect(report,LocalFateStatus.Rejected);
        await fixture.Enter();
        Check.Equal((byte)110,fixture.Run.RewardLevel);
        await fixture.Expect(new LocalDungeonFreeCardCommand(),LocalFateStatus.Rejected);
        await fixture.Expect(new LocalDungeonPaidCardCommand(0,[]),LocalFateStatus.Rejected);
        await fixture.Expect(Shop(skill.Product,1,100),LocalFateStatus.Rejected);
        await fixture.Expect(Node(0,14),LocalFateStatus.Rejected);

        // Zero entropy chooses grid 0, preset 0. Follow a verified branch
        // containing the event shop (8), recovery (12) and the boss (14).
        int expectedPoints=0;
        for(int phase=0;phase<5;phase++)
        {
            foreach(int node in new[]{0,1,4,8,12,14})
            {
                var step=Node(phase,node);
                step=step with {CompleteBody=step.CompleteBody[..19]};
                await fixture.Expect(step,LocalFateStatus.Node);
                if(phase==0 && node==8)
                {
                    long revision=fixture.Character.Revision;
                    await fixture.Expect(report,LocalFateStatus.AbilityReported);
                    await fixture.Expect(report,LocalFateStatus.AbilityReported);
                    await fixture.Expect(report with {ReportedId=report.ReportedId+1},LocalFateStatus.Rejected);
                    await fixture.Expect(Shop(skill.Product,1,99),LocalFateStatus.Rejected);
                    await fixture.Expect(Shop(skill.Product,1,100),LocalFateStatus.Shop);
                    Check.Equal(revision,fixture.Character.Revision);
                    Check.Equal(gold+200,fixture.Assets.Gold);
                }
                if(node==14)await fixture.Expect(step,LocalFateStatus.NodeReplay);
            }
            expectedPoints+=530+135*phase;
            var run=fixture.Character.Gameplay.Fate.Run!;
            Check.Equal(Math.Min(definition.PointLimit,expectedPoints),run.EarnedPoints);
            Check.Equal(phase+1,run.CompletedPhases.Count);
            Check.Equal(phase+1,run.PendingRewards.Length);
            Check.True(fixture.Character.Gameplay.Mailbox.Mails.IsEmpty);
            if(phase==0)
            {
                await fixture.Expect(result,LocalFateStatus.Result);
                Check.False(fixture.Character.Gameplay.Fate.Run!.Settled);
                Check.False(fixture.Session.Snapshot.Get<LocalFateState>()!.ResultSent);
                await fixture.Expect(exit,LocalFateStatus.Rejected);
            }
        }
        fixture.Faults.Next=Fault.KnownRollback;
        await fixture.Expect(result,LocalFateStatus.PersistenceFailure);
        Check.True(fixture.Character.Gameplay.Mailbox.Mails.IsEmpty && fixture.Character.Gameplay.Fate.DailyClaims.IsEmpty);
        await fixture.Expect(result,LocalFateStatus.Result);
        Check.True(fixture.Session.Snapshot.Get<LocalFateState>()!.ResultSent);
        var profile=fixture.Character.Gameplay.Fate;
        Check.Equal(1,profile.FullClears);
        Check.Equal(5,profile.DailyClaims.Count);
        Check.Equal(5,profile.Run!.DeliveredRewards.Length);
        Check.Equal(30,profile.Run.CompletedNodes.Count);
        Check.Equal(1,profile.StoryCount);
        var items=fixture.Character.Gameplay.Mailbox.Mails.Select(m=>m.Attachments.Single().Asset)
            .OrderBy(item=>item.Template.TemplateId).ToArray();
        Check.True(items.Select(item=>item.Template.TemplateId).SequenceEqual(new uint[]{490023499,490023500,490023501,490023502,490023503}));
        Check.True(items.All(item=>item.Count==1 && item.InstanceId!=Guid.Empty));
        var ids=items.Select(item=>item.InstanceId).ToHashSet();
        Check.Equal(5,ids.Count);
        long settled=fixture.Character.Revision;
        await fixture.Expect(report,LocalFateStatus.Rejected);
        await fixture.Expect(result,LocalFateStatus.ResultReplay);
        await fixture.Expect(result with {CompleteBody=[2,0,0,0,0,0,0,0]},LocalFateStatus.Rejected);
        Check.Equal(settled,fixture.Character.Revision);
        await fixture.Expect(exit,LocalFateStatus.Returned);
        await fixture.Expect(exit,LocalFateStatus.ReturnReplay);
        Check.Equal(LocalDungeonPhase.Idle,fixture.Run.Phase);

        await using var retry=await Fixture.Create(definition,fixture.Database);
        Check.Equal(profile,retry.Character.Gameplay.Fate);
        await retry.Enter();
        foreach(int node in new[]{0,1,4,8,12,14})await retry.Node(0,node);
        var death=new LocalFateDeathCommand(100,200,0,[100,0,200,0]){Client110=true};
        await retry.Expect(death with {Client110=false},LocalFateStatus.Rejected);
        await retry.Expect(death with {X=101},LocalFateStatus.Rejected);
        await retry.Expect(death,LocalFateStatus.Dead);
        await retry.Expect(death,LocalFateStatus.DeathReplay);
        Check.Equal(0u,retry.Character.Gameplay.Progression.Hp);
        await retry.Expect(report,LocalFateStatus.Rejected);
        await retry.Expect(Node(1,0),LocalFateStatus.Rejected);
        await retry.Expect(result,LocalFateStatus.Result);
        await retry.Expect(result,LocalFateStatus.ResultReplay);
        Check.True(retry.Character.Gameplay.Fate.Run!.DeliveredRewards.IsEmpty);
        await retry.Expect(new LocalFateResultExitCommand(2,2,[2,2,1]),LocalFateStatus.ResultExitPreview);
        await retry.Expect(exit,LocalFateStatus.Returned);
        await retry.Expect(exit,LocalFateStatus.ReturnReplay);
        var durable=await retry.Store.ReadLocalEntryAsync(retry.Account.OwnerGuid,retry.Account.Epoch,default);
        var saved=durable.Selected!;
        Check.Equal(LocalDungeonPhase.Idle,retry.Run.Phase);
        Check.Equal(definition.Town.Camp,LocalTownRules.Point(saved));
        Check.True(saved.Gameplay.Fate.Run is {Dead:true,Settled:true,CompletedPhases.Count:1});
        Check.Equal(initial,saved.Gameplay.Progression);
        Check.Equal(1,saved.Gameplay.Fate.FullClears);
        Check.True(saved.Gameplay.Fate.DailyClaims.SetEquals(profile.DailyClaims));
        Check.Equal(5,saved.Gameplay.Mailbox.Mails.Length);
        Check.True(ids.SetEquals(saved.Gameplay.Mailbox.Mails.Select(m=>m.Attachments.Single().Asset.InstanceId)));
        Check.Equal(gold+200,(await retry.Store.ReadAssetsAsync(durable,default)).Gold);
    }
}
