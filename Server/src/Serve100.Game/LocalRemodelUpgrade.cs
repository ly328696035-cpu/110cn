using System.Buffers.Binary;
using System.Collections.Immutable;
using System.Text.Json;

namespace Serve100.Game;

public sealed record LocalRemodelUpgradeRecipe(uint SourceId,uint OutputId,LocalEquipmentCraftQuote Cost);

public static partial class LocalEquipmentCraftRules
{
    private static LocalEquipmentCraftPlan PlanRemodelUpgrade(LocalAccountSnapshot account,LocalAssetsSnapshot before,
        LocalEquipmentCraftCommand command,ILocalEquipmentCraftCatalog catalog,ILocalItemTemplates templates,LocalChannelTownScene? townScene)
    {
        // The success consumer looks up the resulting bag slot by template ID.
        // Only an in-place bag replacement has a confirmed destination.
        if(command.List!=0||command.TemplateId==0||command.Selection<=0||command.MaterialSlot!=-1||command.ProtectionSlot!=-1
            ||command.Mode!=0||command.PortableTemplateId!=-1||command.BookAction!=-1||command.SafeUpgrade||command.UseReplaceMaterial)
            throw new InvalidDataException("Unsupported remodel upgrade request");
        catalog.RequireSelectionAccess(TownCharacter(account,townScene));
        var recipe=catalog.FindRemodelUpgrade(command.TemplateId)??throw new InvalidDataException("Equipment has no remodel upgrade");
        var source=LocalItemRules.All(before).SingleOrDefault(row=>row.Location==0&&row.Slot==command.Slot)
            ??throw new InvalidDataException("Remodel upgrade slot is empty");
        if(recipe.SourceId!=command.TemplateId||recipe.OutputId!=command.Selection||recipe.SourceId==recipe.OutputId
            ||source.Template.TemplateId!=recipe.SourceId||source.InstanceId==Guid.Empty||source.Count!=1
            ||source.Template.Kind is not (LocalItemKind.Equipment or LocalItemKind.Weapon)||source.Template.MinimumLevel!=100
            ||source.Template!=templates.Get(recipe.SourceId)||!PermanentTexture(source.Template)
            ||!LocalItemQuickSlots.OpenInventory(source,before)||!Remodelable(source)||source.Attributes.Selection is not null
            ||source.Attributes.AmplificationType!=0||source.Attributes.Forge!=0||source.Attributes.Mythology is not null
            ||source.Attributes.Durability==0&&source.Template.MaximumDurability>0)
            throw new InvalidDataException("Remodel upgrade source is unavailable, locked or changed");
        var output=templates.Get(recipe.OutputId)??throw new InvalidDataException("Remodel upgrade output is unavailable");
        if(output.TemplateId!=recipe.OutputId||!LocalItemRules.ValidTemplate(output)
            ||source.Template with {TemplateId=recipe.OutputId,ResourceHash=output.ResourceHash}!=output)
            throw new InvalidDataException("Remodel upgrade would change the equipment type or its ownership rules");
        var raw=source.Raw119.ToArray();
        BinaryPrimitives.WriteUInt32LittleEndian(raw.AsSpan(2),recipe.OutputId);
        var changed=source with {Template=output,Raw119=raw.ToImmutableArray()};
        if(changed.Attributes.Amalgamation is not null)LocalAmalgamationCore.Validate(changed);
        // Only issue a result the selection owner can actually use, including imported texture variants.
        if(SelectionDefinition(changed,before,catalog).Type!="remodel")
            throw new InvalidDataException("Remodel upgrade output has no compatible selection");
        var cost=recipe.Cost;
        var material=templates.Get(cost.MaterialId)??throw new InvalidDataException("Remodel upgrade material is unavailable");
        if(cost.Gold<=0||cost.MaterialCount==0||cost.ResourceHash.Length!=64||material.TemplateId!=cost.MaterialId
            ||material.Kind!=LocalItemKind.Stackable||!PermanentTexture(material)||before.Gold<cost.Gold)
            throw new InvalidDataException("Remodel upgrade price or balance is invalid");
        var debits=ImmutableArray.CreateBuilder<LocalAssetDebit>();
        uint left=cost.MaterialCount;
        foreach(var row in LocalItemRules.All(before).Where(row=>row.Location==0&&row.Template.TemplateId==cost.MaterialId
            &&row.InstanceId!=Guid.Empty&&row.Count>0&&LocalItemQuickSlots.OpenInventory(row,before)
            &&LocalItemRules.SameBoxSourceTemplate(row.Template,material)&&LocalFixedExpirationPolicy.EffectiveExpiry(row) is null
            &&LocalItemRules.OrdinaryUsable(row)).OrderBy(row=>row.Slot))
        {
            uint amount=Math.Min(left,row.Count);
            debits.Add(new(row.InstanceId,amount,row));
            left-=amount;
            if(left==0)break;
        }
        if(left!=0)throw new InvalidDataException("Not enough remodel upgrade materials");
        var next=LocalAssetMutations.PlanChange(account,before,debits.ToImmutable(),[],new(Gold:-cost.Gold));
        next=LocalItemRules.WithItems(next,LocalItemRules.All(next).Select(row=>row.InstanceId==source.InstanceId?changed:row));
        LocalAssetsRules.Validate(next,account);
        LocalAssetCarryingRules.ValidateTransition(account,before,next);
        byte stage=source.Attributes.Reinforcement;
        var result=new LocalEquipmentCraftResult(true,stage,stage,0,-1,0,cost.MaterialId);
        var input=new LocalEquipmentCraftInput(command,source.InstanceId,0,cost,source.Template.ResourceHash,output.ResourceHash);
        next=LocalReceiptChanges.Add(next,new(Key(before),JsonSerializer.Serialize(input),JsonSerializer.Serialize(result)));
        return new(next,result);
    }
}
