using System.Collections.Immutable;
using System.Text.Json;

namespace Serve100.Game;

public static partial class LocalEquipmentCraftRules
{
    internal static LocalItemAsset AmalgamationRerollTarget(LocalAssetsSnapshot before,LocalEquipmentCraftCommand command,
        ILocalEquipmentCraftCatalog catalog)
    {
        var target=LocalItemRules.All(before).SingleOrDefault(row=>row.Location==0&&row.Slot==command.Slot);
        if(command.List!=0||command.Mode>1||command.MaterialSlot<0||command.MaterialSlot==command.Slot
            ||target is null||!LocalItemQuickSlots.OpenInventory(target,before)||target.Template.Kind!=LocalItemKind.Weapon
            ||target.Attributes.Amalgamation is not {Group:0,SourceTemplateId:LocalAmalgamationCore.ScentTemplateId}
            ||target.Attributes.Locked||target.Attributes.ExpiresAt is not null||target.Attributes.Binding!=0
            ||target.Template.RentalWeapon||catalog.FindEquipment(target.Template.TemplateId)?.ResourceHash!=target.Template.ResourceHash)
            throw new InvalidDataException("Attribute change requires an unlocked scent-fused weapon in the ordinary bag");
        LocalItemRules.Validate(target,before);
        return target;
    }

    private static LocalEquipmentCraftPlan PlanAmalgamationReroll(LocalAccountSnapshot account,LocalAssetsSnapshot before,
        LocalEquipmentCraftCommand command,ILocalEquipmentCraftCatalog catalog,ILocalItemTemplates templates,int firstDraw,int secondDraw,LocalChannelTownScene? townScene)
    {
        catalog.RequireAccess(TownCharacter(account,townScene),command);
        var target=AmalgamationRerollTarget(before,command,catalog);
        var recipe=catalog.QuoteAmalgamation(LocalAmalgamationCore.ScentTemplateId,target.Template.TemplateId);
        var now=DateTimeOffset.UtcNow;
        var (source,cost,debits)=ScentRerollCost(account.Selected!,before,command.Mode,command.MaterialSlot,
            recipe,templates.Get,catalog.IsAmalgamationRerollBox,now.ToUnixTimeSeconds());
        uint materialId=source.Template.TemplateId;

        var changed=LocalAmalgamationCore.RerollScent(target,AmalgamationOption(recipe.First,firstDraw),
            AmalgamationOption(recipe.Second,secondDraw));
        var next=LocalAssetMutations.PlanChange(account,before,debits,[],new(),debitTime:now);
        next=LocalItemRules.WithItems(next,LocalItemRules.All(next).Select(row=>row.InstanceId==target.InstanceId?changed:row));
        LocalAssetsRules.Validate(next,account);
        var quote=new LocalEquipmentCraftQuote(0,materialId,cost,0,0,0,ImmutableDictionary<uint,uint>.Empty)
            {ResourceHash=recipe.RerollResourceHash??recipe.ResourceHash};
        var input=new LocalEquipmentCraftInput(command,target.InstanceId,firstDraw,quote,target.Template.ResourceHash,source.Template.ResourceHash)
            {RewardSeed=secondDraw};
        var result=new LocalEquipmentCraftResult(true,0,0,0,command.MaterialSlot,source.Count-debits[0].Count,materialId);
        string key=Key(before);
        return new(LocalReceiptChanges.Add(next,new(key,JsonSerializer.Serialize(input),JsonSerializer.Serialize(result))),result);
    }

    internal static (LocalItemAsset Source,uint Cost,ImmutableArray<LocalAssetDebit> Debits) ScentRerollCost(
        LocalCharacter character,LocalAssetsSnapshot before,byte mode,int slot,LocalAmalgamationQuote recipe,
        Func<uint,LocalItemTemplate?> template,Func<uint,bool> isBox,long now)
    {
        if(mode>1)throw new InvalidDataException("Unknown scent payment mode");
        if(recipe.Group!=1||recipe.ResourceHash.Length!=64||recipe.RerollMaterialId==0||recipe.RerollMaterialCount==0)
            throw new InvalidDataException("Incomplete scent attribute change recipe");

        var rows=LocalItemRules.All(before);
        var source=rows.SingleOrDefault(row=>row.Location==0&&row.Slot==slot);
        if(source is null || (mode==0 ? source.Template.TemplateId!=recipe.RerollMaterialId
            : !isBox(source.Template.TemplateId)))
            throw CraftError(22,"The selected attribute change material is missing or ineligible");
        uint materialId=source.Template.TemplateId;
        var material=template(materialId);
        bool Usable(LocalItemAsset row)=>material is {Kind:LocalItemKind.Stackable}&&row.Template.TemplateId==materialId
            &&row.Location==0&&(LocalItemQuickSlots.OpenInventory(row,before)||LocalSharedMaterialRules.IsShared(row))
            &&LocalItemRules.SameBoxSourceTemplate(row.Template,material)&&LocalItemRules.OrdinaryUsable(row)
            &&!LocalFixedExpirationPolicy.IsExpired(row,now);
        if(!Usable(source)||mode==1&&!CanUseCraftItem(character,material!))throw CraftError(22,"The selected attribute change material cannot be consumed");
        uint cost=mode==0?recipe.RerollMaterialCount:1u;
        uint left=cost;
        var debits=ImmutableArray.CreateBuilder<LocalAssetDebit>();
        foreach(var row in rows.Where(Usable).OrderBy(row=>row.InstanceId!=source.InstanceId).ThenBy(row=>row.Slot))
        {
            uint take=Math.Min(left,row.Count);
            debits.Add(new(row.InstanceId,take,row));
            left-=take;
            if(left==0)break;
        }
        if(left!=0)throw CraftError(22,"Insufficient attribute change materials");
        return(source,cost,debits.ToImmutable());
    }
}
