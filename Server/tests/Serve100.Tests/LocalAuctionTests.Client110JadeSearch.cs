using System.Collections.Immutable;
using Serve100.Game;
using Serve100.Infrastructure.Storage;
using Serve100.Protocol;

namespace Serve100.Tests;

internal sealed class Client110JadeCatalog:ILocalAuctionCatalog
{
    public ILocalWeiyangOddCatalog OddCatalog {get;}=new WeiyangOddPlannerTests.Fixture();
    public void Prepare(IEnumerable<uint> ids){}
    // 102 deliberately has stale category metadata. Its escrow is a real jade.
    public LocalAuctionSearchItem? ItemInfo(uint id)=>id switch
    {101=>new(2,1,60001),102 or 201=>new(2,1,60003),203=>new(3,1,60004),_=>null};
    public IEnumerable<KeyValuePair<uint,LocalAuctionSearchItem>> SearchItems()
        =>new uint[]{101,102,201,203}.Select(id=>new KeyValuePair<uint,LocalAuctionSearchItem>(id,ItemInfo(id)!));
    public long GoldAmount(uint id)=>0;
    public long GoldCarryLimit(byte level)=>int.MaxValue;
    public long ItemWeight(uint id)=>1;
    public LocalPlayerMailAttachmentPolicy? Attachment(uint id)=>null;

    public static LocalAuctionListing Listing(ushort seller,int ordinal,long now,uint id,int blueValue)
    {
        bool real=id is 101 or 102;
        var template=new LocalItemTemplate(id,LocalItemKind.WeiyangOdd,(ushort)(real?0:100),(ushort)(real?99:199),
            ushort.MaxValue,1,0,1,ushort.MaxValue,new('A',64))
            {WeaponQualification=LocalWeaponQualification.None,Weiyang=new(real?0:1,(byte)(id==203?3:2),"[trade]",MountingMask:(byte)(real?1:id==203?12:4))};
        Check.True(LocalWeiyangOddNativeTypes.TryGetTypeId("hp max",out byte hp));
        Check.True(LocalWeiyangOddNativeTypes.TryGetTypeId("super armor",out byte armor));
        // Blue hp max contributes half its value. Green super armor contributes its full value.
        var state=new LocalWeiyangOddState(new(hp,blueValue,(byte)(real?0:2)),id==203?new(armor,60,3):null);
        var grant=LocalWeiyangAssetRules.OddGrant(template,state,"trade");
        var item=new LocalItemAsset(Guid.NewGuid(),template,1,47,template.FirstBagSlot,grant.Attributes,grant.Raw119,[]);
        return new(((long)seller<<32)|((uint)ordinal),0,item,id,1,100+ordinal/2,0,now-10,now+300);
    }
}

