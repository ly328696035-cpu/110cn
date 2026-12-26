using System.Collections.Immutable;
using System.Globalization;
using System.Text.RegularExpressions;
using Serve100.Game;

namespace Serve100.Infrastructure.Resources;

public static class LocalAuctionItemCatalog
{
    public static LocalAuctionItemPermission ParsePermission(uint id,string text,string resourceHash)
        =>ParsePermission(id,text,resourceHash,false);
    internal static LocalAuctionItemPermission ParsePermission(uint id,string text,string resourceHash,bool client110Equipment,
        GiftResourceScript? script=null)
    {
        if(id is 0 or >int.MaxValue||resourceHash is not {Length:64}||!resourceHash.All(Uri.IsHexDigit))
            throw new InvalidDataException("Auction resource identity is invalid");
        var fields=Fields(text,script);
        string Read(string name)
        {
            var rows=fields.Where(f=>f.Name==name).ToArray();
            if(rows.Length>1&&(name!="attach type"||rows.Any(row=>row.Value!=rows[0].Value)))
                throw new InvalidDataException("Auction resource repeats its "+name+" permission");
            return rows.Length==0?"":rows[0].Value;
        }
        string attach=Read("attach type");
        var rule=attach switch
        {
            "`[free]`"=>LocalMailAttachmentRule.Free,
            "`[sealing]`" or "`[seal]`" or "`[sealing trade]`"=>LocalMailAttachmentRule.Sealed,
            "`[account]`" or "`[account bound]`" or "`[account-bind]`"=>LocalMailAttachmentRule.Account,
            "`[trade limit]`" or "`[trade limit account]`"=>LocalMailAttachmentRule.TradeLimit,
            _=>LocalMailAttachmentRule.Unsupported
        };
        string trade=Read("trade limit"),maximum=Read("trade limit max");int limit=0;bool account=false;
        // 深邃深渊之鳞的交易计数与穿戴绑定共用同一个额度。只识别 110 装备的完整拍卖专用声明。
        if(client110Equipment && LocalPvfItemTemplates.HasWearLimit110(text)
            && fields.Count(f=>f.Name=="trade only auction")==1 && Read("trade only auction").Length==0
            && !fields.Any(f=>f.Name is "trade limit max" or "attach type"))
        {
            limit=1;
            account=true;
            rule=LocalMailAttachmentRule.TradeLimit;
        }
        else if(trade.Length>0)
        {
            var match=Regex.Match(trade,@"\A([1-9][0-9]*)\s+`\[(account|trade)\]`\z",RegexOptions.CultureInvariant,TimeSpan.FromSeconds(1));
            if(!match.Success||!int.TryParse(match.Groups[1].Value,NumberStyles.None,CultureInfo.InvariantCulture,out limit)||limit>15)
                throw new InvalidDataException("Auction finite trade policy requires an exact bounded resource counter");
            account=match.Groups[2].Value=="account";
        }
        if(maximum.Length>0)
        {
            if(!int.TryParse(maximum,NumberStyles.None,CultureInfo.InvariantCulture,out int max)||max is <0 or >15||limit!=0&&limit!=max)
                throw new InvalidDataException("Auction finite trade maximum conflicts with its source policy");
            limit=max;
        }
        if(rule==LocalMailAttachmentRule.TradeLimit&&limit==0)rule=LocalMailAttachmentRule.Unsupported;
        if(attach=="`[trade limit account]`")account=true;
        // The existing pinned monster-card acquisition contract proves this
        // exact omitted-attach shape; no other absent permission is inferred.
        if(rule==LocalMailAttachmentRule.Unsupported&&attach.Length==0&&limit==1&&account)rule=LocalMailAttachmentRule.Free;
        var lifetimes=fields.Where(f=>!(LocalFixedExpirationPolicy.DisableFixedExpirations && f.Name is "expiration date" or "fatiguetime monthly delete")
            && f.Name is "expiration date" or "usable period" or "period" or "expire time" or "lifetime"
            or "daily delete item" or "weekly delete item" or "monthly delete item" or "fatiguetime monthly delete"
            or "usable datetime" or "usable period after unsealing" or "title expiry date").ToArray();
        bool daily=LocalAuctionItemRules.DailyTicket(id)&&lifetimes is [{Name:"daily delete item",Value:"1"}];
        bool tradeOnlyAuction=fields.Any(f=>f.Name=="trade only auction"&&f.Value.Length==0);
        if(fields.Any(f=>Regex.IsMatch(f.Name,@"(?i)trade|sealing|seal count|packagable",RegexOptions.CultureInvariant,TimeSpan.FromSeconds(1))
            &&f.Name is not ("attach type" or "trade limit" or "trade limit max")
            &&!(f.Name=="trade only auction"&&f.Value.Length==0)))rule=LocalMailAttachmentRule.Unsupported;
        bool duration=CommerceItemLifetime.HasInstanceDuration(fields,client110Equipment);
        return new(id,resourceHash,rule,lifetimes.Length!=0||duration,limit,account,daily&&!duration,tradeOnlyAuction);
    }
    public static ImmutableDictionary<ushort,ImmutableHashSet<byte>> ParseOptionCategories(string text)
    {
        var sections=Fields(text).Where(f=>f.Name=="random category").ToArray();
        if(sections.Length!=1)throw new InvalidDataException("Auction random option category section is absent or repeated");
        string value=sections[0].Value;
        var matches=Regex.Matches(value,@"\G\s*(?:-?[0-9]+|`[^`]*`)",RegexOptions.CultureInvariant,TimeSpan.FromSeconds(1));
        var tokens=matches.Select(m=>m.Value.Trim()).ToArray();
        int end=matches.Count==0?0:matches[^1].Index+matches[^1].Length;
        if(!string.IsNullOrWhiteSpace(value[end..]))throw new InvalidDataException("Auction option category has an unknown token");
        var result=ImmutableDictionary.CreateBuilder<ushort,ImmutableHashSet<byte>>();
        for(int offset=0;offset<tokens.Length;)
        {
            if(tokens.Length-offset<4||!int.TryParse(tokens[offset],NumberStyles.AllowLeadingSign,CultureInfo.InvariantCulture,out int rawKey)
                ||!tokens[offset+1].StartsWith('`')||!tokens[offset+2].StartsWith('`')
                ||!int.TryParse(tokens[offset+3],NumberStyles.None,CultureInfo.InvariantCulture,out int count)||count is <0 or >255
                ||tokens.Length-offset-4<count)throw new InvalidDataException("Auction option category record is incomplete");
            if(rawKey==-1&&count==0){offset+=4;continue;} // Native PVF section headings have no selectable ID.
            if(rawKey is <1 or >ushort.MaxValue||count==0)throw new InvalidDataException("Auction option category ID is outside its selector width");
            ushort key=checked((ushort)rawKey);
            var options=ImmutableHashSet.CreateBuilder<byte>();
            foreach(string token in tokens.Skip(offset+4).Take(count))
                if(!byte.TryParse(token,NumberStyles.None,CultureInfo.InvariantCulture,out byte option)||option==0||!options.Add(option))
                    throw new InvalidDataException("Auction option category ID is invalid or repeated");
            if(!result.TryAdd(key,options.ToImmutable()))throw new InvalidDataException("Auction option category key is repeated");
            offset+=4+count;
        }
        return result.ToImmutable();
    }
    private static IReadOnlyList<GiftResourceScript.Field> Fields(string text,GiftResourceScript? script=null)
    {
        if(text.Length>1024*1024)throw new InvalidDataException("Auction item metadata exceeds its bounded text size");
        return (script??new GiftResourceScript(text)).Fields;
    }
}
