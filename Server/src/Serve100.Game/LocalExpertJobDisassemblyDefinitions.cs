using System.Collections.Immutable;
namespace Serve100.Game;

public sealed record LocalExpertJobDisassemblyRow(byte MachineIndex,byte Rarity,byte State,uint ItemId,decimal Multiplier,
    uint AdditionalGroup,uint BigWinGroup,byte BigWinPercent);
public sealed record LocalExpertJobDisassemblyPool(uint Group,byte MinimumGrade,byte MaximumGrade,uint ItemId,uint Weight,decimal Divisor);
public sealed record LocalExpertJobDisassemblyRules(uint BaseConstant,uint AdditionalConstant,
    ushort MinimumDurabilityLoss,ushort MaximumDurabilityLoss,uint MinimumExperience,uint MaximumExperience,
    byte SelfServicePercent,uint SelfServiceItem,uint SelfServiceCount,
    ImmutableArray<LocalExpertJobDisassemblyRow> Rows,ImmutableArray<LocalExpertJobDisassemblyPool> Additional,
    ImmutableArray<LocalExpertJobDisassemblyPool> BigWin)
{
    public ImmutableDictionary<byte,byte> SelfMachineBigWinRates {get;init;}=ImmutableDictionary<byte,byte>.Empty;
    public (ushort Loss,uint Experience) MachineUse(Random random)
    {
        ushort loss=checked((ushort)(MinimumDurabilityLoss+random.Next(MaximumDurabilityLoss-MinimumDurabilityLoss+1)));
        uint exp=checked(MinimumExperience+(uint)random.Next(checked((int)(MaximumExperience-MinimumExperience+1))));
        return (loss,exp);
    }
}
public sealed record LocalExpertJobDisassemblyEquipment(uint TemplateId,byte Rarity,byte Grade,bool WarriorsDungeon)
{
    public byte MinimumLevel {get;init;}
    // Zero leaves absent resource grades outside the narrow boss-drop policy;
    // Grade keeps its existing minimum-level fallback for ordinary quantities.
    public byte ResourceGrade {get;init;}
    public bool BossDrop {get;init;}
}
public sealed record LocalExpertJobDisassemblyQuote(ImmutableArray<LocalExpertJobMaterial> Materials,ushort DurabilityLoss,uint Experience);
