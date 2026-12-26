using System.Collections.Immutable;
using Serve100.Game;
using Serve100.Host;
using Serve100.Infrastructure.Resources;
using Serve100.Protocol;

namespace Serve100.Tests;

internal static class Client110RemodelUpgradeTests
{
    private const uint Source=100051047,Output=100051066,Material=10319636;

    internal static IEnumerable<(string,Func<Task>)> Cases()
    {
        yield return ("110CN C1856 native slot, source, output, invalid flags and duplicate upgrade costs",Wire);
        if(Environment.GetEnvironmentVariable("DNF110_PVF_PATH") is {Length:>0} path&&
            Environment.GetEnvironmentVariable("DNF110_PROFILE_PATH") is {Length:>0} profile)
            yield return ("110CN C1856 real group 5 recipes, selection, debit, rollback and preservation",()=>Real(path,profile));
    }

    internal static IEnumerable<(string,Func<Task>)> FullCases()
    {
        if(Environment.GetEnvironmentVariable("DNF110_PVF_PATH") is {Length:>0} path&&
            Environment.GetEnvironmentVariable("DNF110_PROFILE_PATH") is {Length:>0} profile)
            yield return ("110CN C1856 MySQL same-instance upgrade rollback, exact price, cold read and C1854",()=>Storage(path,profile));
    }

    private sealed class Bootstrap : ICommandExecutor
    {
        public QuestCinematicTests.Fixture Fixture { get; set; } = null!;
        public ICommandExecutor Executor { get; set; } = null!;
        public ValueTask<CommandEffect> ExecuteAsync(SessionCommand command,CommandContext context,CancellationToken token)
            => command is ObserveFrameCommand { Name: "UpgradeBootstrap" }
                ? ValueTask.FromResult(new CommandEffect("UpgradeBootstrap",
                    new LocalSocialOutcome("Seeded",[Fixture.Account,Fixture.Assets,Fixture.Replay])))
                : Executor.ExecuteAsync(command,context,token);
    }

