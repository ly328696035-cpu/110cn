using System.Collections.Immutable;
using System.Data;
using System.Text.Json;
using MySqlConnector;
using Serve100.Game;

namespace Serve100.Infrastructure.Storage;

internal sealed partial class MySqlStateStore
{
    public async Task<LocalAuctionSearchPage> ReadAuctionPageAsync(LocalAuctionSearchPlan plan,long now,CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if(now<=0||plan.Query.Offset<0||plan.Query.Subtype>1||plan.TemplateIds.IsDefault||plan.OptionIds.IsDefault
            ||plan.TemplateIds.Any(id=>id==0)||plan.AllTemplates&&plan.Query.Subtype!=1)
            throw new InvalidDataException("Auction search plan is invalid");
        if(!plan.AllTemplates&&plan.TemplateIds.IsEmpty)return new(0,[],[]);
        try
        {
            await using var db=await _factory.OpenAsync(token);
            await using var tx=await db.BeginTransactionAsync(IsolationLevel.RepeatableRead,isReadOnly:true,cancellationToken:token);
            using var query=db.CreateCommand();query.Transaction=tx;
            bool explicitTemplates=!plan.AllTemplates&&(plan.TemplateIds.Length==1||!plan.Query.ItemIds.IsEmpty);
            string index=explicitTemplates?"auction_active_template":"auction_active_price";
            string source=$"FROM local_auction_active_index AS l FORCE INDEX ({index})";
            if(!plan.AllTemplates&&!explicitTemplates)
            {
                source+=" STRAIGHT_JOIN (SELECT DISTINCT template_id FROM JSON_TABLE(@templates, '$[*]' COLUMNS(template_id INT PATH '$')) AS ids) AS t ON t.template_id=l.item_id";
                query.Parameters.AddWithValue("@templates",JsonSerializer.Serialize(plan.TemplateIds));
            }
            source+=" WHERE l.subtype=@subtype AND l.expires_at>@now AND l.expires_at<=@latestEnd";
            query.Parameters.AddWithValue("@latestEnd",checked(now+LocalAuctionRules.LifetimeSeconds));
            query.Parameters.AddWithValue("@subtype",plan.Query.Subtype);query.Parameters.AddWithValue("@now",now);
            if(explicitTemplates)
            {
                var names=plan.TemplateIds.Select((id,i)=>{string name=$"@template{i}";query.Parameters.AddWithValue(name,id);return name;});
                source+=" AND l.item_id IN ("+string.Join(',',names)+")";
            }
            if(plan.Query.Subtype==0)
            {
                source+=" AND l.unit_price BETWEEN @minPrice AND @maxPrice";
                query.Parameters.AddWithValue("@minPrice",plan.Query.MinimumPrice);
                query.Parameters.AddWithValue("@maxPrice",plan.Query.MaximumPrice);
                source+=" AND l.reinforcement BETWEEN @minUpgrade AND @maxUpgrade AND l.forge BETWEEN @minForge AND @maxForge";
                query.Parameters.AddWithValue("@minUpgrade",plan.Query.MinimumUpgrade);query.Parameters.AddWithValue("@maxUpgrade",plan.Query.MaximumUpgrade);
                query.Parameters.AddWithValue("@minForge",plan.Query.MinimumForge);query.Parameters.AddWithValue("@maxForge",plan.Query.MaximumForge);
                // Use the frozen listing template before COUNT and LIMIT. Archer has a
                // separate flag because the original mask stores only jobs 0 through 15.
                byte job=plan.Query.JobFilter;
                if(!plan.Query.HasTitleFilter&&job!=byte.MaxValue)
                {
                    const string jobs="CAST(JSON_EXTRACT(CONVERT(l.payload USING utf8mb4),'$.Item.Template.UsableJobs') AS UNSIGNED)";
                    if(job==16)
                        source+=$" AND ({jobs}=65535 OR JSON_EXTRACT(CONVERT(l.payload USING utf8mb4),'$.Item.Template.ArcherPermitted')=CAST('true' AS JSON))";
                    else
                    {
                        source+=$" AND ({jobs} & @jobMask)<>0";
                        query.Parameters.AddWithValue("@jobMask",1<<job);
                    }
                }
                for(int i=0;i<plan.OptionIds.Length;i++)
                {
                    source+=$" AND JSON_OVERLAPS(JSON_ARRAY(l.option0,l.option1,l.option2),CAST(@options{i} AS JSON))";
                    query.Parameters.AddWithValue($"@options{i}",JsonSerializer.Serialize(plan.OptionIds[i]));
                }
            }
            // Fetch full payloads and character names only for the final page.
            int total=0;
            if(plan.Query.HasOddFilter||plan.Query.HasCompassFilter||plan.Query.HasTitleFilter||plan.Query.HasEpicFilter||plan.Query.HasUpgradeKind)
            {
                var pageIds=await ReadAttributePageIdsAsync(query,source,plan,token);
                total=pageIds.Total;
                if(pageIds.Ids.Count==0){await tx.CommitAsync(token);return new(total,[],[]);}
                query.Parameters.Clear();
                query.Parameters.AddWithValue("@ids",JsonSerializer.Serialize(pageIds.Ids));
                query.Parameters.AddWithValue("@total",total);
                query.CommandText="""
                    SELECT @total,c.account,c.id,c.name,l.payload
                    FROM JSON_TABLE(@ids,'$[*]' COLUMNS(listing_id BIGINT PATH '$')) AS p
                    JOIN local_auction_active_index l ON l.listing_id=p.listing_id
                    JOIN local_entry_characters c ON c.id=l.character_id
                    ORDER BY l.unit_price,l.listing_id
                    """;
            }
            else
            {
                query.CommandText="""
                WITH search_matches AS (
                    SELECT l.listing_id,l.unit_price,COUNT(*) OVER () AS total_count
                """+" "+source+"""
                )
                SELECT totals.total,c.account,c.id,c.name,l.payload
                FROM (SELECT COALESCE(MAX(total_count),0) AS total FROM search_matches) AS totals
                LEFT JOIN (SELECT * FROM search_matches ORDER BY unit_price,listing_id LIMIT @limit OFFSET @offset) AS p ON TRUE
                LEFT JOIN local_auction_active_index l ON l.listing_id=p.listing_id
                LEFT JOIN local_entry_characters c ON c.id=l.character_id
                ORDER BY p.unit_price,p.listing_id
                """;
                query.Parameters.AddWithValue("@limit",LocalAuctionQueryRules.PageSize);query.Parameters.AddWithValue("@offset",plan.Query.Offset);
            }
            var listings=ImmutableArray.CreateBuilder<LocalAuctionListingView>();
            await using(var reader=await query.ExecuteReaderAsync(token))
            {
                while(await reader.ReadAsync(token))
                {
                    total=checked((int)reader.GetInt64(0));if(reader.IsDBNull(2))continue;
                    ushort seller=checked((ushort)reader.GetInt64(2));
                    var listing=JsonSerializer.Deserialize<LocalAuctionListing>(reader.GetFieldValue<byte[]>(4))
                        ??throw new InvalidDataException("Auction search listing is absent");
                    LocalAuctionRules.Validate(new(checked(unchecked((uint)listing.Id)+1),[listing]),seller);
                    listings.Add(new(ReadLocalUtf8(reader,1),seller,reader.GetString(3),listing));
                }
            }
            var page=listings.ToImmutable();var keys=page.Select(v=>LocalAuctionPriceKey.From(v.Listing)).Distinct().ToImmutableArray();
            var sales=keys.IsEmpty?ImmutableArray<LocalAuctionSale>.Empty:await ReadAuctionPageSalesAsync(db,tx,keys,now,token);
            await tx.CommitAsync(token);return new(total,page,sales);
        }
        catch(MySqlException error){token.ThrowIfCancellationRequested();throw new LocalEntryPersistenceException("AuctionSearch",error);}
    }

