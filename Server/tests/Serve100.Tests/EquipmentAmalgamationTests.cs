using System.Buffers.Binary;
using System.Collections.Immutable;
using Serve100.Game;
using Serve100.Host;
using Serve100.Protocol;

namespace Serve100.Tests;

internal static partial class EquipmentAmalgamationTests
{
    public static IEnumerable<(string,Func<Task>)> Cases()
    {
        yield return ("110CN B658 fusion refuses a core that would permanently block separation",()=>SeparableTarget(true));
        yield return ("110CN B658 fusion of an ordinary core can restore the original armor",()=>SeparableTarget(false));
        yield return ("110CN B657 scent separation refuses to erase a third ability",()=>ExtraScentLanes(true));
        yield return ("110CN B657 scent separation clears its two known abilities",()=>ExtraScentLanes(false));
        yield return ("110CN B656 reroll refuses an underlevel or wrong class box user",()=>ScentBoxAccess(true));
        yield return ("110CN B656 reroll accepts the intended class at minimum level",()=>ScentBoxAccess(false));
        yield return ("110CN B655 reroll consumes a box that completed its final trade",()=>ScentBoxTrade(true));
        yield return ("110CN B655 reroll preserves an unused trade allowance",()=>ScentBoxTrade(false));
        yield return ("110CN B654 legacy separation and reroll reject modern fusion groups",()=>ScentFamily(true));
        yield return ("110CN B654 legacy scent remains separable and rerollable",()=>ScentFamily(false));
        yield return ("110CN B653 separation refuses a mismatched return slot",()=>ReturnedFilm(true));
        yield return ("110CN B653 separation returns the film matching its target slot",()=>ReturnedFilm(false));
        yield return ("110CN B652 fusion preserves a donor with independent detail by refusing consumption",()=>FilmDetail(true));
        yield return ("110CN B652 fusion consumes a plain matching film",()=>FilmDetail(false));
        yield return ("110CN B651 fusion rejects changed scent and fee metadata under the same hash",()=>FrozenMaterials(true));
        yield return ("110CN B651 fusion settles unchanged material definitions",()=>FrozenMaterials(false));
        foreach(var test in OzmaAcquisitionCases())yield return test;
        yield return ("Equipment separation C1739 returns scent and preserves target through replay and reconnect",()=>RoundTrip(true,separate:true));
        yield return ("Equipment separation C1739 returns film and preserves target through replay and reconnect",()=>RoundTrip(false,separate:true));
        yield return ("Equipment amalgamation C1740 rerolls using petals and preserves the restored weapon",()=>Reroll(0));
        yield return ("Equipment amalgamation C1740 rerolls using a selected box and replays without a second debit",()=>Reroll(1));
        yield return ("Equipment amalgamation registers the native scent and film confirmation",() =>
        {
            Check.True(Serve100.Host.LocalEquipmentCraftModule.Routes().Any(route=>route.Key.Opcode==1738),
                "Native amalgamation confirmation C1738 has no handler");
            return Task.CompletedTask;
        });
        yield return ("Equipment amalgamation scent retains weapon identity, charges once and survives reconnect",()=>RoundTrip(true));
        yield return ("Equipment amalgamation film keeps target and commits donor and fees together",()=>RoundTrip(false));
        yield return ("Ozma film C1738 grants the missing ability and separation returns the identical option",()=>RoundTrip(false,separate:true,ozma:true));
    }

