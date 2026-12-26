using System.Buffers.Binary;

namespace Serve100.Protocol;

public static class Client110RecipeEnchantPackets
{
    public const ushort RecipeOpcode = 25;
    public const ushort PortableEnchantOpcode = 1928;
    public const int RecipeLength = 11;
    public const int PortableEnchantLength = 24;

    public static (ushort Slot, ushort Count) ReadRecipe(ReadOnlySpan<byte> body)
    {
        if (body.Length != RecipeLength || body[4] != 0
            || BinaryPrimitives.ReadUInt32LittleEndian(body[7..]) != 0)
            throw new ProtocolException("Unsupported 110CN recipe request");
        uint slot = BinaryPrimitives.ReadUInt32LittleEndian(body);
        ushort count = BinaryPrimitives.ReadUInt16LittleEndian(body[5..]);
        if (slot is 0 or > ushort.MaxValue || count == 0)
            throw new ProtocolException("Invalid 110CN recipe slot or count");
        return ((ushort)slot, count);
    }

    public static (ushort CardSlot, ushort TargetSlot, ushort DeviceSlot, byte TargetList) ReadPortableEnchant(ReadOnlySpan<byte> body)
    {
        if (body.Length != PortableEnchantLength)
            throw new ProtocolException("Invalid 110CN portable enchant length");
        uint card = BinaryPrimitives.ReadUInt32LittleEndian(body);
        uint target = BinaryPrimitives.ReadUInt32LittleEndian(body[4..]);
        uint device = BinaryPrimitives.ReadUInt32LittleEndian(body[8..]);
        uint list = BinaryPrimitives.ReadUInt32LittleEndian(body[16..]);
        if (card is 0 or > ushort.MaxValue || target is 0 or > ushort.MaxValue || device is 0 or > ushort.MaxValue
            || list is not (0 or 3) || BinaryPrimitives.ReadUInt32LittleEndian(body[12..]) != 0
            || BinaryPrimitives.ReadUInt32LittleEndian(body[20..]) != 0)
            throw new ProtocolException("Invalid 110CN portable enchant slots");
        return ((ushort)card, (ushort)target, (ushort)device, (byte)list);
    }

    public static byte[] RecipeSettled(IReadOnlyList<(ushort Slot, uint Count)> debits,
        IReadOnlyList<LocalBagItemView> products, bool created, IReadOnlyList<LocalSpecialItemView>? artifacts = null)
    {
        artifacts ??= [];
        byte count = checked((byte)(products.Count + artifacts.Count));
        var writer = new PacketWriter(4 + 7 * debits.Count + 189 * count)
            .U8(1).U8(checked((byte)debits.Count));
        foreach (var row in debits)
            writer.U8(0).U16(row.Slot).U32(row.Count);
        // 制作未成功也可能扣材料和发放碎片。首字节表示请求已结算，扣费表后才是制作结果。
        writer.U8(created ? (byte)1 : (byte)0).U8(count);
        foreach (var product in products)
            writer.U8(0).Raw(Client110AssetsPackets.ItemRow(product));
        foreach (var artifact in artifacts)
            writer.U8(7).Raw(Client110MallGiftPackets.SpecialItemRow188(artifact));
        return writer.Bytes();
    }

    public static byte[] PortableEnchantSucceeded() => [1, 0, 0, 0];
    public static byte[] Rejected(ushort error) => new PacketWriter(3).U8(0).U16(error).Bytes();
}
