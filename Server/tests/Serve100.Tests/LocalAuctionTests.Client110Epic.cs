using System.Buffers.Binary;
using System.Collections.Immutable;
using Serve100.Game;
using Serve100.Infrastructure.Resources;
using Serve100.Infrastructure.Storage;
using Serve100.Protocol;

namespace Serve100.Tests;

internal sealed class Client110EpicSearchCatalog:ILocalAuctionCatalog
{
    public LocalAuctionEpicOptions EpicOptions {get;}=Read();
    public static LocalAuctionEpicOptions Read(string list="40001 `a.etc` 40002 `b.etc` 40003 `c.etc`")
        =>LocalAuctionCatalog.ReadEpicOptions(path=>Path.GetFileName(path) switch
        {
            "newrandomoption.lst"=>list,
            "randomoptionlevelinfo.etc"=>"[equipment damage info] 1 2 0 1 135 269 2 142 286 [/equipment damage info] "
                +"[equipment damage info] 1 2 110 1 386 773 [/equipment damage info] "
                +"[equipment buff info] 3 1 0 1 312 2 318 [/equipment damage info]",
            "a.etc"=>"[random option level info index] 1 2 3 1",
            "b.etc"=>"[random option level info index] 1 1 3 1",
            "c.etc"=>"[random option level info] 0 1 22 48 [/random option level info] [random option level info] 1 1 42 88 [/random option level info]",
            _=>null
        });
    public bool Remodel {get;set;}
    public bool IsRemodel(uint id)=>id==203&&Remodel;
    public void Prepare(IEnumerable<uint> ids){}
    public LocalAuctionSearchItem? ItemInfo(uint id)=>id==203?new(4,105,11101):null;
    public IEnumerable<KeyValuePair<uint,LocalAuctionSearchItem>> SearchItems()=>[new(203,ItemInfo(203)!)];
    public long GoldAmount(uint id)=>0;
    public long GoldCarryLimit(byte level)=>int.MaxValue;
    public long ItemWeight(uint id)=>1;
    public LocalPlayerMailAttachmentPolicy? Attachment(uint id)=>null;
    public static LocalAuctionListing Listing(ushort seller,int ordinal,long now,LocalEpic110OptionState? options)
    {
        var template=new LocalItemTemplate(203,LocalItemKind.Equipment,9,56,14,1,36,105,ushort.MaxValue,new('A',64))
            {WornSlotIsNative=true,WeaponQualification=LocalWeaponQualification.None};
        var raw=new byte[119];raw[13]=1;
        if(ordinal is >=7 and <=18){raw[19]=1;raw[20]=2;}
        var item=new LocalItemAsset(Guid.NewGuid(),template,1,0,9,new(432,0,Binding:1,AmplificationType:raw[19],AmplificationValue:raw[20])
            {Epic110Options=options},[..raw],[]);
        return new(((long)seller<<32)|(uint)ordinal,0,item,203,1,100+ordinal,0,now-10,now+300);
    }
}

internal static partial class LocalAuctionHostTests
{
    private static async Task EpicSearchQuotes()
    {
        var catalog=new Client110EpicSearchCatalog();
        var q=new LocalAuctionQuery(0,0,11000){Client110=true,EpicSelectors=[new(40002,2,0),new(40001,2,0)]};
        Check.Throws<InvalidDataException>(()=>LocalAuctionQueryRules.Prepare(q with {EpicSelectors=[default]},catalog));
        Check.Throws<InvalidDataException>(()=>LocalAuctionQueryRules.Prepare(q with {EpicSelectors=[..Enumerable.Repeat(new LocalAuctionEpicSelector(40001,2,0),7)]},catalog));
        Check.Throws<InvalidDataException>(()=>LocalAuctionQueryRules.Prepare(q with {Client110=false},catalog));
        Check.Throws<InvalidDataException>(()=>Client110EpicSearchCatalog.Read("40001 `a` 40001 `b`"));
        foreach(ushort op in new ushort[]{186,187})
        {
            byte[] Body(ushort first,ushort last,ushort mode=2,int value=0)
            {
                var body=JadeSearchBody(op,0,category:11000);
                var tail=body.AsSpan(body.Length-(op==186?58:54),48);
                BinaryPrimitives.WriteUInt16LittleEndian(tail,mode);
                BinaryPrimitives.WriteInt32LittleEndian(tail[12..],value);
                BinaryPrimitives.WriteUInt16LittleEndian(tail[36..],first);
                BinaryPrimitives.WriteUInt16LittleEndian(tail[46..],last);
                return body;
            }
            Check.True(LocalAuctionPackets.ReadSearch110(op,Body(40002,40001)).EpicSelectors.Select(x=>x.OptionId).SequenceEqual(q.EpicSelectors.Select(x=>x.OptionId)));
            await using var f=new AuctionWindow(catalog:catalog);
            await f.BootAsync();
            var route=f.Context with {Client110Bridge=true};
            long now=f.Clock.Current.ToUnixTimeSeconds();
            var lot=Client110EpicSearchCatalog.Listing(2,1,now,new(Option0:40001){Option5=40002});
            f.Store.Page=()=>new(1,[new("cloud:2",2,"seller",lot)],[]);
            Check.Equal("LocalAuctionRead",await f.Send(op,Body(40002,40001),1,route));
            Check.Equal("LocalAuctionRejected",await f.Send(op,Body(40001,40001),2,route));
            Check.Equal(0,f.Context.Session.Snapshot.Get<LocalAuctionQuotes>()?.Entries.Count??0);
            Check.Equal("LocalAuctionRejected",await f.Send(op,Body(40001,40003),3,route));
            Check.Equal("LocalAuctionRejected",await f.Send(op,Body(65535,0),4,route));
            Check.Equal("LocalAuctionRejected",await f.Send(op,Body(40001,0,3),5,route));
            Check.Equal("LocalAuctionRejected",await f.Send(op,Body(40001,0,1,-1),6,route));
            Check.Equal("LocalAuctionRead",await f.Send(op,Body(0,40001,0,135),7,route));
            Check.Equal("LocalAuctionRejected",await f.Send(op,Body(0,40001,0,136),8,route));
            Check.Equal("LocalAuctionRead",await f.Send(op,Body(40001,0,1,312),9,route));
            Check.Equal("LocalAuctionRejected",await f.Send(op,Body(40001,0,1,313),10,route));
            lot=Client110EpicSearchCatalog.Listing(2,2,now,null);
            Check.Equal("LocalAuctionRejected",await f.Send(op,Body(0,40001),11,route));
            Check.Equal("LocalAuctionRead",await f.Send(op,Body(0,0),12,route));
            Check.Equal(lot.Id,f.Context.Session.Snapshot.Get<LocalAuctionQuotes>()!.Entries.Keys.Single());
            byte[] Kind(byte kind)
            {
                var body=Body(0,0);
                body[body.Length-(op==186?235:231)]=kind;
                return body;
            }
            Check.Equal("LocalAuctionRead",await f.Send(op,Kind(0),13,route));
            Check.Equal("LocalAuctionRejected",await f.Send(op,Kind(2),14,route));
            catalog.Remodel=true;
            Check.Equal("LocalAuctionRead",await f.Send(op,Kind(2),15,route));
            Check.Equal("LocalAuctionRejected",await f.Send(op,Kind(0),16,route));
            catalog.Remodel=false;
            lot=Client110EpicSearchCatalog.Listing(2,7,now,null);
            Check.Equal("LocalAuctionRead",await f.Send(op,Kind(1),17,route));
            Check.Equal("LocalAuctionRejected",await f.Send(op,Kind(4),18,route));
        }
    }
}