    private static async Task Storage(string path,string profile)
    {
        using var p=new PvfResourceProvider(path,profile,budgetPolicy:ResourceBudgetPolicy.Client110);
        var commerce=new LocalCommerceCatalog(p);
        commerce.Prepare();
        var c=new LocalEquipmentCraftCatalog(p,commerce);c.Prepare([Source,Material]);
        var templates=new LocalPvfItemTemplates(p);templates.Prepare([Source,Material,Output]);
        var bootstrap=new Bootstrap();
        await using var session=new GameSession(8,bootstrap);
        await using var f=await QuestCinematicTests.Fixture.CreateMySql(session.Id);
        bootstrap.Fixture=f;
        bootstrap.Executor=new LocalEquipmentCraftExecutor(f.AssetsStore,c,templates,f.Executor());
        await f.Save(f.Account.Selected! with {Level=110});
        await f.Position(85,1,200,200);
        var source=templates.Get(Source)!;
        var seed=LocalAssetMutations.PlanChange(f.Account,f.Assets,[],[new LocalAssetGrant(source,1,new(123457,source.MaximumDurability)),
            new LocalAssetGrant(templates.Get(Material)!,330,new(0,0))],new(Gold:2000000));
        using(var write=await f.AssetsStore.PrepareGameplayChangeAsync(f.Account,f.Assets,f.Account.Selected!,seed,default))
        {write.Commit();f.Account=write.ProposedAccount;f.Assets=write.ProposedAssets;}
        var before=f.Assets;
        var gear=LocalItemRules.All(before).Single(row=>row.Template.TemplateId==Source);
        var command=new LocalEquipmentCraftCommand(1,LocalEquipmentCraftMethod.RemodelUpgrade,0,gear.Slot,Source,Selection:(int)Output);
        var plan=LocalEquipmentCraftRules.Plan(f.Account,before,command,c,templates,0);
        await Check.ThrowsAsync<InvalidDataException>(async()=>
        {using var ignored=await f.AssetsStore.PrepareGameplayChangeAsync(f.Account,before,f.Account.Selected!,plan.Assets,default);});
        await Check.ThrowsAsync<InvalidDataException>(async()=>
        {using var ignored=await f.AssetsStore.PrepareEquipmentCraftAsync(f.Account,before,plan.Assets with {Gold=plan.Assets.Gold+1},c,templates,default);});
        using(await f.AssetsStore.PrepareEquipmentCraftAsync(f.Account,before,plan.Assets,c,templates,default)){}
        Check.True(LocalItemRules.SameAssets(before,await f.AssetsStore.ReadAssetsAsync(f.Account,default)));
        await session.SubmitAsync(new ObserveFrameCommand("UpgradeBootstrap"));
        var handler=Client110FestivalItemsModule.BuildCommandHandlers(Client110FestivalCatalog.Empty,null,
            ()=>DateTimeOffset.UtcNow)[1856];
        var replies=new List<WirePacket>();
        var context=new RouteContext(session,(bytes,_)=>
        {
            replies.Add(PacketCodec.Decode(bytes,TransportKind.Game,PacketDirection.ServerToClient));
            return ValueTask.CompletedTask;
        },(_,_)=>ValueTask.CompletedTask){Client110Bridge=true};
        var body=new PacketWriter(16).U16(gear.Slot).U32(Source).U8(0).U8(1).U8(0).U8(0).U8(1).U32(Output).U8(0).Bytes();
        var packet=new WirePacket(TransportKind.Game,PacketDirection.ClientToServer,1,1856,1,false,body,[]);
        await handler.HandleAsync(packet,context with {NativeRequestIsNew=false},default);
        Check.True(replies.Count==1&&replies[0].Opcode==1856&&replies[0].Body[0]==0);
        replies.Clear();
        var resultWire=await handler.HandleAsync(packet,context with {NativeRequestIsNew=true},default);
        Check.Equal("Client110RemodelUpgraded",resultWire.Outcome);
        f.Sync(session);
        Check.True(replies.Count==2&&replies[0].Opcode==13&&replies[1].Opcode==1856);
        Check.Bytes(Client110AssetsSkillsModule.OrdinaryBagPacket110(f.Assets),replies[0].Body);
        Check.Bytes(Client110RemodelUpgradePackets.Accepted(gear.Slot,Output),replies[1].Body);
        var cold=await f.ColdMySqlStoreAsync();
        var loaded=await cold.ReadAssetsAsync(f.Account,default);
        Check.True(LocalItemRules.SameAssets(f.Assets,loaded));
        Check.Equal(before.Gold-1500000,loaded.Gold);
        Check.Equal(13u,LocalItemRules.All(loaded).Single(row=>row.Template.TemplateId==Material).Count);
        var result=LocalItemRules.All(loaded).Single(row=>row.InstanceId==gear.InstanceId);
        Check.Equal(Output,result.Template.TemplateId);
        Check.Equal(gear.Slot,result.Slot);
        Check.Throws<InvalidDataException>(()=>LocalEquipmentCraftRules.Plan(f.Account,loaded,command,c,templates,0));
        var roll=new LocalEquipmentCraftCommand(2,LocalEquipmentCraftMethod.Selection,0,gear.Slot,Output)
            {SelectionRolls=new(0,0,0,0)};
        var rolled=LocalEquipmentCraftRules.Plan(f.Account,loaded,roll,c,templates,0);
        Check.True(rolled.Result.SelectionResult is {Pending:true,Candidate:not null});
        Check.Equal(loaded.Gold-20000,rolled.Assets.Gold);
        Check.Equal(3u,LocalItemRules.All(rolled.Assets).Single(row=>row.Template.TemplateId==Material).Count);
    }

    private static Task Wire()
    {
        var body=new PacketWriter(16).U16(9).U32(Source).U8(0).U8(1).U8(4).U8(0).U8(1).U32(Output).U8(0).Bytes();
        Check.Equal(((ushort)9,Source,Output),Client110RemodelUpgradePackets.Read(body));
        Check.Bytes(new PacketWriter().U8(1).U16(9).U32(Output).Bytes(),Client110RemodelUpgradePackets.Accepted(9,Output));
        foreach(int index in new[]{6,7,10,15})
        {
            var invalid=body.ToArray();invalid[index]=2;
            Check.Throws<ProtocolException>(()=>Client110RemodelUpgradePackets.Read(invalid));
        }
        Check.Throws<ProtocolException>(()=>Client110RemodelUpgradePackets.Read(body[..15]));
        Check.Throws<ProtocolException>(()=>Client110RemodelUpgradePackets.Read([..body,0]));
        const string group="[group]\n[index]\n5\n[need item]\n10319636 317 0 1500000\n[/need item]\n[inherit ability]\n[use remodel item upgrade]\n[copy seal]\n[copy amalgamation]\n[/group]\n";
        const string list="[upgrade item list]\n4 11 2 12 13 5 21 1 22\n[/upgrade item list]\n";
        string hash=new('D',64);
        Check.Equal(22u,LocalEquipmentCraftCatalog.ParseRemodelUpgrades(group+list,hash)[21].OutputId);
        Check.Throws<InvalidDataException>(()=>LocalEquipmentCraftCatalog.ParseRemodelUpgrades(group+group+list,hash));
        Check.Throws<InvalidDataException>(()=>LocalEquipmentCraftCatalog.ParseRemodelUpgrades(group+list.Replace("1 22","2 22 23"),hash));
        return Task.CompletedTask;
    }

