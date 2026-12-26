using System.Buffers.Binary;
using Serve100.Game;
using Serve100.Host;
using Serve100.Infrastructure.Storage;
using Serve100.Protocol;

namespace Serve100.Tests;

internal static partial class LocalAuctionHostTests
{
    public static IEnumerable<(string,Func<Task>)> MarketCases()
    {
        yield return ("110CN C05 history native keys, ranges, extension and anonymous 224 byte entries",MarketWire);
        yield return ("110CN C05 history MySQL commits, partial cancellation, quote isolation and cold rebuild",MarketHistory);
    }

    private static byte[] MarketKeys(int min,int max,params uint[] ids)
    {
        var w=new PacketWriter().U8(checked((byte)ids.Length));
        foreach(uint id in ids)w.U32(id).I32(999999);
        return w.I32(min).I32(max).I32(48).Raw(new byte[48]).Bytes();
    }
    private static byte[] MarketCategory(ushort category=13006,byte rarity=8,byte low=0,byte high=110,int min=0,int max=int.MaxValue)
        =>new PacketWriter().U16(category).U8(rarity).U8(low).U8(high).I32(min).I32(max).I32(48).Raw(new byte[48]).Bytes();

    private static Task MarketWire()
    {
        byte[] keys=MarketKeys(0,int.MaxValue,Enumerable.Repeat(110U,100).ToArray());
        Check.Equal(861,keys.Length);
        Check.Equal(100,Client110MarketPackets.Read(1841,keys).TemplateIds.Length);
        var category=MarketCategory(13006,2,1,1,101,101);
        Check.Equal(65,category.Length);
        Check.Equal(101,Client110MarketPackets.Read(1842,category).MaximumPrice);
        foreach(var bad in new[]{MarketKeys(0,0),MarketKeys(0,10,0),MarketKeys(0,10,uint.MaxValue),MarketKeys(5,4,110),
            MarketKeys(-1,5,110),MarketKeys(1,1,Enumerable.Repeat(110U,101).ToArray()),keys[..^1],keys.Append((byte)0).ToArray()})
            Check.Throws<ProtocolException>(()=>Client110MarketPackets.Read(1841,bad));
        category[17]=1;Check.Throws<ProtocolException>(()=>Client110MarketPackets.Read(1842,category));
        category[17]=0;category[13]=47;Check.Throws<ProtocolException>(()=>Client110MarketPackets.Read(1842,category));
        Check.Throws<ProtocolException>(()=>Client110MarketPackets.Read(1842,MarketCategory(low:5,high:4)));
        var entry=new Client110MarketEntry(new(0,110,3,0,new byte[119],false),123,101);
        var last=Client110MarketPackets.Reply(Enumerable.Repeat(entry,255).ToArray());
        Check.Equal(2+255*224,last.Length);Check.Equal((byte)255,last[1]);
        Check.Throws<ProtocolException>(()=>Client110MarketPackets.Reply(Enumerable.Repeat(entry,256).ToArray()));
        return Task.CompletedTask;
    }