    private static async Task<(int Total,List<long> Ids)> ReadAttributePageIdsAsync(MySqlCommand query,string source,
        LocalAuctionSearchPlan plan,CancellationToken token)
    {
        // Use the same slot matching as the purchase quote. Only read the typed
        // attributes until the page is known, in the same read-only snapshot.
        string path;
        bool Matches(string attributes)
        {
            static T Read<T>(string json) where T:class=>JsonSerializer.Deserialize<T>(json)
                ??throw new InvalidDataException("Auction attribute state is absent");
            if(plan.Query.HasEpicFilter)return (plan.EpicOptions??throw new InvalidDataException("Auction equipment option catalog unavailable"))
                .Matches(plan.Query.EpicSelectors,Read<LocalEpic110OptionState>(attributes));
            if(plan.Query.HasTitleFilter)return (plan.TitleOptions??throw new InvalidDataException("Auction title catalog unavailable"))
                .Matches(plan.Query,Read<LocalTitleEnchantState>(attributes));
            if(plan.Query.HasCompassFilter)return LocalAuctionCompassFilter.Matches(plan.Query.CompassSelectors,Read<LocalWeiyangCompassState>(attributes));
            return LocalAuctionQueryRules.MatchesOdd(plan.Query,Read<LocalWeiyangOddState>(attributes),plan.OddCatalog);
        }
        const string kind="JSON_EXTRACT(CONVERT(l.payload USING utf8mb4),'$.Item.Template.Kind')";
        if(plan.Query.HasEpicFilter||plan.Query.HasUpgradeKind)
        {
            path=plan.Query.HasEpicFilter?"$.Item.Attributes.Epic110Options":"";
            source+=$" AND {kind} IN (@weapon,@equipment)";
            if(plan.Query.HasEpicFilter)
                source+=$" AND JSON_TYPE(JSON_EXTRACT(CONVERT(l.payload USING utf8mb4),'{path}'))='OBJECT'";
            query.Parameters.AddWithValue("@weapon",(int)LocalItemKind.Weapon);
            query.Parameters.AddWithValue("@equipment",(int)LocalItemKind.Equipment);
        }
        else if(plan.Query.HasTitleFilter)
        {
            path="$.Item.Attributes.TitleEnchant";
            source+=$" AND {kind}=@kind AND JSON_EXTRACT(CONVERT(l.payload USING utf8mb4),'$.Item.Template.WornSlot')=13"
                +" AND JSON_EXTRACT(CONVERT(l.payload USING utf8mb4),'$.Item.Template.WornSlotIsNative')=CAST('true' AS JSON)"
                +$" AND JSON_TYPE(JSON_EXTRACT(CONVERT(l.payload USING utf8mb4),'{path}'))='OBJECT'";
            query.Parameters.AddWithValue("@kind",(int)LocalItemKind.Equipment);
        }
        else
        {
            bool compass=plan.Query.HasCompassFilter;
            path=compass?"$.Item.Attributes.WeiyangCompass":"$.Item.Attributes.WeiyangOdd";
            source+=$" AND {kind}=@kind";
            query.Parameters.AddWithValue("@kind",(int)(compass?LocalItemKind.WeiyangCompass:LocalItemKind.WeiyangOdd));
            if(!compass)
            {
                source+=" AND JSON_EXTRACT(CONVERT(l.payload USING utf8mb4),'$.Item.Template.Weiyang.NativeSubType')=@oddSubtype";
                query.Parameters.AddWithValue("@oddSubtype",plan.Query.Category==60001?0:1);
            }
        }
        string projection=path.Length==0?"NULL":$"JSON_EXTRACT(CONVERT(l.payload USING utf8mb4),'{path}')";
        if(plan.Query.HasUpgradeKind)
            projection+=",l.item_id,COALESCE(CAST(JSON_EXTRACT(CONVERT(l.payload USING utf8mb4),'$.Item.Attributes.AmplificationType') AS UNSIGNED),0)";
        query.CommandText=$"SELECT l.listing_id,{projection} "+source+" ORDER BY l.unit_price,l.listing_id";
        var ids=new List<long>(LocalAuctionQueryRules.PageSize);
        int total=0;
        await using var reader=await query.ExecuteReaderAsync(token);
        while(await reader.ReadAsync(token))
        {
            if(plan.Query.HasUpgradeKind&&!LocalAuctionQueryRules.MatchesUpgrade(plan.Query,reader.GetFieldValue<uint>(2),
                checked((byte)reader.GetFieldValue<ulong>(3)),plan.IsRemodel))continue;
            if(path.Length!=0)
            {
                if(reader.IsDBNull(1))throw new InvalidDataException("Auction listing attributes are absent");
                if(!Matches(reader.GetString(1)))continue;
            }
            if(total>=plan.Query.Offset&&ids.Count<LocalAuctionQueryRules.PageSize)ids.Add(reader.GetInt64(0));
            total=checked(total+1);
        }
        return(total,ids);
    }

