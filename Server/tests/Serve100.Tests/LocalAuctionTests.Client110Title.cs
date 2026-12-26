using System.Buffers.Binary;
using System.Collections.Immutable;
using Serve100.Game;
using Serve100.Infrastructure.Resources;
using Serve100.Infrastructure.Storage;
using Serve100.Protocol;

namespace Serve100.Tests;

internal sealed class Client110TitleCatalog:ILocalAuctionCatalog
{
    public LocalAuctionTitleOptions TitleOptions {get;}=LocalAuctionCatalog.ParseTitleOptions("""
        [index]
        10001 1 2 100 `[swordman]` 4 1 `[archer]` 48 2 2 1 100 `[at swordman]` 48 1
        [/index]
        [index]
        10002 1 1 100 `[archer]` 57 1
        [/index]
        """,new string('B',64));
    public void Prepare(IEnumerable<uint> ids){}
    public LocalAuctionSearchItem? ItemInfo(uint id)=>id==203?new(2,1,12500):null;
    public IEnumerable<KeyValuePair<uint,LocalAuctionSearchItem>> SearchItems(){yield return new(203,ItemInfo(203)!);}
    public long GoldAmount(uint id)=>0;
    public long GoldCarryLimit(byte level)=>int.MaxValue;
    public long ItemWeight(uint id)=>1;
    public LocalPlayerMailAttachmentPolicy? Attachment(uint id)=>null;
    public static LocalAuctionListing Listing(ushort seller,int ordinal,long now,ushort option,ushort table=10001,char hash='B')
    {
        var template=new LocalItemTemplate(203,LocalItemKind.Equipment,9,56,13,1,0,1,ushort.MaxValue,new('A',64))
            {WornSlotIsNative=true,WeaponQualification=LocalWeaponQualification.None};
        var raw=new byte[119];raw[13]=1;
        var item=new LocalItemAsset(Guid.NewGuid(),template,1,0,9,new(432,0,Binding:1),[..raw],[]);
        if(option!=0)item=LocalTitleEnchantCore.WithState(item,new(table,option,new string(hash,64)));
        return new(((long)seller<<32)|(uint)ordinal,0,item,203,1,100+ordinal,0,now-10,now+300);
    }
}

internal static partial class LocalAuctionHostTests
{
    private static async Task TitleSearchQuotes()
    {
        var catalog=new Client110TitleCatalog();
        var q=new LocalAuctionQuery(0,0,12500){Client110=true,JobFilter=16,TitleSkillId=48};
        Check.Throws<InvalidDataException>(()=>LocalAuctionQueryRules.Prepare(q with {Category=60001},catalog));
        Check.Throws<InvalidDataException>(()=>LocalAuctionQueryRules.Prepare(q with {Category=12502},catalog));
        Check.Throws<InvalidDataException>(()=>LocalAuctionQueryRules.Prepare(q with {TitleSkillId=512},catalog));
        Check.Throws<InvalidDataException>(()=>LocalAuctionQueryRules.Prepare(q with {JobFilter=255},catalog));
        Check.Throws<InvalidDataException>(()=>LocalAuctionQueryRules.Prepare(q with {TitleSkillId=-1},catalog));
        var plan=LocalAuctionQueryRules.Prepare(q,catalog);
        Check.False(plan.Matches(Client110TitleCatalog.Listing(2,1,100,1,hash:'D'),100));
        Check.False(plan.Matches(Client110TitleCatalog.Listing(2,1,100,1,10002),100));
        foreach(ushort op in new ushort[]{186,187})
        {
            byte[] Body(ushort category,byte job,int skill)
            {
                var body=JadeSearchBody(op,0,job,category);
                BinaryPrimitives.WriteInt32LittleEndian(body.AsSpan(body.Length-(op==186?9:5)),skill);
                return body;
            }
            Check.Equal(48,LocalAuctionPackets.ReadSearch110(op,Body(12500,16,48)).TitleSkillId);
            await using var f=new AuctionWindow(catalog:catalog);
            await f.BootAsync();
            var route=f.Context with {Client110Bridge=true};
            long now=f.Clock.Current.ToUnixTimeSeconds();
            var lot=Client110TitleCatalog.Listing(2,1,now,1);
            f.Store.Page=()=>new(1,[new("cloud:2",2,"seller",lot)],[]);
            Check.Equal("LocalAuctionRead",await f.Send(op,Body(12500,16,48),1,route));
            Check.Equal("LocalAuctionRejected",await f.Send(op,Body(12500,0,48),2,route));
            Check.Equal(0,f.Context.Session.Snapshot.Get<LocalAuctionQuotes>()?.Entries.Count??0);
            Check.Equal("LocalAuctionRead",await f.Send(op,Body(12501,17,4),3,route));
            lot=Client110TitleCatalog.Listing(2,2,now,2);
            Check.Equal("LocalAuctionRejected",await f.Send(op,Body(12517,99,48),4,route));
            Check.Equal("LocalAuctionRead",await f.Send(op,Body(12502,255,0),5,route));
            lot=Client110TitleCatalog.Listing(2,3,now,0);
            Check.Equal("LocalAuctionRejected",await f.Send(op,Body(12502,11,48),6,route));
            Check.Equal("LocalAuctionRead",await f.Send(op,Body(12500,17,0),7,route));
            Check.Equal(lot.Id,f.Context.Session.Snapshot.Get<LocalAuctionQuotes>()!.Entries.Keys.Single());
        }
    }
}