    private const uint Film=87101;
    private sealed class Catalog(bool ozma=false) : ILocalEquipmentCraftCatalog,ILocalItemTemplates
    {
        private readonly EquipmentCraftTests.Templates _templates=new();
        public ImmutableArray<byte> OzmaFilmOptions(uint sourceTemplate) => ozma && sourceTemplate == Film ? [1,2,3] : [];
        public LocalItemTemplate? Get(uint id)=>id switch
        {
            Film=>_templates.Get(EquipmentCraftTests.Armor)! with {TemplateId=id,MinimumLevel=ozma?(byte)100:(byte)1},
            LocalAmalgamationCore.ScentTemplateId=>_templates.Get(EquipmentCraftTests.Material)! with {TemplateId=id},
            Petal=>_templates.Get(EquipmentCraftTests.Material)! with {TemplateId=id,StackLimit=5},
            Box=>_templates.Get(EquipmentCraftTests.Bead)! with {TemplateId=id},
            _=>_templates.Get(id)
        };
        public LocalAmalgamationQuote QuoteAmalgamation(uint source,uint target)
        {
            var costs=ImmutableDictionary<uint,uint>.Empty.Add(EquipmentCraftTests.Material,20).Add(EquipmentCraftTests.Bead,2);
            var hash=Get(target)!.ResourceHash;
            if(source==LocalAmalgamationCore.ScentTemplateId&&target==EquipmentCraftTests.Weapon)
                return new(1,costs,[new(1,1),new(3,1)],[new(7,1),new(2,1)],hash)
                    {RerollMaterialId=Petal,RerollMaterialCount=8};
            if(source==Film&&target==EquipmentCraftTests.Armor)return new(ozma?(byte)4:(byte)2,costs,[],[],hash);
            throw new InvalidDataException("Mismatched fusion pair");
        }
        public bool IsAmalgamationRerollBox(uint templateId)=>templateId==Box;
        public LocalEquipmentCraftEquipmentDefinition? FindEquipment(uint id)=>Get(id) is {} t?
            new(id,t.ResourceHash,"",checked((short)t.WornSlot),100,106,4):null;
        public void RequireAccess(LocalCharacter character,LocalEquipmentCraftCommand command)
        {if(command.Method!=LocalEquipmentCraftMethod.AmalgamationReroll&&command.Mode is not (1 or 2)&&!(ozma&&command.Mode==4))
            throw new InvalidDataException("Unknown fusion group");}
        public LocalEquipmentEnchantDefinition? FindEnchant(uint id)=>null;
        public LocalEquipmentCraftQuote QuoteUpgrade(LocalEquipmentCraftEquipmentDefinition equipment,byte level,LocalEquipmentCraftMethod method)=>throw new NotSupportedException();
        public LocalEquipmentCraftQuote QuoteForge(LocalEquipmentCraftEquipmentDefinition equipment,byte level)=>throw new NotSupportedException();
    }

