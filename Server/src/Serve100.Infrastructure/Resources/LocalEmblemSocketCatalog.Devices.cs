using Serve100.Game;

namespace Serve100.Infrastructure.Resources;

public sealed partial class LocalEmblemSocketCatalog
{
    private readonly Dictionary<uint,LocalItemTemplate?> _devices=[];

    public bool IsEquipmentSocketDevice(LocalItemTemplate template)
        =>TrySocketDevice(template,out _);

    public bool TrySocketDevice(LocalItemTemplate template,out long? deadline)
    {
        deadline=null;
        lock(_gate)
        {
            if(!_devices.TryGetValue(template.TemplateId,out var device))
            {
                _stackableIndex??=provider.ReadCommerceIndex("stackable");
                if(!_stackableIndex.Entries.TryGetValue(template.TemplateId,out string? path))return false;
                string text=_resources.Text(path);
                var script=new GiftResourceScript(text);
                if(script.Section("stackable type")=="`[etc]` 0"&&script.Section("action type")=="`[add equipment socket]`"
                    &&ValidDeviceIcon(script,provider.BudgetPolicy.IsClient110)
                    &&script.Fields.Count(field=>field.Name=="/action type")==1
                    &&script.Section("action usable place") is "" or "`[seria room]` `[village]` `[dont use assult]`"
                    &&script.Fields.All(field=>field.Name is "name" or "explain" or "flavor text" or "grade" or "rarity"
                        or "usable job" or "/usable job" or "attach type" or "minimum level" or "weight" or "price" or "value"
                        or "icon" or "icon mark" or "icon marks" or "/icon marks" or "stackable type" or "move wav" or "expiration date" or "stack limit"
                        or "action type" or "/action type" or "action usable place" or "/action usable place"
                        or "item category" or "/item category" or "need material" or "/need material" or "purchase limit"
                        or "/purchase limit" or "hide booster info"))
                {
                    device=LocalPvfGiftItemTemplates.Parse(template.TemplateId,false,text,_resources.Hash(path));
                    // Keep the resource date in the use catalog, never rewrite a saved stack.
                    if(provider.BudgetPolicy.IsClient110)
                        device=device with {ResourceExpiration=LocalPvfGiftItemTemplates.Expiration(script.Section("expiration date"))};
                }
                _devices.Add(template.TemplateId,device);
            }
            if(device is null)return false;
            deadline=LocalFixedExpirationPolicy.EffectiveResourceExpiration(device);
            return template.ResourceHash==device.ResourceHash&&template.Kind==device.Kind
                &&template.MinimumLevel==device.MinimumLevel&&template.UsableJobs==device.UsableJobs
                &&(template.ResourceExpiration==device.ResourceExpiration
                    ||provider.BudgetPolicy.IsClient110&&template.ResourceExpiration is null);
        }
    }

    private static bool ValidDeviceIcon(GiftResourceScript script,bool client110)
    {
        var marks=script.Fields.Where(f=>f.Name is "icon marks" or "/icon marks").ToArray();
        if(marks.Length==0)return true;
        if(!client110||marks is not [{Name:"icon marks"},{Name:"/icon marks",Value:""}]
            ||script.Fields.Any(f=>f.Name=="icon mark"))return false;
        return marks[0].Value.ToLowerInvariant() is "`item/iconmark.img` 34" or "`item/iconmark.img` 466"
            or "`item/iconmark_cn.img` 283";
    }
}