    private static async Task MarketHistory()
    {
        using var deadline=new CancellationTokenSource(TimeSpan.FromSeconds(90));var token=deadline.Token;
        await using var database=await MySqlTestDatabase.CreateAsync(token);
        await using var lease=await MySqlLocalEntryTests.Activate(database);
        var clock=new Clock();var store=new MySqlStateStore(lease,clock);var catalog=new Catalog();
        store.BindAssetCarryPolicy(catalog);store.BindAuctionPolicy(catalog);
        var seller=await LocalAuctionMySqlTests.Create(store,"cloud:81","SellerMarket",400000,0,new(LocalPlayerTradeTests.Stack,10,new(0,0)),token);
        var buyer=await LocalAuctionMySqlTests.Create(store,"cloud:82","BuyerMarket",100000,0,null,token);
        await using var session=new GameSession(16,new Boot((owner,t)=>LocalAuctionMySqlTests.Create(store,"cloud:83","ViewerMarket",100000,0,null,t,owner)));
        await session.SubmitAsync(new ObserveFrameCommand("Boot"));
        var module=new LocalAuctionModule(store,store,catalog,clock);
        var routes=module.CommandRoutes(client110:true).ToDictionary();
        var replies=new List<WirePacket>();
        var context=new RouteContext(session,(raw,_)=>{
            replies.Add(PacketCodec.Decode(raw,TransportKind.Game,PacketDirection.ServerToClient));
            return ValueTask.CompletedTask;
        },(_,_)=>ValueTask.CompletedTask){Client110Bridge=true};
        ushort sequence=0;
        long now=clock.Current.ToUnixTimeSeconds();
        var keys=MarketKeys(101,101,110,110,999);
        Check.Bytes([1,0],await Query(1841,keys));
        long id=await ListStack(5,101);
        Check.Bytes([1,0],await Query(1842,MarketCategory()));
        await Purchase(id,3,101,false);
        Check.Bytes([1,0],await Query(1841,keys));
        await Purchase(id,3,101,true);
        var partial=await Query(1841,keys);
        CheckFill(partial,0,3,101,now);
        Check.Equal(226,partial.Length);
        Check.True(session.Snapshot.Get<LocalAuctionQuotes>() is null);
        var close=LocalAuctionRules.Close(seller.Account,seller.Assets!,id,false,catalog,now);
        using(var cancel=await store.PrepareAuctionAsync(seller.Account,seller.Assets!,close,catalog,token))
        {cancel.Commit();seller=new(cancel.ProposedAccount,cancel.ProposedAssets);}
        Check.Bytes(partial,await Query(1842,MarketCategory(13006,2,1,1,101,101)));
        Check.Bytes([1,0],await Query(1842,MarketCategory(rarity:3)));
        Check.Bytes([1,0],await Query(1842,MarketCategory(low:2)));
        Check.Bytes([1,0],await Query(1842,MarketCategory(category:13007)));
        Check.Bytes([1,0],await Query(1841,MarketKeys(0,100,110)));
        Check.Bytes([1,0],await Query(1841,MarketKeys(102,999,110)));
        Check.Bytes([1,0],await Query(1841,MarketKeys(1,500,999)));
        clock.Current=clock.Current.AddSeconds(1);
        long next=await ListStack(2,225);
        await Purchase(next,1,225,true);
        await Purchase(next,1,225,true);
        byte[] all=await Query(1842,MarketCategory());
        Check.Equal((byte)3,all[1]);Check.Equal(674,all.Length);
        CheckFill(all,0,1,225,now+1);CheckFill(all,1,1,225,now+1);CheckFill(all,2,3,101,now);
        clock.Current=clock.Current.AddSeconds(-1);
        Check.Bytes(partial,await Query(1842,MarketCategory()));
        clock.Current=clock.Current.AddSeconds(1);
        await using(var db=await database.Factory.OpenAsync(token))
            await MySqlAuctionIndex.RebuildAsync(db,null,token);
        Check.Bytes(all,await Query(1841,MarketKeys(0,int.MaxValue,110)));
        Check.Equal((byte)0,(await Query(1841,keys[..^1]))[0]);
        Check.Bytes(partial,await Query(1841,keys));
        Check.True(session.Snapshot.Get<LocalAuctionQuotes>() is null);

        async Task<long> ListStack(uint quantity,long price)
        {
            var plan=LocalAuctionRules.List(seller.Account,seller.Assets!,new(0,0,121,110,quantity,price),catalog,clock.Current.ToUnixTimeSeconds());
            using var write=await store.PrepareAuctionAsync(seller.Account,seller.Assets!,plan,catalog,token);
            write.Commit();seller=new(write.ProposedAccount,write.ProposedAssets);
            return plan.ListingId;
        }
        async Task Purchase(long listingId,uint count,int price,bool commit)
        {
            var purchase=LocalAuctionRules.Purchase(buyer,seller,seller.Account.Selected!.Id,listingId,count,
                checked((int)count*price),110,0,catalog,clock.Current.ToUnixTimeSeconds());
            using var write=await store.PrepareSocialTransferAsync(purchase,token);
            if(commit){write.Commit();buyer=write.ProposedSender;seller=write.ProposedRecipient;}
        }
        async Task<byte[]> Query(ushort opcode,byte[] body)
        {
            replies.Clear();
            await routes[new(TransportKind.Game,PacketDirection.ClientToServer,1,opcode)].HandleAsync(
                new WirePacket(TransportKind.Game,PacketDirection.ClientToServer,1,opcode,++sequence,false,body,[]),context,token);
            var ack=replies.Single(r=>r.Class==1);
            Check.Equal(opcode,ack.Opcode);Check.Equal(sequence,ack.Sequence);
            return ack.Body;
        }
        static void CheckFill(byte[] body,int index,uint count,int price,long time)
        {
            Check.Equal((byte)1,body[0]);Check.True(body[1]>index);
            var row=body.AsSpan(2+224*index,224);
            Check.Equal(110U,BinaryPrimitives.ReadUInt32LittleEndian(row[2..]));
            Check.Equal(count,BinaryPrimitives.ReadUInt32LittleEndian(row[7..]));
            Check.True(row[186..216].IndexOfAnyExcept((byte)0)<0);
            Check.Equal((uint)time,BinaryPrimitives.ReadUInt32LittleEndian(row[216..]));
            Check.Equal(price,BinaryPrimitives.ReadInt32LittleEndian(row[220..]));
        }
    }
}