    private sealed record Boot(LocalAccountSnapshot Account,LocalAssetsSnapshot Assets):IModuleOutcome
    {
        public string Status=>"AmalgamationBoot";
        public ImmutableArray<IModuleState> StateChanges=>[Account,Assets];
    }
    private sealed class Bootstrap(QuestCinematicTests.Fixture fixture,ICommandExecutor craft):ICommandExecutor
    {
        public ValueTask<CommandEffect> ExecuteAsync(SessionCommand command,CommandContext context,CancellationToken token)
            =>command is ObserveFrameCommand?ValueTask.FromResult(new CommandEffect("Boot",new Boot(fixture.Account,fixture.Assets)))
                :craft.ExecuteAsync(command,context,token);
    }
    public static async Task MySqlRoundTrips()
    {
        await using(var database=await MySqlTestDatabase.CreateAsync())await RoundTrip(true,database);
        await using(var database=await MySqlTestDatabase.CreateAsync())await RoundTrip(false,database);
        await using(var database=await MySqlTestDatabase.CreateAsync())await RoundTrip(false,database,separate:true,ozma:true);
    }
    private static async Task RoundTrip(bool scent,MySqlTestDatabase? database=null,bool separate=false,bool ozma=false)
    {
        if(separate)Check.True(LocalEquipmentCraftModule.Routes().Any(route=>route.Key.Opcode==1739),"Native separation C1739 has no handler");
        await using var f=await EquipmentCraftTests.Seed(scent?"scent":"film",database:database);
        var catalog=new Catalog(ozma);
        uint donorId=scent?LocalAmalgamationCore.ScentTemplateId:Film;
        uint targetId=scent?EquipmentCraftTests.Weapon:EquipmentCraftTests.Armor;
        var grant=new LocalAssetGrant(catalog.Get(donorId)!,1,scent?new(0,0):new(234567,50));
        var added=LocalAssetMutations.PlanGrant(f.Account,f.Assets,grant);
        using(var write=await f.AssetsStore.PrepareGameplayChangeAsync(f.Account,f.Assets,f.Account.Selected!,added,default))
        {write.Commit();f.Account=write.ProposedAccount;f.Assets=write.ProposedAssets;}
        var executor=new LocalEquipmentCraftExecutor(f.AssetsStore,catalog,catalog,new FoundationExecutor(),()=>1);
        await using var owner=new GameSession(8,new Bootstrap(f,executor));
        await f.Reconnect(owner.Id);
        await owner.SubmitAsync(new ObserveFrameCommand("Boot"));
        var before=f.Assets;
        var target=LocalItemRules.All(before).Single(row=>row.Template.TemplateId==targetId);
        var donor=LocalItemRules.All(before).Single(row=>row.Template.TemplateId==donorId);
        var command=new LocalEquipmentCraftCommand(1,LocalEquipmentCraftMethod.Amalgamation,0,target.Slot,targetId,
            SourceSlot:donor.Slot){MaterialTemplateId=donorId};
        var decorated=LocalEquipmentCraftRules.WithAttributes(target,target.Attributes with
            {Reinforcement=10,Forge=(byte)(scent?8:0),AmplificationType=1,AmplificationValue=10,Enchantment=456});
        LocalAssetsSnapshot Replace(LocalItemAsset changed)=>LocalItemRules.WithItems(before,LocalItemRules.All(before)
            .Select(row=>row.InstanceId==changed.InstanceId?changed:row));
        var plan=LocalEquipmentCraftRules.Plan(f.Account,Replace(decorated),command,catalog,catalog,1,1);
        var decoratedResult=LocalItemRules.All(plan.Assets).Single(row=>row.InstanceId==target.InstanceId);
        Check.Equal(decorated.Attributes,decoratedResult.Attributes with {Amalgamation=null});
        if (ozma)
        {
            Check.True(decoratedResult.Raw119[114] is 1 or 2 or 3,"Fusion of a legacy Ozma donor left the target without an ability");
            foreach (byte option in new byte[]{1,2,3})
            {
                var selected=donor with {Raw119=donor.Raw119.SetItem(114,option)};
                var selectedPlan=LocalEquipmentCraftRules.Plan(f.Account,Replace(selected),command,catalog,catalog,1,1);
                Check.Equal(option,LocalItemRules.All(selectedPlan.Assets).Single(row=>row.InstanceId==target.InstanceId).Raw119[114]);
            }
            Check.Throws<InvalidDataException>(()=>LocalEquipmentCraftRules.Plan(f.Account,
                Replace(donor with {Raw119=donor.Raw119.SetItem(114,11)}),command,catalog,catalog,1,1));
        }
        Check.Throws<InvalidDataException>(()=>LocalEquipmentCraftRules.Plan(f.Account,Replace(target with
            {Attributes=target.Attributes with {Durability=1}}),command,catalog,catalog,1,1));
        Check.Throws<InvalidDataException>(()=>LocalEquipmentCraftRules.Plan(f.Account,Replace(donor with
            {Attributes=donor.Attributes with {Locked=true}}),command,catalog,catalog,1,1));
        var noCost=LocalItemRules.WithItems(before,LocalItemRules.All(before).Where(r=>r.Template.TemplateId!=EquipmentCraftTests.Bead));
        Check.Throws<InvalidDataException>(()=>LocalEquipmentCraftRules.Plan(f.Account,noCost,command,catalog,catalog,1,1));

        var handler=LocalEquipmentCraftModule.Routes().Single(route=>route.Key.Opcode==1738).Value;
        var frames=new List<WirePacket>();
        var context=new RouteContext(owner,(raw,_)=>{frames.Add(PacketCodec.Decode(raw,TransportKind.Game,PacketDirection.ServerToClient));return ValueTask.CompletedTask;},
            (_,_)=>ValueTask.CompletedTask);
        var body=new PacketWriter(12).U16(target.Slot).U32(targetId).U16(donor.Slot).U32(donorId).Bytes();
        async Task Send(ushort sequence)
        {
            frames.Clear();
            await handler.HandleAsync(new(TransportKind.Game,PacketDirection.ClientToServer,1,1738,sequence,false,body,[]),context,default);
        }
        async Task Sql(string statement)
        {
            if(database is null){f.Sql(statement);return;}
            await using var connection=await database.Factory.OpenAsync(default);
            using var sql=connection.CreateCommand();
            sql.CommandText=statement;
            await sql.ExecuteNonQueryAsync();
        }
        await Sql("CREATE TRIGGER fail_fusion BEFORE DELETE ON local_item_assets "+
            (database is null?"BEGIN SELECT RAISE(ABORT,'rollback fusion'); END":"FOR EACH ROW SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT='rollback fusion'"));
        try{await Send(10);Check.Equal((byte)0,frames.Single().Body[0]);}
        finally{await Sql("DROP TRIGGER fail_fusion");}
        Check.True(LocalItemRules.SameAssets(before,await f.AssetsStore.ReadAssetsAsync(f.Account,default)));
        await Send(11);
        Check.True(frames.Select(frame=>(frame.Class,frame.Opcode)).SequenceEqual(new (byte,ushort)[]{(0,14),(1,1738)}));
        Check.Bytes(LocalEquipmentAmalgamationPackets.Succeeded(target.Slot,targetId),frames[1].Body);
        var rows=frames[0].Body.AsSpan(3).ToArray().Chunk(153).ToArray();
        var native=rows.Single(row=>BinaryPrimitives.ReadUInt16LittleEndian(row)==target.Slot);
        Check.Equal(donorId,BinaryPrimitives.ReadUInt32LittleEndian(native.AsSpan(0x7C)));
        Check.Equal(4,native[0x7B]&4);
        if(scent){Check.Equal((byte)3,native[0x72]);Check.Equal((byte)2,native[0x73]);}
        if(ozma)Check.Equal(decoratedResult.Raw119[114],native[114]);
        f.Account=owner.Snapshot.Get<LocalAccountSnapshot>()!;
        var committed=await f.AssetsStore.ReadAssetsAsync(f.Account,default);
        Check.Equal(before.Gold,committed.Gold);
        Check.True(LocalItemRules.All(committed).All(row=>row.InstanceId!=donor.InstanceId&&row.Template.TemplateId!=EquipmentCraftTests.Material));
        Check.Equal(1u,LocalItemRules.All(committed).Single(row=>row.Template.TemplateId==EquipmentCraftTests.Bead).Count);
        await Send(11);Check.Equal((byte)1,frames.Last().Body[0]);
        await Send(12);Check.Equal((byte)0,frames.Single().Body[0]);
        Check.True(LocalItemRules.SameAssets(committed,await f.AssetsStore.ReadAssetsAsync(f.Account,default)));
        await f.Reconnect(Guid.NewGuid());
        var restored=LocalItemRules.All(f.Assets).Single(row=>row.InstanceId==target.InstanceId);
        Check.Bytes(native,LocalAssetsPackets.ItemRow(LocalAssetsModule.ItemView(restored)));
        if(separate)await Separate(f,catalog,restored,donorId,database);
    }

