using System.Collections.Immutable;
using Serve100.Game;
using Serve100.Host;
using Serve100.Infrastructure.Resources;
using Serve100.Protocol;

namespace Serve100.Tests;

internal static partial class PetEvolutionPersistenceTests
{
    private static async Task WeightedCreature110(string pvf,string profile)
    {
        bool previous=LocalFixedExpirationPolicy.DisableFixedExpirations;
        try
        {
            LocalFixedExpirationPolicy.DisableFixedExpirations=true;
            using var provider=new PvfResourceProvider(pvf,profile,budgetPolicy:ResourceBudgetPolicy.Client110);
            var all=new LocalPetEvolutionCatalog(provider);
            for(uint i=1;i<=4100;i++)Check.False(all.IsCandidate(uint.MaxValue-i));
            foreach(var (ticket,size,total) in new (uint,int,int)[]
                {(2683091,6,10000),(490017546,21,10000),(490017547,9,91),(490017539,1,10000),(490017540,1,10000)})
            {
                Check.True(all.IsCandidate(ticket));
                var def=all.GetEvolution(ticket)!;
                var pool=def.WeightedPet!;
                Check.True(!def.IsEquipmentConverter&&def.Replacements.IsEmpty);
                Check.Equal(total,pool.TotalWeight);
                Check.Equal(size,pool.Outputs.Length);
                foreach(var input in pool.Inputs)all.PrepareAny(ticket,input);
                Check.Throws<InvalidDataException>(()=>all.PrepareAny(ticket,2747870));
                int boundary=0;
                foreach(var (result,weight) in pool.Outputs)
                {
                    Check.True(all.GetTarget(result)?.Template.Kind==LocalSpecialItemKind.Pet);
                    Check.Equal(result,pool.Select(boundary));
                    boundary+=checked((int)weight);
                    Check.Equal(result,pool.Select(boundary-1));
                }
                Check.Throws<InvalidDataException>(()=>pool.Select(total));
                Check.Throws<InvalidDataException>(()=>pool.Select(-1));
            }
            Check.True(all.GetEvolution(2683091)!.WeightedPet!.Outputs.Select(o=>o.Weight)
                .SequenceEqual(new uint[]{2600,2800,1100,1600,1800,100}));
            var text=provider.ReadText(provider.ReadCommerceIndex("stackable").Entries[2683091],1024*1024);
            foreach(var change in new[]{"2600 2800 1100 1600 1800","0 5400 1100 1600 1800 100","1 2 3 4 5 6"})
                Check.Throws<InvalidDataException>(()=>LocalPetEvolutionCatalog.ParseSource(2683091,
                    text.Replace("2600 2800 1100 1600 1800 100",change,StringComparison.Ordinal),new('B',64),true));

            foreach(var (ticket,id) in new (uint,uint)[]{(2683091,63220),(490017546,400990509),(490017547,400990508)})
            {
                var catalog=new LocalPetEvolutionCatalog(provider);
                var boot=new Bootstrap(catalog);
                await using var owner=new GameSession(8,boot);
                await using var f=await QuestCinematicTests.Fixture.CreateMySql(owner.Id);
                boot.Fixture=f;
                var c=f.Account.Selected!;
                var now=DateTimeOffset.UtcNow;
                var target=all.GetTarget(id)!;
                var pet=LocalGiftSpecialRewards.Pet(target.Template,now,"Lucky");
                var setup=LocalSpecialAssetsRules.PlanGrant(c.Gameplay,[pet,pet]);
                await f.Save(c with {Gameplay=setup});
                var source=all.GetEvolution(ticket)!.Source;
                var granted=LocalAssetsRules.PlanGrant(f.Account,f.Assets,LocalGiftBoxRules.Grant(source,2,now));
                using(var seed=await f.AssetsStore.PrepareGameplayChangeAsync(f.Account,f.Assets,f.Account.Selected!,granted,default))
                {
                    seed.Commit();f.Account=seed.ProposedAccount;f.Assets=seed.ProposedAssets;
                }
                var pets=f.Account.Selected!.Gameplay.SpecialAssets.Items;
                var selected=pets.Single(x=>x.Slot==1);
                var stack=f.Assets.Items.Single(x=>x.Template.TemplateId==ticket);
                var request=new LocalPetEvolutionCommand(7,stack.Slot,0,0,0,7,1){ExpectedTargetTemplate=id};
                LocalPetEvolutionPlan Plan(LocalPetEvolutionCommand cmd,LocalAccountSnapshot? account=null)
                    =>LocalPetEvolutionRules.Plan(account??f.Account,f.Assets,cmd,all,now.ToUnixTimeSeconds());
                Check.Throws<InvalidDataException>(()=>Plan(request with {ExpectedTargetTemplate=id+1}));
                Check.Throws<InvalidDataException>(()=>Plan(request with {Argument0=0}));
                var hero=f.Account.Selected!;
                var locked=selected with {Attributes=selected.Attributes with {Locked=true}};
                var state=hero.Gameplay.SpecialAssets with {Items=pets.Replace(selected,locked)};
                var protectedHero=hero with {Gameplay=hero.Gameplay with {SpecialAssets=state}};
                Check.Throws<InvalidDataException>(()=>Plan(request,f.Account with {Selected=protectedHero,Characters=[protectedHero]}));
                var plan=Plan(request);
                LocalPetEvolutionRules.ValidatePlan(f.Account,f.Assets,plan);
                Check.Throws<InvalidDataException>(()=>LocalPetEvolutionRules.ValidatePlan(f.Account,f.Assets,plan with {PetRoll=null}));
                var prior=await f.ReadFactsAsync();
                using(await f.AssetsStore.PreparePetEvolutionAsync(f.Account,f.Assets,plan,default)) { }
                Check.Equal(prior,await f.ReadFactsAsync());
                await owner.SubmitAsync(new ObserveFrameCommand("PetEvolutionBootstrap"));
                var events=new List<WirePacket>();
                var context=new RouteContext(owner,(raw,_)=>{
                    events.Add(PacketCodec.Decode(raw,TransportKind.Game,PacketDirection.ServerToClient));
                    return ValueTask.CompletedTask;
                },(_,_)=>ValueTask.CompletedTask);
                var handler=Client110FestivalItemsModule.Routes([]).Single(x=>x.Key.Opcode==874).Value;
                async Task Send(string expected)
                {
                    events.Clear();
                    var body=new PacketWriter(10).U8(7).U16(1).U32(id).U16(stack.Slot).U8(255).Bytes();
                    var packet=PacketCodec.Decode(PacketCodec.EncodeGame(PacketDirection.ClientToServer,1,874,7,body),
                        TransportKind.Game,PacketDirection.ClientToServer);
                    var response=await handler.HandleAsync(packet,context,default);
                    Check.Equal("Client110PetEvolution"+expected,response.Outcome);
                    Check.True(events.Select(frame=>frame.Opcode).SequenceEqual(new ushort[]{13,13,105,874}));
                    Check.Bytes(Client110FestivalItemsPackets.PetEvolutionAccepted6(7,1),events[^1].Body);
                }
                await Send("Used");
                var after=owner.Snapshot.Get<LocalAccountSnapshot>()!.Selected!.Gameplay.SpecialAssets.Items;
                var changed=after.Single(x=>x.Slot==1);
                Check.True(all.GetEvolution(ticket)!.WeightedPet!.Outputs.Any(x=>x.TemplateId==changed.Template.TemplateId));
                Check.Equal(selected.InstanceId,changed.InstanceId);
                Check.Equal(selected.Pet!,changed.Pet!);
                Check.True(LocalSpecialAssetsRules.Same(pets.Single(x=>x.Slot==0),after.Single(x=>x.Slot==0)));
                var saved=await f.ReadFactsAsync();
                await Send("Replay");
                Check.Equal(saved,await f.ReadFactsAsync());
                await f.Reconnect(Guid.NewGuid());
                Check.True(LocalSpecialAssetsRules.Same(changed,f.Account.Selected!.Gameplay.SpecialAssets.Items.Single(x=>x.Slot==1)));
                Check.Equal(1u,f.Assets.Items.Single(x=>x.InstanceId==stack.InstanceId).Count);
            }
        }
        finally {LocalFixedExpirationPolicy.DisableFixedExpirations=previous;}
    }
}
