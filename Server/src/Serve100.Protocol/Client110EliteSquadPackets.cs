using System.Buffers.Binary;
using System.Collections.Immutable;

namespace Serve100.Protocol;

// RosterIndex is the zero-based position in N2, not a character id. Settings
// use one-based member slots. N1382 uses zero-based APC slots.
public sealed record Client110EliteSlot(int Slot, int RosterIndex, ImmutableArray<int> Skills);
public sealed record Client110EliteSelection(ushort Group, ImmutableArray<Client110EliteSlot> Members);

public static class Client110EliteSquadPackets
{
    public const ushort SaveOpcode = 1718;
    public const ushort SelectInfoNoticeOpcode = 1762;
    public const ushort TagInfoOpcode = 1810;
    public const ushort TagDoneNoticeOpcode = 1887;
    public const int BlockBytes = 0x213;
    public const int SlotCount = 3;
    private const int SkillsPerSlot = 30;
    private const int GroupOffset = 0x0d, FlagsOffset = 0x0f, RosterOffset = 0x23, SkillsOffset = 0x33;
    private const int ApcFixedBytes = 94 + LocalEntryPackets.StatsBytes + 16;
    private const int ApcMaximumBytes = 1 + 4 + 30 + 2 + ApcFixedBytes + byte.MaxValue * 4;

    public static bool TryReadSave(ReadOnlySpan<byte> body, out Client110EliteSelection? selection)
    {
        selection = null;
        // Some native captures retain a single trailing zero after the settings block.
        if (body.Length != BlockBytes && (body.Length != BlockBytes + 1 || body[^1] != 0))
            return false;
        ushort group = BinaryPrimitives.ReadUInt16LittleEndian(body[GroupOffset..]);
        if (group is < 1 or > 3)
            return false;

        var members = ImmutableArray.CreateBuilder<Client110EliteSlot>(SlotCount);
        var seen = new HashSet<int>();
        for (int slot = 1; slot <= SlotCount; slot++)
        {
            if (body[FlagsOffset + slot] != 0)
                return false;
            int index = BinaryPrimitives.ReadInt32LittleEndian(body[(RosterOffset + slot * 4)..]);
            if (index == -1)
                continue;
            if (index is < 0 or >= LocalEntryPackets.MaximumCharacters || !seen.Add(index))
                return false;

            var skills = ImmutableArray.CreateBuilder<int>(SkillsPerSlot);
            for (int i = 0; i < SkillsPerSlot; i++)
            {
                int value = BinaryPrimitives.ReadInt32LittleEndian(body[(SkillsOffset + 4 * (slot * SkillsPerSlot + i))..]);
                if (value is < 0 or >= 512)
                    return false;
                if (value != 0 && !skills.Contains(value))
                    skills.Add(value);
            }
            members.Add(new(slot, index, skills.ToImmutable()));
        }
        selection = new(group, members.ToImmutable());
        return true;
    }

    public static byte[] SelectInfoNotice(IReadOnlyList<Client110EliteSelection> groups)
    {
        if (groups.Count is < 1 or > 3)
            throw new ProtocolException("Invalid elite group count");
        var writer = new PacketWriter(1 + groups.Count * BlockBytes).U8((byte)groups.Count);
        var groupIds = new HashSet<ushort>();
        foreach (var group in groups)
        {
            if (group.Group is < 1 or > 3 || !groupIds.Add(group.Group) || group.Members.IsDefault || group.Members.Length > SlotCount)
                throw new ProtocolException("Invalid elite group");
            var block = new byte[BlockBytes];
            BinaryPrimitives.WriteUInt16LittleEndian(block.AsSpan(GroupOffset), group.Group);
            block.AsSpan(RosterOffset, 16).Fill(0xff);
            var slots = new HashSet<int>();
            var indexes = new HashSet<int>();
            foreach (var member in group.Members)
            {
                if (member.Slot is < 1 or > SlotCount || !slots.Add(member.Slot)
                    || member.RosterIndex is < 0 or >= LocalEntryPackets.MaximumCharacters || !indexes.Add(member.RosterIndex)
                    || member.Skills.IsDefault || member.Skills.Length > SkillsPerSlot)
                    throw new ProtocolException("Invalid elite slot");
                BinaryPrimitives.WriteInt32LittleEndian(block.AsSpan(RosterOffset + member.Slot * 4), member.RosterIndex);
                for (int i = 0; i < member.Skills.Length; i++)
                {
                    int value = member.Skills[i];
                    if (value is <= 0 or >= 512)
                        throw new ProtocolException("Invalid elite skill");
                    BinaryPrimitives.WriteInt32LittleEndian(block.AsSpan(SkillsOffset + 4 * (member.Slot * SkillsPerSlot + i)), value);
                }
            }
            writer.Raw(block);
        }
        return writer.Bytes();
    }

    public static bool TryReadTagInfo(ReadOnlySpan<byte> body, out ushort group)
    {
        group = body.Length == 2 ? BinaryPrimitives.ReadUInt16LittleEndian(body) : (ushort)0;
        return group is >= 1 and <= 3;
    }

    public static byte[] TagDone(ushort group) => new PacketWriter(2).U16(group).Bytes();

    public static byte[] N1382SquadWithApcs(ushort userIndex, IReadOnlyList<(byte Slot, LocalCharacterView Actor)> members)
    {
        if (userIndex == 0 || members.Count is < 1 or > SlotCount)
            throw new ProtocolException("Invalid elite party");
        var writer = new PacketWriter(4 + members.Count * ApcMaximumBytes).U8(1).U16(userIndex).U8((byte)members.Count);
        var slots = new HashSet<byte>();
        var ids = new HashSet<ushort> { userIndex };
        foreach (var (slot, actor) in members)
        {
            if (slot >= SlotCount || !slots.Add(slot) || actor.Id == 0 || !ids.Add(actor.Id)
                || actor.Level is 0 or > 110 || actor.Job > 16 || actor.Stats is not { Length: LocalEntryPackets.StatsBytes })
                throw new ProtocolException("Invalid elite actor");
            writer.U8(slot).Block(LocalEntryPackets.EncodeCharacterName(actor.Name)).U16(actor.Id);

            // The client also consumes this block on channel change. Both job
            // and growth precede the length-prefixed 92-byte actor statistics.
            writer.U8(actor.Level).U8(actor.Job).U8(actor.GrowType).Raw(new byte[7]).Block(actor.Stats)
                .Raw(new byte[11]).U8(0)        // No equipment summaries
                .Raw(new byte[8]).Raw(new byte[15]).U16(0); // Empty worn items, runes, pockets and jade

            // Only the active persisted build supplies learned skill levels.
            // The settings list in C1718 contains preferences, not learned skills.
            var page = actor.SkillStyle == 1 ? actor.SecondSkills ?? actor.Skills : actor.Skills;
            var skills = page.Where(s => s.Id != 0 && s.Level > 0).Take(byte.MaxValue + 1).ToArray();
            if (skills.Length > byte.MaxValue)
                throw new ProtocolException("Elite skill list exceeds the native count");
            writer.U8((byte)skills.Length).U8(0);
            foreach (var skill in skills)
                writer.U8((byte)Math.Min(skill.Slot, (ushort)byte.MaxValue)).U16(skill.Id).U8(skill.Level);
            writer.U32(0).Raw(new byte[20]).Raw(new byte[8]).Raw(new byte[8]).U8(0)
                .Raw(new byte[16]); // Four additional U32 fields per APC
        }
        return writer.Bytes();
    }
}
