using Serve100.Game;

namespace Serve100.Infrastructure.Resources;

public sealed partial class LocalCommerceCatalog
{
    // All four farm levels in dungeonandlifetown.cos select 100000529. The other
    // shop scripts with the same owner are not active in this 110CN town.
    private void PrepareGoodman(HashSet<uint> supported)
    {
        const uint npc=Client110FarmShop.Goodman, shop=Client110FarmShop.Shop;
        if(_resources.TryResolve("itemshop",shop) is not {} path)return;
        uint[] products;
        try
        {
            string role=CommerceResourceTexts.Block(_resources.Text(_resources.Resolve("npc",npc)),"role");
            if(!role.Contains("`[dungeon and life item shop]` 0",StringComparison.Ordinal))
                throw new InvalidDataException("Goodman is missing the Dungeon and Life merchant role");
            products=LocalPvfNpcShopCatalog.ParseGoodmanSeedBags(_resources.Text(path));
        }
        catch(InvalidDataException ex)
        {
            _npcProductGaps.Add(new(npc,shop,0,path,ex.Message));
            return;
        }

        var templates=new Dictionary<uint,LocalItemTemplate>();
        foreach(uint item in products)
        {
            try
            {
                var offer=ReadNpcPurchase(item,templates);
                if(offer is not {UnitPrice:0,Equipment:false,Purchase:{
                    Product:{Kind:LocalItemKind.Stackable,FirstBagSlot:65,LastBagSlot:120},
                    Payments:[{Template:{TemplateId:Client110FarmShop.Seal,AccountCommonInventory:false,
                        AccountMaterialInventory:false},Count:>0}]}})
                    throw new InvalidDataException("Goodman seed bags require a single positive life seal cost and no gold");
                for(int job=0;job<=_resources.BudgetPolicy.MaxJobId;job++)
                    _npc[(npc,shop,(byte)job,item)]=offer;
                supported.Add(item);
                supported.Add(Client110FarmShop.Seal);
            }
            catch(InvalidDataException ex)
            {
                _npcProductGaps.Add(new(npc,shop,item,path,ex.Message));
            }
        }
    }

    private void RequireGoodman(LocalCharacter character,uint npc,uint shop)
    {
        if(character is not {Town:136,Area:0}||shop!=Client110FarmShop.Shop
            ||(npc==0?ResolveShopOwnerNpc(shop):npc)!=Client110FarmShop.Goodman)
            throw new InvalidDataException("Goodman seed purchases require his active shop in the farm town")
                {Data={[nameof(LocalNpcPurchaseStage)]=LocalNpcPurchaseStage.MerchantEligibility}};
        RequireSale(character,Client110FarmShop.Goodman,shop);
    }
}