    private static LocalItemAsset FusionRow(uint id,ushort slot,uint count=1)
        =>EquipmentCraftTests.CraftRow(new Catalog().Get(id)!,slot,count);

    private static LocalEquipmentCraftPlan Fuse(LocalItemAsset target,LocalItemAsset donor,LocalItemAsset payment,ILocalItemTemplates templates)
    {
        var (account,bag)=EquipmentCraftTests.CraftBag(target,donor,payment,FusionRow(EquipmentCraftTests.Bead,65,2));
        var request=new LocalEquipmentCraftCommand(1,LocalEquipmentCraftMethod.Amalgamation,0,target.Slot,target.Template.TemplateId,
            SourceSlot:donor.Slot){MaterialTemplateId=donor.Template.TemplateId};
        return LocalEquipmentCraftRules.Plan(account,bag,request,new Catalog(),templates,1,1);
    }

    private static Task FrozenMaterials(bool stale)
    {
        var weapon=FusionRow(EquipmentCraftTests.Weapon,9);
        var scent=FusionRow(LocalAmalgamationCore.ScentTemplateId,122);
        var cost=FusionRow(EquipmentCraftTests.Material,121,20);
        foreach(var row in new[]{cost,scent})
        {
            var current=row.Template with {StackLimit=stale?2000u:row.Template.StackLimit};
            LocalEquipmentCraftPlan Apply()=>Fuse(weapon,scent,cost,new EquipmentCraftTests.OverrideTemplate(new Catalog(),current));
            if(stale)Check.Throws<InvalidDataException>(()=>Apply());
            else Check.Equal(scent.Template.TemplateId,LocalItemRules.All(Apply().Assets).Single().Attributes.Amalgamation!.SourceTemplateId);
        }
        return Task.CompletedTask;
    }