internal static partial class LocalAuctionMySqlTests
{
    private static async Task TitleSearchPages()
    {
        using var deadline=new CancellationTokenSource(TimeSpan.FromSeconds(90));var token=deadline.Token;
        await using var database=await MySqlTestDatabase.CreateAsync(token);
        await using var lease=await MySqlLocalEntryTests.Activate(database);
        var catalog=new Client110TitleCatalog();var store=new MySqlStateStore(lease);
        store.BindAssetCarryPolicy(catalog);
        var account=await Create(store,"cloud:91","TitleSeller",0,0,null,token);
        ushort seller=account.Account.Selected!.Id;
        long now=DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var lots=Enumerable.Range(1,87).Select(i=>i switch
        {
            <=5=>Client110TitleCatalog.Listing(seller,i,now,0),
            <=10=>Client110TitleCatalog.Listing(seller,i,now,2),
            <=15=>Client110TitleCatalog.Listing(seller,i,now,1,10002),
            <=17=>Client110TitleCatalog.Listing(seller,i,now,1,hash:'F'),
            _=>Client110TitleCatalog.Listing(seller,i,now,1)
        }).ToImmutableArray();
        await SeedSearchAuction(database,seller,new(100,lots),token);
        var q=new LocalAuctionQuery(0,0,12500){Client110=true,JobFilter=16,TitleSkillId=48};
        await Verify(q,70,18);
        await Verify(q with {ItemIds=[203u],Offset=60},70,78);
        await Verify(q with {Offset=70},70,88);
        await Verify(q with {Category=12502,JobFilter=255},5,6);
        await Verify(q with {Category=12517,TitleSkillId=0},75,11);
        await Verify(q with {TitleSkillId=0,JobFilter=255},87,1);
        async Task Verify(LocalAuctionQuery query,int total,int start)
        {
            var plan=LocalAuctionQueryRules.Prepare(query,catalog);
            var page=await store.ReadAuctionPageAsync(plan,now,token);
            Check.Equal(total,page.Total);
            var expected=lots.Skip(start-1).Where(l=>plan.Matches(l,now)).Take(Math.Min(60,total-query.Offset));
            Check.True(page.Listings.Select(v=>v.Listing.Id).SequenceEqual(expected.Select(l=>l.Id)));
            Check.True(page.Listings.All(v=>plan.Matches(v.Listing,now)));
        }
    }
}