internal static partial class LocalAuctionMySqlTests
{
    private static async Task MarketEquipment()
    {
        using var deadline=new CancellationTokenSource(TimeSpan.FromSeconds(90));var token=deadline.Token;
        await using var database=await MySqlTestDatabase.CreateAsync(token);
        await using var lease=await MySqlLocalEntryTests.Activate(database);
        var store=new MySqlStateStore(lease);
        var catalog=new SearchCatalog{Expanded=true};store.BindAssetCarryPolicy(catalog);
        long now=DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        foreach(int n in new[]{0,1})
        {
            var seller=await Create(store,"cloud:"+(81+n),"Equipment"+n,0,0,null,token);
            ushort owner=seller.Account.Selected!.Id;
            var original=SearchListing(owner,4,now);
            var item=original.Item!;
            var attrs=item.Attributes with {QualitySeed=(uint)(1234+n)};
            var sold=original with {Item=item with {Attributes=attrs},Status=LocalAuctionStatus.Sold,Revision=1,UnitPrice=100+n};
            var sale=new LocalAuctionSale(sold.Id,0,500,sold.ItemId,0,1,sold.UnitPrice,5,now-1+n,attrs);
            var ledger=new LocalAuctionState(5,[SearchListing(owner,2,now),sold])
                {Market=LocalAuctionMarketRules.Append(LocalAuctionMarketState.Empty,sale)};
            await SeedSearchAuction(database,owner,ledger,token);
        }
        var plan=LocalAuctionQueryRules.Prepare(new(0,0,13006,2,10,10){Client110=true},catalog);
        var rows=await store.ReadAuctionHistoryAsync(plan,now,token);
        Check.Equal(2,rows.Length);
        var display=Client110MarketPackets.Reply(rows.Select(r=>new Client110MarketEntry(
            LocalAssetsModule.ItemView(r.Item),(uint)r.OccurredAt,(int)r.UnitPrice)).ToArray());
        for(int n=0;n<2;n++)
        {
            int start=2+224*n;
            Check.Equal(110U,BinaryPrimitives.ReadUInt32LittleEndian(display.AsSpan(start+2)));
            Check.Equal((uint)(1235-n),BinaryPrimitives.ReadUInt32LittleEndian(display.AsSpan(start+7)));
            Check.Equal(101-n,BinaryPrimitives.ReadInt32LittleEndian(display.AsSpan(start+220)));
        }
    }
}