    private static Task FilmDetail(bool opaque)
    {
        var armor=FusionRow(EquipmentCraftTests.Armor,9);
        var film=FusionRow(Film,10) with {Detail=opaque?[1,2,3,4,5]:[]};
        LocalEquipmentCraftPlan Apply()=>Fuse(armor,film,FusionRow(EquipmentCraftTests.Material,121,20),new Catalog());
        if(opaque)Check.Throws<InvalidDataException>(()=>Apply());
        else Check.Equal(Film,LocalItemRules.All(Apply().Assets).Single().Attributes.Amalgamation!.SourceTemplateId);
        return Task.CompletedTask;
    }

    private static Task ReturnedFilm(bool wrongPart)
    {
        var armor=FusionRow(EquipmentCraftTests.Armor,9);
        var film=FusionRow(Film,10);
        var fused=LocalAmalgamationCore.Apply(armor,film);
        var (account,bag)=EquipmentCraftTests.CraftBag(fused);
        var request=new LocalEquipmentCraftCommand(2,LocalEquipmentCraftMethod.AmalgamationSeparate,0,armor.Slot,armor.Template.TemplateId);
        var template=film.Template with {WornSlot=wrongPart?(ushort)14:film.Template.WornSlot};
        var catalog=new Catalog();
        LocalEquipmentCraftPlan SeparateFilm()=>LocalEquipmentCraftRules.Plan(account,bag,request,catalog,
            new EquipmentCraftTests.OverrideTemplate(catalog,template),0,1);
        if(wrongPart)Check.Throws<InvalidDataException>(()=>SeparateFilm());
        else Check.Equal(film.Template,EquipmentSelectionTests.Item(SeparateFilm().Assets,Film).Template);
        return Task.CompletedTask;
    }

    private static LocalItemAsset ScentWeapon()
        =>LocalAmalgamationCore.Apply(FusionRow(EquipmentCraftTests.Weapon,9),FusionRow(LocalAmalgamationCore.ScentTemplateId,121),1,7);

    private static LocalEquipmentCraftPlan ChangeScent(LocalItemAsset weapon,LocalItemAsset box)
    {
        var (account,bag)=EquipmentCraftTests.CraftBag(weapon,box);
        var command=new LocalEquipmentCraftCommand(1,LocalEquipmentCraftMethod.AmalgamationReroll,0,weapon.Slot,0,
            MaterialSlot:(short)box.Slot,Mode:1);
        return LocalEquipmentCraftRules.Plan(account,bag,command,new Catalog(),
            new EquipmentCraftTests.OverrideTemplate(new Catalog(),box.Template),1,1);
    }