internal static partial class LocalAuctionHostTests
{
    private static byte[] JadeSearchBody(ushort op,int minimum,byte job=99,ushort category=60002,bool unknown=false,int keys=1)
    {
        var wire=new PacketWriter().U8(0).I32(0);
        if(op==186)
        {
            wire.U8(0).U8(31).U8((byte)keys).U16(category);
            for(int i=0;i<keys;i++)wire.I32(203+i).I32(-1);
        }
        else wire.U16(category).Raw([8,0,31,0,110]);
        wire.Raw(new byte[6]).Raw([0,8,3]).Raw(new byte[16]).I32(minimum).Raw(new byte[147]).U8((byte)(unknown?1:0));
        wire.I32(0).I32(int.MaxValue);
        for(int i=0;i<6;i++)wire.U16(2);
        wire.Raw(new byte[36]).U8(job).U32(0).U8(14);
        if(op==186)wire.U32(0);
        return wire.Bytes();
    }
    private static Task JadeSearchLayout()
    {
        foreach(ushort op in new ushort[]{186,187})
        {
            byte[] body=JadeSearchBody(op,70);
            Check.Equal(op==186?261:251,body.Length);
            var wire=LocalAuctionPackets.ReadSearch110(op,body);
            Check.Equal(byte.MaxValue,wire.JobFilter);
            Check.Equal(70,wire.MinimumOddPower);
            Check.True(!wire.HasUnsupportedAdvancedFilter);
            Check.Equal(byte.MaxValue,LocalAuctionPackets.ReadSearch110(op,JadeSearchBody(op,0,17)).JobFilter);
            Check.Equal(byte.MaxValue,LocalAuctionPackets.ReadSearch110(op,JadeSearchBody(op,0,255)).JobFilter);
            Check.Equal((byte)16,LocalAuctionPackets.ReadSearch110(op,JadeSearchBody(op,0,16)).JobFilter);
            Check.Throws<ProtocolException>(()=>LocalAuctionPackets.ReadSearch110(op,JadeSearchBody(op,-1)));
            Check.Throws<ProtocolException>(()=>LocalAuctionPackets.ReadSearch110(op,body[..^1]));
            // Truncating at the old 164-byte block must not discard prices and jobs.
            var truncated=JadeSearchBody(op,0)[..(op==186?191:185)];
            Check.Throws<ProtocolException>(()=>LocalAuctionPackets.ReadSearch110(op,truncated));
        }
        Check.Equal(100,LocalAuctionPackets.ReadSearch110(186,JadeSearchBody(186,0,keys:100)).Keys.Length);
        Check.Throws<ProtocolException>(()=>LocalAuctionPackets.ReadSearch110(186,JadeSearchBody(186,0,keys:101)));
        return Task.CompletedTask;
    }
    private static async Task JadeSearchQuotes()
    {
        foreach(ushort op in new ushort[]{186,187})
        {
            await using var f=new AuctionWindow(catalog:new Client110JadeCatalog());
            await f.BootAsync();
            var route=f.Context with {Client110Bridge=true};
            var lot=Client110JadeCatalog.Listing(2,1,f.Clock.Current.ToUnixTimeSeconds(),203,20);
            f.Store.Page=()=>new(1,[new("cloud:2",2,"seller",lot)],[]);
            Check.Equal("LocalAuctionRejected",await f.Send(op,JadeSearchBody(op,70,category:60001),1,route));
            Check.Equal("LocalAuctionRejected",await f.Send(op,JadeSearchBody(op,70,unknown:true),2,route));
            Check.Equal(0,f.Store.SearchPlans.Count);
            Check.Equal("LocalAuctionRejected",await f.Send(op,JadeSearchBody(op,71),3,route));
            Check.Equal(71,f.Store.SearchPlans.Single().Query.MinimumOddPower);
            Check.Equal(0,f.Context.Session.Snapshot.Get<LocalAuctionQuotes>()?.Entries.Count??0);
            Check.Equal("LocalAuctionRead",await f.Send(op,JadeSearchBody(op,70),4,route));
            Check.True(f.Context.Session.Snapshot.Get<LocalAuctionQuotes>()?.Entries.ContainsKey(lot.Id)==true);
        }
    }
}

internal static partial class LocalAuctionMySqlTests
{
    private static async Task JadePowerPages()
    {
        using var deadline=new CancellationTokenSource(TimeSpan.FromSeconds(90));var token=deadline.Token;
        await using var database=await MySqlTestDatabase.CreateAsync(token);
        await using var lease=await MySqlLocalEntryTests.Activate(database);
        var store=new MySqlStateStore(lease);
        var catalog=new Client110JadeCatalog();store.BindAssetCarryPolicy(catalog);
        long now=DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var account=await Create(store,"cloud:91","JadeSeller",0,0,null,token);
        ushort seller=account.Account.Selected!.Id;
        var lots=Enumerable.Range(1,97).Select(i=>i switch
        {
            <=32=>Client110JadeCatalog.Listing(seller,i,now,201,139),
            <=64=>Client110JadeCatalog.Listing(seller,i,now,201,140),
            <=96=>Client110JadeCatalog.Listing(seller,i,now,203,20),
            _=>Client110JadeCatalog.Listing(seller,i,now,102,100)
        }).ToImmutableArray();
        await SeedSearchAuction(database,seller,new(100,lots),token);
        var rows=lots.Select(l=>new LocalAuctionListingView("cloud:91",seller,"JadeSeller",l)).ToArray();
        foreach(int skip in new[]{0,60,64})
        foreach(bool named in new[]{false,true})
        foreach(int power in new[]{69,70,71})
        {
            var q=new LocalAuctionQuery(0,skip,60002){Client110=true,MinimumOddPower=power,ItemIds=named ? [203u] : []};
            int total=power>70?0:named?32:power==70?64:96;
            var expected=LocalAuctionQueryRules.Search(rows,q,catalog.ItemInfo,now,oddCatalog:catalog.OddCatalog);
            var plan=LocalAuctionQueryRules.Prepare(q,catalog);
            var actual=await store.ReadAuctionPageAsync(plan,now,token);
            Check.Equal(total,expected.Total);
            Check.Equal(total,actual.Total);
            Check.True(expected.Listings.Select(x=>x.Listing.Id).SequenceEqual(actual.Listings.Select(x=>x.Listing.Id)));
            Check.True(actual.Listings.All(x=>plan.Matches(x.Listing,now)));
        }
    }
}