    private static Task Real(string path,string profile)
    {
        using var p=new PvfResourceProvider(path,profile,budgetPolicy:ResourceBudgetPolicy.Client110);
        var commerce=new LocalCommerceCatalog(p);
        commerce.Prepare();
        var c=new LocalEquipmentCraftCatalog(p,commerce);
        c.Prepare([Source,Material]);
        var recipe=c.FindRemodelUpgrade(Source)!;
        Check.Equal(Output,recipe.OutputId);
        Check.Equal(Material,recipe.Cost.MaterialId);
        Check.Equal(317u,recipe.Cost.MaterialCount);
        Check.Equal(1500000L,recipe.Cost.Gold);
        Check.Equal(104000800u,c.FindRemodelUpgrade(104000787)!.OutputId);
        Check.Equal(100060935u,c.FindRemodelUpgrade(100060916)!.OutputId);
        Check.True(c.FindRemodelUpgrade(Output) is null&&c.TemplateIds.Contains(Output)&&c.TemplateIds.Contains(Material));
        Check.Equal(3,c.FindSelection(Output)!.Lanes.Length);
        var templates=new LocalPvfItemTemplates(p);templates.Prepare([Source,Material,Output]);
        var hero=new LocalCharacter(101,0,"QA",0,110,1700000000,1,new LocalCharacterStats(ImmutableDictionary<string,long>.Empty),
            85,1,200,200,0,0,new string('A',64))
            {Gameplay=new LocalGameplayProfile(Skills:[],Progression:new LocalProgressionState(0,50,0,1,156,156,20261210,10000,8000),
                Quests:LocalQuestState.Empty,Initialized:true)};
        var account=new LocalAccountSnapshot("cloud:craft110",Guid.NewGuid(),1,LocalEntryPhase.TownReady,[hero],hero);
        var assets=new LocalAssetsSnapshot(account.OwnerGuid,1,hero.Id,hero.Revision,[]){Gold=2000000};
        var tpl=templates.Get(Source)!;
        var grant=LocalAssetMutations.PlanChange(account,assets,[],[new LocalAssetGrant(tpl,1,new(123457,tpl.MaximumDurability)),
            new LocalAssetGrant(templates.Get(Material)!,320,new(0,0))],new(Gold:0));
        var gear=LocalItemRules.All(grant).Single(x=>x.Template.TemplateId==Source) with {InstanceId=Guid.NewGuid(),Detail=[1,2,3,4,5]};
        gear=LocalEquipmentCraftRules.WithAttributes(gear,gear.Attributes with {Reinforcement=4});
        var mat=LocalItemRules.All(grant).Single(x=>x.Template.TemplateId==Material) with {InstanceId=Guid.NewGuid()};
        var before=LocalItemRules.WithItems(grant,[gear,mat]);
        var command=new LocalEquipmentCraftCommand(1,LocalEquipmentCraftMethod.RemodelUpgrade,0,gear.Slot,Source,Selection:(int)Output);
        LocalEquipmentCraftPlan Plan(LocalAssetsSnapshot state,LocalEquipmentCraftCommand request)
            =>LocalEquipmentCraftRules.Plan(account,state,request,c,templates,0);
        var next=Plan(before,command).Assets;
        var result=LocalItemRules.All(next).Single(x=>x.Template.TemplateId==Output);
        Check.Equal(gear.InstanceId,result.InstanceId);
        Check.Equal(gear.Attributes,result.Attributes);
        Check.True(gear.Detail.SequenceEqual(result.Detail));
        Check.Equal(3u,LocalItemRules.All(next).Single(x=>x.Template.TemplateId==Material).Count);
        Check.Equal(500000L,next.Gold);
        Check.True(LocalEquipmentCraftRules.ValidateTransition(account,before,hero,next,c,templates).Contains(gear.InstanceId));
        Check.Throws<InvalidDataException>(()=>LocalEquipmentCraftRules.ValidateTransition(account,before,hero,next with {Gold=500001},c,templates));
        Check.Throws<InvalidDataException>(()=>Plan(next,command));
        Check.Throws<InvalidDataException>(()=>Plan(before,command with {Selection=104000800}));
        Check.Throws<InvalidDataException>(()=>Plan(before with {Gold=1499999},command));
        Check.Throws<InvalidDataException>(()=>Plan(LocalItemRules.WithItems(before,[gear,mat with {Count=316}]),command));
        Check.Throws<InvalidDataException>(()=>Plan(LocalItemRules.WithItems(before,[gear with {Attributes=gear.Attributes with {Locked=true}},mat]),command));
        Check.Equal(2000000L,before.Gold);
        // 110CN gives the shoulder's three lanes a real weighted default (3).
        // Its ordinary zero-weight range text (100) still cannot be applied.
        uint[] shoulders=[100170810,100190627,100150917,100180819,100160841];
        foreach(uint shoulder in shoulders)
        {
            var lanes=c.FindSelection(shoulder)!.Lanes;
            Check.True(lanes.Select(l=>l.ListId).SequenceEqual(new ushort[]{536,537,538}));
            Check.True(lanes.All(l=>l.DefaultAbilityId==3&&l.Options.Single(o=>o.AbilityId==3).Weight==120000));
        }
        const uint originalShoulder=100170687;
        templates.Prepare([originalShoulder,shoulders[0]]);
        var shoulderTemplate=templates.Get(originalShoulder)!;
        var first=LocalAssetMutations.PlanChange(account,assets,[],[new LocalAssetGrant(shoulderTemplate,1,new(123457,shoulderTemplate.MaximumDurability)),
            new LocalAssetGrant(templates.Get(Material)!,330,new(0,0))],new(Gold:0));
        var original=EquipmentSelectionTests.Item(first,originalShoulder) with {InstanceId=Guid.NewGuid()};
        original=LocalEquipmentCraftRules.WithAttributes(original,original.Attributes with {Reinforcement=7});
        var stock=EquipmentSelectionTests.Item(first,Material) with {InstanceId=Guid.NewGuid()};
        var state=new EquipmentSelectionTests.State(account,LocalItemRules.WithItems(first,[original,stock]));
        var upgraded=EquipmentSelectionTests.Commit(state,Plan(state.Assets,command with
            {Slot=original.Slot,TemplateId=originalShoulder,Selection=(int)shoulders[0]}));
        var roll=new LocalEquipmentCraftCommand(2,LocalEquipmentCraftMethod.Selection,0,original.Slot,shoulders[0])
            {SelectionRolls=new(880000,880000,880000,0)};
        var chosen=LocalEquipmentCraftRules.Plan(upgraded.Account,upgraded.Assets,roll,c,templates,880000);
        Check.True(chosen.Result.SelectionResult is {Pending:true,AnnounceMaximum:false,Candidate:{First:3,Second:3,Third:3}});
        var paid=EquipmentSelectionTests.Commit(upgraded,chosen);
        var apply=roll with {Sequence=3,SelectionOperation=1,SelectionRolls=null,SelectionPending=EquipmentSelectionTests.Pending(paid,chosen)};
        var applied=LocalEquipmentCraftRules.Plan(paid.Account,paid.Assets,apply,c,templates,0);
        Check.True(EquipmentSelectionTests.Item(applied.Assets,shoulders[0]).Attributes.Selection is {First:3,Second:3,Third:3});
        Check.True(applied.Result.SelectionResult!.AnnounceMaximum);
        Check.Equal(paid.Assets.Gold,applied.Assets.Gold);
        var fake=EquipmentSelectionTests.Active(upgraded,shoulders[0],100);
        Check.Throws<InvalidDataException>(()=>LocalEquipmentCraftRules.Plan(fake.Account,fake.Assets,roll,c,templates,880000));
        return Task.CompletedTask;
    }
}