    private static Task ScentFamily(bool modern)
    {
        var weapon=ScentWeapon();
        var state=weapon.Attributes.Amalgamation! with {Group=modern?(byte)7:(byte)0};
        weapon=weapon with {Attributes=weapon.Attributes with {Amalgamation=state}};
        var (account,bag)=EquipmentCraftTests.CraftBag(weapon);
        var request=new LocalEquipmentCraftCommand(2,LocalEquipmentCraftMethod.AmalgamationSeparate,0,weapon.Slot,weapon.Template.TemplateId);
        LocalEquipmentCraftPlan Split()=>LocalEquipmentCraftRules.Plan(account,bag,request,new Catalog(),new Catalog(),0);
        LocalEquipmentCraftPlan Roll()=>ChangeScent(weapon,FusionRow(Box,65));
        if(modern)
        {
            Check.Throws<InvalidDataException>(()=>Split());
            Check.Throws<InvalidDataException>(()=>Roll());
        }
        else
        {
            Check.Equal(1u,EquipmentSelectionTests.Item(Split().Assets,LocalAmalgamationCore.ScentTemplateId).Count);
            Check.Equal((byte)3,LocalItemRules.All(Roll().Assets).Single().Raw119[114]);
        }
        return Task.CompletedTask;
    }

    private static Task ScentBoxTrade(bool traded)
    {
        var box=EquipmentCraftTests.TradableSupply(FusionRow(Box,65,2),traded);
        var result=ChangeScent(ScentWeapon(),box);
        EquipmentCraftTests.CheckSupply(box,result.Assets);
        Check.Equal((byte)3,EquipmentSelectionTests.Item(result.Assets,EquipmentCraftTests.Weapon).Raw119[114]);
        return Task.CompletedTask;
    }

    private static Task ScentBoxAccess(bool restricted)
    {
        var box=FusionRow(Box,65);
        foreach(var template in new[]{
            box.Template with {MinimumLevel=restricted?(byte)101:(byte)100},
            box.Template with {UsableJobs=restricted?(ushort)2:(ushort)1}})
        {
            LocalEquipmentCraftPlan Roll()=>ChangeScent(ScentWeapon(),box with {Template=template});
            if(restricted)Check.Throws<InvalidDataException>(()=>Roll());
            else Check.Equal((byte)2,LocalItemRules.All(Roll().Assets).Single().Raw119[115]);
        }
        return Task.CompletedTask;
    }

    private static Task ExtraScentLanes(bool extra)
    {
        var weapon=ScentWeapon();
        if(extra)weapon=weapon with {Raw119=weapon.Raw119.SetItem(116,9)};
        var (account,bag)=EquipmentCraftTests.CraftBag(weapon);
        var request=new LocalEquipmentCraftCommand(2,LocalEquipmentCraftMethod.AmalgamationSeparate,0,weapon.Slot,weapon.Template.TemplateId);
        LocalEquipmentCraftPlan Split()=>LocalEquipmentCraftRules.Plan(account,bag,request,new Catalog(),new Catalog(),0);
        if(extra)Check.Throws<InvalidDataException>(()=>Split());
        else Check.True(EquipmentSelectionTests.Item(Split().Assets,EquipmentCraftTests.Weapon).Attributes.Amalgamation is null);
        return Task.CompletedTask;
    }

    private static Task SeparableTarget(bool opaque)
    {
        var armor=FusionRow(EquipmentCraftTests.Armor,9);
        if(opaque)armor=armor with {Raw119=armor.Raw119.SetItem(37,42)};
        var catalog=new Catalog();
        LocalEquipmentCraftPlan Apply()=>Fuse(armor,FusionRow(Film,10),FusionRow(EquipmentCraftTests.Material,121,20),catalog);
        if(opaque)Check.Throws<InvalidDataException>(()=>Apply());
        else
        {
            var fused=LocalItemRules.All(Apply().Assets).Single();
            var (account,bag)=EquipmentCraftTests.CraftBag(fused);
            var request=new LocalEquipmentCraftCommand(2,LocalEquipmentCraftMethod.AmalgamationSeparate,0,9,armor.Template.TemplateId);
            var split=LocalEquipmentCraftRules.Plan(account,bag,request,catalog,catalog,0);
            Check.True(LocalItemRules.Same(armor,EquipmentSelectionTests.Item(split.Assets,armor.Template.TemplateId)));
        }
        return Task.CompletedTask;
    }
}
