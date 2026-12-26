using System.Collections.Immutable;
using Serve100.Game;
using Serve100.Infrastructure.Storage;
using Serve100.Protocol;

namespace Serve100.Tests;

internal static partial class LocalAuctionHostTests
{
    private static byte[] JadeOptionsBody(ushort op,ushort category,int power,params (byte Id,byte Minimum)[] selectors)
    {
        byte[] body=JadeSearchBody(op,power,category:category);
        int at=op==186?27:21;
        if(op==186&&category==60001)body[10]=101;
        body[at+4]=checked((byte)selectors.Length);
        for(int j=0;j<selectors.Length;j++)
        {
            body[at+8+j]=selectors[j].Id;
            body[at+12+j]=selectors[j].Minimum;
        }
        return body;
    }

    private static Task JadeOptionLayout()
    {
        foreach(ushort op in new ushort[]{186,187})
        {
            var body=JadeOptionsBody(op,60001,0,(19,128),(19,251),(6,0),(6,127));
            var real=LocalAuctionPackets.ReadSearch110(op,body);
            Check.True(real.OddSelectors.Select(s=>s.Minimum).SequenceEqual(new[]{-128,-5,0,127}));
            Check.True(!real.HasUnsupportedAdvancedFilter);
            var other=JadeOptionsBody(op,60008,1,(19,255),(19,0));
            var decoded=LocalAuctionPackets.ReadSearch110(op,other);
            Check.Equal(255,decoded.OddSelectors[0].Minimum);
            Check.Equal(0,decoded.OddSelectors[1].Minimum);
            Check.Equal(1,decoded.MinimumOddPower);
            int at=op==186?27:21;
            foreach(int offset in new[]{0,5,6,10,14,20,167})
            {
                var bad=other.ToArray();bad[at+offset]=1;
                Check.Throws<ProtocolException>(()=>LocalAuctionPackets.ReadSearch110(op,bad));
            }
            body[at+4]=5;Check.Throws<ProtocolException>(()=>LocalAuctionPackets.ReadSearch110(op,body));
            body[at+4]=4;body[at+9]=0;Check.Throws<ProtocolException>(()=>LocalAuctionPackets.ReadSearch110(op,body));
        }
        var catalog=new Client110JadeCatalog();
        var q=new LocalAuctionQuery(0,0,60001){Client110=true,OddSelectors=[new(19,-5),new(19,4)]};
        LocalAuctionSearchPlan plan=LocalAuctionQueryRules.Prepare(q,catalog);
        Check.Throws<InvalidDataException>(()=>LocalAuctionQueryRules.Prepare(q with {Client110=false},catalog));
        Check.Throws<InvalidDataException>(()=>LocalAuctionQueryRules.Prepare(q with {OddSelectors=[new(255,1)]},catalog));
        Check.Throws<InvalidDataException>(()=>LocalAuctionQueryRules.Prepare(q with {Category=60002},catalog));
        Check.Throws<InvalidDataException>(()=>LocalAuctionQueryRules.Prepare(q with {MinimumOddPower=1},catalog));
        var lot=Client110JadeCatalog.Listing(2,1,100,101,4);
        Check.False(plan.Matches(lot,100));
        LocalAuctionListing WithFourth(int value)
        {
            var item=lot.Item!;
            var odd=item.Attributes.WeiyangOdd! with {Fourth=new(19,value,0)};
            return lot with {Item=item with {Attributes=item.Attributes with {WeiyangOdd=odd}}};
        }
        Check.True(plan.Matches(WithFourth(-5),100));
        Check.False(plan.Matches(WithFourth(-6),100));
        return Task.CompletedTask;
    }

