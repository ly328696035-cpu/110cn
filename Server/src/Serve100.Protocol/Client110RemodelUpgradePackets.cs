namespace Serve100.Protocol;

public static class Client110RemodelUpgradePackets
{
    public const ushort Opcode=1856;

    // 0x1934f46..0x1934fd3 packs one 16-byte upgrade descriptor, not material rows.
    // The client snapshots item flags and stats. They never supply costs or inherited state.
    public static (ushort Slot,uint Source,uint Output) Read(ReadOnlySpan<byte> body)
    {
        var r=new PacketReader(body);
        ushort slot=r.U16();
        uint source=r.U32();
        byte list=r.U8(),flag=r.U8();
        r.Raw(2);
        byte count=r.U8();
        uint output=r.U32();
        byte copy=r.U8();
        r.End();
        if(list!=0||flag>1||count!=1||copy>1||source==0||output is 0 or >int.MaxValue||source==output)
            throw new ProtocolException("Unsupported remodel upgrade descriptor");
        return (slot,source,output);
    }

    public static byte[] Accepted(ushort slot,uint output)=>new PacketWriter(7).U8(1).U16(slot).U32(output).Bytes();
}