internal static partial class LocalAuctionMySqlTests
{
    private static async Task EpicSearchPages()
    {
        using var deadline=new CancellationTokenSource(TimeSpan.FromSeconds(90));var token=deadline.Token;
        await using var database=await MySqlTestDatabase.CreateAsync(token);
        await using var lease=await MySqlLocalEntryTests.Activate(database);
        var catalog=new Client110EpicSearchCatalog();var store=new MySqlStateStore(lease);
        store.BindAssetCarryPolicy(catalog);
        var account=await Create(store,"cloud:92","EpicSeller",0,0,null,token);
        ushort seller=account.Account.Selected!.Id;
        long now=DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var lots=Enumerable.Range(1,96).Select(i=>Client110EpicSearchCatalog.Listing(seller,i,now,i switch
        {
            <=6=>null,
            <=18=>new(Option0:40001,Option1:40003),
            <=24=>new(Option1:40002,Option2:40002),
            _=>new(Option1:40002){Option4=40003,Option5=40001}
        })).ToImmutableArray();
        await SeedSearchAuction(database,seller,new(100,lots),token);
        var q=new LocalAuctionQuery(0,0,11000){Client110=true,EpicSelectors=[new(40002,2,0),new(40001,2,0)]};
        await Verify(q,72,25);
        await Verify(q with {ItemIds=[203u],Offset=60},72,85);
        await Verify(q with {Offset=72},72,97);
        await Verify(q with {EpicSelectors=[new(40002,2,0),new(40002,2,0)]},6,19);
        var includeGap=q with {EpicSelectors=[new(40003,1,48)]};
        await Verify(includeGap,84,7,excludeDouble:true);
        await Verify(includeGap with {Offset=60},84,73);
        await Verify(q with {EpicSelectors=[new(40003,1,49)]},0,97);
        await Verify(q with {EpicSelectors=[new(0,0,135),new(40002,2,0),new(40003,2,0)]},72,25);
        await Verify(q with {EpicSelectors=[]},96,1);
        await Verify(q with {EpicSelectors=[],UpgradeKind=1},12,7);
        await Verify(q with {EpicSelectors=[new(40003,1,48)],UpgradeKind=1},12,7);
        await Verify(q with {UpgradeKind=0},72,25);
        await Verify(q with {UpgradeKind=2},0,97);
        catalog.Remodel=true;
        await Verify(q with {UpgradeKind=2},72,25);
        async Task Verify(LocalAuctionQuery query,int total,int first,bool excludeDouble=false)
        {
            var plan=LocalAuctionQueryRules.Prepare(query,catalog);
            var page=await store.ReadAuctionPageAsync(plan,now,token);
            Check.Equal(total,page.Total);
            Check.True(page.Listings.Select(v=>v.Listing.Id).SequenceEqual(
                lots.Skip(first-1).Where(l=>!excludeDouble||(uint)l.Id is <19 or >24)
                    .Take(Math.Min(60,total-query.Offset)).Select(l=>l.Id)));
            Check.True(page.Listings.All(v=>plan.Matches(v.Listing,now)));
        }
    }
}
