using System.Buffers.Binary;
using System.Collections.Immutable;
using Serve100.Game;
using Serve100.Infrastructure.Storage;
using Serve100.Protocol;

namespace Serve100.Tests;

internal sealed class Client110CompassCatalog:ILocalAuctionCatalog
{
    public const uint Id=400410176;
    public LocalAuctionSearchItem? ItemInfo(uint id)=>id==Id?new(2,1,60011):null;
    public IEnumerable<KeyValuePair<uint,LocalAuctionSearchItem>> SearchItems()=>[new(Id,ItemInfo(Id)!)];
    public void Prepare(IEnumerable<uint> ids){}
    public long GoldAmount(uint id)=>0;
    public long GoldCarryLimit(byte level)=>int.MaxValue;
    public long ItemWeight(uint id)=>1;
    public LocalPlayerMailAttachmentPolicy? Attachment(uint id)=>null;
    public static LocalAuctionListing Listing(ushort seller,int ordinal,long now,LocalWeiyangCompassState compass)
    {
        var item=LocalPlayerTradeTests.WeiyangItem(2);
        item=item with {Attributes=item.Attributes with {WeiyangCompass=compass}};
        return new(((long)seller<<32)|(uint)ordinal,0,item,Id,1,ordinal,0,now-10,now+300);
    }
}

internal static partial class LocalAuctionHostTests
{
    private static byte[] CompassBody(ushort op,params (int Index,byte[] Buffs)[] groups)
    {
        byte[] body=JadeSearchBody(op,0,category:60010);
        if(op==186)BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(10),Client110CompassCatalog.Id);
        var filter=body.AsSpan(op==186?27:21,168);
        filter[4]=checked((byte)groups.Length);
        foreach(var group in groups)group.Buffs.CopyTo(filter[(8+20*group.Index)..]);
        return body;
    }

    private static Task CompassGroups()
    {
        foreach(ushort op in new ushort[]{186,187})
        {
            Check.Equal(0,LocalAuctionPackets.ReadSearch110(op,CompassBody(op)).CompassSelectors.Length);
            var exact=CompassBody(op,(1,[146,173]),(7,[146]));
            var wire=LocalAuctionPackets.ReadSearch110(op,exact);
            Check.False(wire.HasUnsupportedAdvancedFilter);
            Check.Equal(2,wire.CompassSelectors.Length);
            Check.Bytes([146,173],wire.CompassSelectors[0]);Check.Bytes([146],wire.CompassSelectors[1]);
            var all=CompassBody(op,Enumerable.Range(0,8).Select(i=>(i,Enumerable.Range(1,20).Select(n=>(byte)(n+i*20)).ToArray())).ToArray());
            Check.Equal((byte)160,LocalAuctionPackets.ReadSearch110(op,all).CompassSelectors[7][19]);
            foreach(var offset in new[]{0,4,5,6,7,8,31,167})
            {
                byte[] bad=exact.ToArray();bad[(op==186?27:21)+offset]=1;
                Check.Throws<ProtocolException>(()=>LocalAuctionPackets.ReadSearch110(op,bad));
            }
        }
        // Overlap is order independent. A single matching slot cannot satisfy two filters.
        ImmutableArray<ImmutableArray<byte>> groups=[[146,173],[146]];
        Check.True(LocalAuctionCompassFilter.Matches(groups,new(146,173)));
        Check.True(LocalAuctionCompassFilter.Matches(groups,new(173,146)));
        Check.False(LocalAuctionCompassFilter.Matches(groups,new(146,NormalMonsterCount:173)));
        Check.True(LocalAuctionCompassFilter.Matches([[146],[146]],new(146,146)));
        Check.False(LocalAuctionCompassFilter.Matches([[146],[146]],new(146,Native8:146)));
        return Task.CompletedTask;
    }

    private static async Task CompassQuotes()
    {
        foreach(ushort op in new ushort[]{186,187})
        {
            await using var f=new AuctionWindow(catalog:new Client110CompassCatalog());
            await f.BootAsync();
            var route=f.Context with {Client110Bridge=true};
            long now=f.Clock.Current.ToUnixTimeSeconds();
            var lot=Client110CompassCatalog.Listing(2,1,now,new(146,175));
            f.Store.Page=()=>new(1,[new("cloud:2",2,"seller",lot)],[]);
            var body=CompassBody(op,(1,[146,173]),(7,[146]));
            Check.Equal("LocalAuctionRejected",await f.Send(op,body,1,route));
            Check.Equal(0,f.Context.Session.Snapshot.Get<LocalAuctionQuotes>()?.Entries.Count??0);
            lot=Client110CompassCatalog.Listing(2,2,now,new(146,173));
            Check.Equal("LocalAuctionRead",await f.Send(op,body,2,route));
            Check.True(f.Context.Session.Snapshot.Get<LocalAuctionQuotes>()?.Entries.ContainsKey(lot.Id)==true);
        }
    }
}

internal static partial class LocalAuctionMySqlTests
{
    private static async Task CompassPages()
    {
        using var deadline=new CancellationTokenSource(TimeSpan.FromSeconds(90));var token=deadline.Token;
        await using var database=await MySqlTestDatabase.CreateAsync(token);
        await using var lease=await MySqlLocalEntryTests.Activate(database);
        var store=new MySqlStateStore(lease);
        var catalog=new Client110CompassCatalog();store.BindAssetCarryPolicy(catalog);
        var account=await Create(store,"cloud:91","CompassSeller",0,0,null,token);
        ushort owner=account.Account.Selected!.Id;
        long now=DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var lots=Enumerable.Range(1,97).Select(i=>Client110CompassCatalog.Listing(owner,i,now,
            i%3==0?new(146,175):new(146,173))).ToImmutableArray();
        await SeedSearchAuction(database,owner,new(98,lots),token);
        foreach(bool keyed in new[]{true,false})
        foreach(int offset in new[]{0,60,65})
        {
            var query=new LocalAuctionQuery(0,offset,60010)
            {
                Client110=true,ItemIds=keyed?[Client110CompassCatalog.Id]:[],CompassSelectors=[[173,146],[146]]
            };
            var plan=LocalAuctionQueryRules.Prepare(query,catalog);
            var page=await store.ReadAuctionPageAsync(plan,now,token);
            Check.Equal(65,page.Total);
            var expected=lots.Where(l=>l.UnitPrice%3!=0).Skip(offset).Take(60);
            Check.True(page.Listings.Select(r=>r.Listing.Id).SequenceEqual(expected.Select(l=>l.Id)));
            Check.True(page.Listings.All(r=>plan.Matches(r.Listing,now)));
        }
    }
}
