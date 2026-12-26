using System.Buffers.Binary;

namespace Serve100.Protocol;

internal static class Client110AuctionCompassPackets
{
    // 05298097 clears 168B. 052981B7..05298222 uses the original dropdown
    // index for each group and increments a separate count. Empty gaps are valid.
    internal static byte[][] Read(ReadOnlySpan<byte> advanced)
    {
        if(advanced.Length!=LocalAuctionPackets.AdvancedFilterSize110
            ||BinaryPrimitives.ReadUInt32LittleEndian(advanced)!=0||BinaryPrimitives.ReadUInt16LittleEndian(advanced[6..])!=0)
            throw new ProtocolException("Invalid compass selector header");
        int count=BinaryPrimitives.ReadUInt16LittleEndian(advanced[4..]);
        if(count>8)throw new ProtocolException("Too many compass selectors");
        var result=new byte[count][];
        int used=0;
        for(int i=0;i<8;i++)
        {
            var row=advanced.Slice(8+20*i,20);
            int length=row.LastIndexOfAnyExcept((byte)0)+1;
            if(length==0)continue;
            if(used==count||row[..length].Contains((byte)0))
                throw new ProtocolException("Invalid compass selector group");
            result[used++]=row[..length].ToArray();
        }
        if(used!=count)throw new ProtocolException("Inconsistent compass selector count");
        return result;
    }
}