    private static async Task<ImmutableArray<LocalAuctionSale>> ReadAuctionPageSalesAsync(MySqlConnection db,MySqlTransaction tx,
        ImmutableArray<LocalAuctionPriceKey> keys,long now,CancellationToken token)
    {
        using var query=db.CreateCommand();query.Transaction=tx;
        // Bound constants let MySQL consume the newest-first price-group index
        // directly. Dynamic LATERAL keys force an avoidable per-group filesort.
        var groups=new List<string>(keys.Length);
        for(int i=0;i<keys.Length;i++)
        {
            groups.Add($"""
                (SELECT character_id,payload FROM local_auction_sale_index FORCE INDEX (auction_sale_price)
                 WHERE subtype=@subtype{i} AND item_id=@item{i} AND reinforcement=@upgrade{i}
                     AND amplification=@amp{i} AND forge=@forge{i} AND occurred_at<=@now
                 ORDER BY occurred_at DESC,listing_id DESC,revision DESC LIMIT @samples)
                """);
            var key=keys[i];
            query.Parameters.AddWithValue($"@subtype{i}",key.Subtype);query.Parameters.AddWithValue($"@item{i}",key.ItemId);
            query.Parameters.AddWithValue($"@upgrade{i}",key.Reinforcement);query.Parameters.AddWithValue($"@amp{i}",key.AmplificationType);
            query.Parameters.AddWithValue($"@forge{i}",key.Forge);
        }
        query.CommandText=string.Join(" UNION ALL ",groups);
        query.Parameters.AddWithValue("@now",now);
        query.Parameters.AddWithValue("@samples",LocalAuctionMarketRules.SamplesPerPriceGroup);
        var sales=ImmutableArray.CreateBuilder<LocalAuctionSale>();
        await using var reader=await query.ExecuteReaderAsync(token);
        while(await reader.ReadAsync(token))
        {
            ushort seller=checked((ushort)reader.GetInt64(0));
            var sale=JsonSerializer.Deserialize<LocalAuctionSale>(reader.GetFieldValue<byte[]>(1))??throw new InvalidDataException("Auction search sale is absent");
            if((sale.ListingId>>32)!=seller)throw new InvalidDataException("Auction search sale belongs to a different seller");sales.Add(sale);
        }
        var result=sales.ToImmutable();LocalAuctionMarketRules.Validate(new(result,[]));return result;
    }
}
