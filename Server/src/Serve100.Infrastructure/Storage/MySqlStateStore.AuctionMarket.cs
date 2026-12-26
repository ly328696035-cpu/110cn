using System.Collections.Immutable;
using System.Text.Json;
using MySqlConnector;
using Serve100.Game;

namespace Serve100.Infrastructure.Storage;

internal sealed partial class MySqlStateStore:ILocalAuctionMarketStore
{
    public async Task<ImmutableArray<LocalAuctionHistoryRow>> ReadAuctionHistoryAsync(LocalAuctionSearchPlan plan,long now,CancellationToken token)
    {
        if(!plan.Query.Client110||plan.Query.Subtype!=0||plan.AllTemplates||now<=0)
            throw new InvalidDataException("Invalid 110CN market query");
        if(plan.TemplateIds.IsEmpty)return [];
        try
        {
            await using var db=await _factory.OpenAsync(token);
            await using var tx=await db.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead,isReadOnly:true,cancellationToken:token);
            // Filter before the native U8 limit. A C1841 key list and a C1842 category both
            // resolve to distinct catalog IDs; neither needs a per-template character scan.
            using var hits=db.CreateCommand();hits.Transaction=tx;
            hits.CommandText="""
                SELECT s.character_id,s.listing_id,s.revision,s.item_id,s.occurred_at,
                    CAST(JSON_EXTRACT(CONVERT(s.payload USING utf8mb4),'$.UnitPrice') AS SIGNED) AS price
                FROM JSON_TABLE(@ids, '$[*]' COLUMNS(id INT PATH '$')) AS t
                JOIN local_auction_sale_index AS s ON s.subtype=0 AND s.item_id=t.id
                WHERE s.occurred_at<=@now
                HAVING price BETWEEN @min AND @max
                ORDER BY s.occurred_at DESC,s.listing_id DESC,s.revision DESC LIMIT 255
                """;
            hits.Parameters.AddWithValue("@ids",JsonSerializer.Serialize(plan.TemplateIds));
            hits.Parameters.AddWithValue("@now",now);
            hits.Parameters.AddWithValue("@min",plan.Query.MinimumPrice);
            hits.Parameters.AddWithValue("@max",plan.Query.MaximumPrice);
            var fills=new List<(ushort Owner,long Id,long Revision,uint Item,long Time,long Price)>();
            await using(var reader=await hits.ExecuteReaderAsync(token))
                while(await reader.ReadAsync(token))
                    fills.Add((checked((ushort)reader.GetInt64(0)),reader.GetInt64(1),reader.GetInt64(2),reader.GetUInt32(3),reader.GetInt64(4),reader.GetInt64(5)));
            if(fills.Count==0){await tx.CommitAsync(token);return [];}

            // The sale index lacks Raw119. Reuse the original escrow, including closed listings,
            // from the same snapshot. A partial fill has its own quantity, independent of the remainder.
            using var ledgers=db.CreateCommand();ledgers.Transaction=tx;
            ledgers.CommandText="""
                SELECT c.id,JSON_EXTRACT(CONVERT(c.gameplay_json USING utf8mb4),'$.Auction')
                FROM JSON_TABLE(@owners, '$[*]' COLUMNS(owner_id INT PATH '$')) AS t
                JOIN local_entry_characters AS c ON c.id=t.owner_id
                """;
            ledgers.Parameters.AddWithValue("@owners",JsonSerializer.Serialize(fills.Select(row=>row.Owner).Distinct()));
            var sales=new Dictionary<(long,long),LocalAuctionSale>();
            var listings=new Dictionary<long,LocalAuctionListing>();
            await using(var reader=await ledgers.ExecuteReaderAsync(token))
                while(await reader.ReadAsync(token))
                {
                    ushort owner=checked((ushort)reader.GetInt64(0));
                    var ledger=JsonSerializer.Deserialize<LocalAuctionState>(reader.GetString(1))
                        ??throw new InvalidDataException("Auction history ledger is missing");
                    LocalAuctionRules.Validate(ledger,owner);
                    foreach(var sale in ledger.Market.Sales)sales.Add((sale.ListingId,sale.ListingRevision),sale);
                    foreach(var listing in ledger.Listings)listings.Add(listing.Id,listing);
                }
            var rows=ImmutableArray.CreateBuilder<LocalAuctionHistoryRow>(fills.Count);
            foreach(var hit in fills)
            {
                if(LocalAuctionRules.SellerCharacter(hit.Id)!=hit.Owner
                    ||!sales.TryGetValue((hit.Id,hit.Revision),out var sale)||sale.Subtype!=0||sale.ItemId!=hit.Item
                    ||sale.OccurredAt!=hit.Time||sale.UnitPrice!=hit.Price
                    ||!listings.TryGetValue(hit.Id,out var listing)||listing.Item is not {} item||listing.ItemId!=hit.Item
                    ||listing.UnitPrice!=hit.Price||listing.Revision<=hit.Revision||sale.OccurredAt<listing.CreatedAt||sale.OccurredAt>=listing.ExpiresAt
                    ||item.Template.Kind!=LocalItemKind.Stackable&&sale.Quantity!=1
                    ||item.Attributes.QualitySeed!=sale.Attributes.QualitySeed||LocalAuctionPriceKey.From(listing)!=LocalAuctionPriceKey.From(sale))
                    throw new InvalidDataException("Auction history differs from the recorded fill");
                rows.Add(new(item with {Count=sale.Quantity},sale.OccurredAt,sale.UnitPrice));
            }
            await tx.CommitAsync(token);
            return rows.MoveToImmutable();
        }
        catch(MySqlException error){token.ThrowIfCancellationRequested();throw new LocalEntryPersistenceException("AuctionHistoryQuery",error);}
    }

    public async Task<LocalAuctionMarketSnapshot> ReadAuctionMarketAsync(uint itemId,byte subtype,CancellationToken token)
    {
        if(itemId is 0 or >int.MaxValue||subtype>1)throw new InvalidDataException("Auction market query fields are invalid");
        try
        {
            await using var db=await _factory.OpenAsync(token);
            using var command=db.CreateCommand();
            command.CommandText="""
                SELECT id,JSON_EXTRACT(CONVERT(gameplay_json USING utf8mb4),'$.Auction.Market')
                FROM local_entry_characters
                WHERE JSON_CONTAINS(JSON_EXTRACT(CONVERT(gameplay_json USING utf8mb4),'$.Auction.Market.Sales[*].ItemId'),CAST(@item AS JSON))
                ORDER BY id
                """;
            command.Parameters.AddWithValue("@item",itemId.ToString(System.Globalization.CultureInfo.InvariantCulture));
            var sales=ImmutableArray.CreateBuilder<LocalAuctionSale>();var days=ImmutableArray.CreateBuilder<LocalAuctionDailyPrice>();
            await using var reader=await command.ExecuteReaderAsync(token);
            while(await reader.ReadAsync(token))
            {
                ushort seller=checked((ushort)reader.GetInt64(0));
                var market=JsonSerializer.Deserialize<LocalAuctionMarketState>(reader.GetString(1))
                    ??throw new InvalidDataException("Auction market profile is absent");
                LocalAuctionMarketRules.Validate(market,seller);
                sales.AddRange(market.Sales.Where(s=>s.ItemId==itemId&&s.Subtype==subtype));
                days.AddRange(market.Daily.Where(d=>d.ItemId==itemId&&d.Subtype==subtype));
            }
            return new(sales.ToImmutable(),days.ToImmutable());
        }
        catch(MySqlException error){token.ThrowIfCancellationRequested();throw new LocalEntryPersistenceException("AuctionMarketQuery",error);}
    }
}