    private static async Task JadeOptionQuotes()
    {
        foreach(ushort op in new ushort[]{186,187})
        {
            await using var f=new AuctionWindow(catalog:new Client110JadeCatalog());
            await f.BootAsync();
            var route=f.Context with {Client110Bridge=true};
            long now=f.Clock.Current.ToUnixTimeSeconds();
            var lot=Client110JadeCatalog.Listing(2,1,now,203,20);
            f.Store.Page=()=>new(1,[new("cloud:2",2,"seller",lot)],[]);
            Check.True(LocalWeiyangOddNativeTypes.TryGetTypeId("super armor",out byte armor));
            Check.Equal("LocalAuctionRejected",await f.Send(op,JadeOptionsBody(op,60002,70,(19,20),(armor,61)),1,route));
            Check.Equal("LocalAuctionRejected",await f.Send(op,JadeOptionsBody(op,60002,70,(19,20),(19,0)),2,route));
            Check.Equal(0,f.Context.Session.Snapshot.Get<LocalAuctionQuotes>()?.Entries.Count??0);
            Check.Equal("LocalAuctionRead",await f.Send(op,JadeOptionsBody(op,60002,70,(armor,60),(19,20)),3,route));
            Check.True(f.Context.Session.Snapshot.Get<LocalAuctionQuotes>()?.Entries.ContainsKey(lot.Id)==true);
            lot=Client110JadeCatalog.Listing(2,2,now,101,-5);
            Check.Equal("LocalAuctionRejected",await f.Send(op,JadeOptionsBody(op,60001,0,(19,252)),4,route));
            Check.Equal("LocalAuctionRead",await f.Send(op,JadeOptionsBody(op,60001,0,(19,251)),5,route));
            var quotes=f.Context.Session.Snapshot.Get<LocalAuctionQuotes>()!;
            Check.Equal(lot.Id,quotes.Entries.Keys.Single());
        }
    }
}

internal static partial class LocalAuctionMySqlTests
{
    private static async Task JadeOptionPages()
    {
        using var deadline=new CancellationTokenSource(TimeSpan.FromSeconds(90));var token=deadline.Token;
        await using var database=await MySqlTestDatabase.CreateAsync(token);
        await using var lease=await MySqlLocalEntryTests.Activate(database);
        var catalog=new Client110JadeCatalog();var store=new MySqlStateStore(lease);
        store.BindAssetCarryPolicy(catalog);
        var account=await Create(store,"cloud:91","JadeSeller",0,0,null,token);
        ushort seller=account.Account.Selected!.Id;
        long now=DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var lots=Enumerable.Range(1,98).Select(i=>i switch
        {
            <=4=>Client110JadeCatalog.Listing(seller,i,now,101,-6),
            <=8=>Client110JadeCatalog.Listing(seller,i,now,101,-5),
            <=13=>Client110JadeCatalog.Listing(seller,i,now,203,139),
            <=97=>Client110JadeCatalog.Listing(seller,i,now,203,140),
            _=>Client110JadeCatalog.Listing(seller,i,now,102,100)
        }).ToImmutableArray();
        await SeedSearchAuction(database,seller,new(100,lots),token);
        Check.True(LocalWeiyangOddNativeTypes.TryGetTypeId("super armor",out byte armor));
        foreach(bool named in new[]{false,true})
        {
            var real=new LocalAuctionQuery(0,0,60001){Client110=true,OddSelectors=[new(19,-5)],ItemIds=named ? [101u] : []};
            await Verify(real,4,5);
            await Verify(real with {OddSelectors=[new(19,-128)]},8,1);
            var jade=new LocalAuctionQuery(0,0,60002){Client110=true,MinimumOddPower=129,
                OddSelectors=[new(19,140),new(armor,60)],ItemIds=named ? [203u] : []};
            await Verify(jade,84,14);
            await Verify(jade with {Offset=60},84,74);
            await Verify(jade with {Offset=84},84,98);
            await Verify(jade with {MinimumOddPower=131},0,1);
            await Verify(jade with {MinimumOddPower=0,OddSelectors=[new(19,0)]},89,9);
            await Verify(jade with {MinimumOddPower=0,OddSelectors=[new(19,0),new(19,0)]},0,1);
        }
        async Task Verify(LocalAuctionQuery q,int total,int start)
        {
            var plan=LocalAuctionQueryRules.Prepare(q,catalog);
            var page=await store.ReadAuctionPageAsync(plan,now,token);
            Check.Equal(total,page.Total);
            Check.True(page.Listings.Select(v=>v.Listing.Id).SequenceEqual(lots.Skip(start-1)
                .Take(Math.Min(60,total-q.Offset)).Select(l=>l.Id)));
            Check.True(page.Listings.All(v=>plan.Matches(v.Listing,now)));
        }
    }
}
