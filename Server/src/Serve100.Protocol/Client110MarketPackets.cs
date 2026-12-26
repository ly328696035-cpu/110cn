namespace Serve100.Protocol;

public sealed record Client110MarketRequest(uint[] TemplateIds,ushort Category,byte Rarity,byte MinimumLevel,
    byte MaximumLevel,int MinimumPrice,int MaximumPrice);
public sealed record Client110MarketEntry(LocalBagItemView Item,uint OccurredAt,int UnitPrice);

public static class Client110MarketPackets
{
    public const ushort ByItem=1841,ByCategory=1842;
    public const int RowSize=224;
    // 0528457C..052847E4. The second word of each name key is a client hint, never a sale price.
    public static Client110MarketRequest Read(ushort opcode,ReadOnlySpan<byte> body)
    {
        var r=new PacketReader(body);
        uint[] keys=[];
        ushort category=0;
        byte rarity=8,low=0,high=0;
        if(opcode==ByItem)
        {
            int count=r.U8();
            if(count is <1 or >100)throw new ProtocolException("Invalid auction market key count");
            keys=new uint[count];
            for(int i=0;i<count;i++)
            {
                keys[i]=r.U32();
                if(keys[i] is 0 or >int.MaxValue)throw new ProtocolException("Invalid market template");
                _=r.I32();
            }
        }
        else if(opcode==ByCategory)
        {
            category=r.U16();rarity=r.U8();low=r.U8();high=r.U8();
        }
        else throw new ProtocolException("Unknown auction market request");
        int min=r.I32(),max=r.I32();
        var reserved=r.Block(48);
        r.End();
        if(reserved.Length!=48||reserved.IndexOfAnyExcept((byte)0)>=0||min<0||max<min||high!=0&&low>high)
            throw new ProtocolException("Invalid auction market range or extension");
        return new(keys,category,rarity,low,high,min,max);
    }

    // 03F6E18F reads 224 bytes. 05264E99 and 0526504D use the final two words for unit price and local date.
    public static byte[] Reply(IReadOnlyList<Client110MarketEntry> entries)
    {
        if(entries.Count>byte.MaxValue)throw new ProtocolException("Auction market list exceeds the native count");
        var w=new PacketWriter(2+RowSize*entries.Count).U8(1).U8((byte)entries.Count);
        foreach(var row in entries)
        {
            if(row.UnitPrice<=0||row.OccurredAt==0)throw new ProtocolException("Invalid auction fill");
            w.Raw(LocalAuctionPackets.ItemDisplay110(row.Item)).Raw(EmptyOptions).U32(row.OccurredAt).I32(row.UnitPrice);
        }
        return w.Bytes();
    }
    // The listing format has no separate five-slot option payload. ItemDisplay110 retains the item fields.
    private static readonly byte[] EmptyOptions=new byte[30];
}
