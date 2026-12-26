using System.Buffers.Binary;
using Serve100.Game;
using Serve100.Host;
using Serve100.Infrastructure.Resources;
using Serve100.Protocol;

namespace Serve100.Tests;

internal static partial class LocalPlayerTradeTests
{
    internal const uint WisdomSword=101000997;
    private const uint SealedTitle=400330540;
    internal static LocalItemAsset SpecialWeapon(LocalItemTemplate template,Guid uid)
    {
        var row=SealedWisdom(template,uid);
        var raw=row.Raw119.ToArray();
        raw[87]=8;
        BinaryPrimitives.WriteUInt32LittleEndian(raw.AsSpan(14),123456);
        raw[18]=2;
        raw[19]=3;
        BinaryPrimitives.WriteUInt16LittleEndian(raw.AsSpan(20),321);
        raw[0x60]=1;
        return row with {Raw119=[..raw],Attributes=row.Attributes with
            {Forge=8,Enchantment=123456,EnchantUpgradeCount=2,AmplificationType=3,AmplificationValue=321}};
    }

    private static void WeiyangUnlock()
    {
        const long now=1770000000;
        foreach(int kind in new[]{0,1,2})
        {
            var row=WeiyangItem(kind);
            var policy=new WeiyangPolicy(row);
            LocalPlayerTradeRules.RequireOffer(row,1,policy,now);
            var unlocking=row with {Attributes=row.Attributes with {UnlockAt=now+300}};
            Check.Throws<InvalidDataException>(()=>LocalPlayerTradeRules.RequireOffer(unlocking,1,policy,now));
            var proof=new LocalPlayerTradeProof(Guid.NewGuid(),[],[new(3,unlocking,1)],0,0,now);
            Check.Throws<InvalidDataException>(()=>LocalPlayerTradeRules.Plan(Participant(1,"cloud:1",0),
                Participant(2,"cloud:2",0,unlocking),proof,policy));
        }
    }

    private static void EquipmentDuration()
    {
        const string effect="[then]\n[target]\n`myself` -1\n[equipment duration]\n15000\n[/then]\n";
        const string multi="[multiple then]\n"+effect+"[/multiple then]\n";
        void Verify(string portion,bool timed,bool equipment=true)
        {
            string text="[attach type]\n`[sealing]`\n"+portion;
            var script=new GiftResourceScript(text);
            Check.Equal(timed,LocalPlayerMailPolicy.LifetimeRestricted(script,equipment));
            var permission=LocalAuctionItemCatalog.ParsePermission(WisdomSword,text,new string('A',64),equipment);
            Check.Equal(timed,permission.LifetimeRestricted);
            Check.Equal(LocalMailAttachmentRule.Sealed,permission.Rule);
        }
        Verify(effect+multi,false);
        Verify(effect.Replace("15000","0"),false);
        Verify(effect,true,false);
        foreach(string restricted in new[]{"[equipment duration]\n5000",effect+"[equipment duration]\n1",
            effect.Replace("[/then]",""),effect.Replace("[/then]","[/if]"),effect.Replace("15000","-1"),
            "[other]\n"+effect+"[/other]",effect+"[usable period]\n1",effect.Replace("equipment duration","daily delete item")})
            Verify(restricted,true);
    }

    private static void SpecialTrade(string path,string profile)
    {
        using var resources=new PvfResourceProvider(path,profile,budgetPolicy:ResourceBudgetPolicy.Client110);
        var templates=new LocalPvfItemTemplates(resources);templates.Prepare([WisdomSword,SealedTitle]);
        var policy=new LocalPlayerMailPolicy(resources,templates);policy.Prepare([WisdomSword,SealedTitle]);
        foreach(var id in new[]{WisdomSword,SealedTitle})
        {
            Check.True(policy.Attachment(id) is {Rule:LocalMailAttachmentRule.Sealed,LifetimeRestricted:false,TradeOnlyAuction:false});
            var text=resources.ReadText(resources.ReadIndex("equipment",1048576).Entries[id],resources.BudgetPolicy.MaxScriptBytes);
            Check.True(LocalAuctionItemCatalog.ParsePermission(id,text,templates.Get(id)!.ResourceHash,true)
                is {Rule:LocalMailAttachmentRule.Sealed,LifetimeRestricted:false,TradeOnlyAuction:false});
        }
        var sword=SpecialWeapon(templates.Get(WisdomSword)!,Guid.NewGuid());
        var titleTemplate=templates.Get(SealedTitle)!;
        var titleRaw=new byte[119];titleRaw[13]=1;
        var title=LocalTitleEnchantCore.WithState(new(Guid.NewGuid(),titleTemplate,1,0,9,
            new(432,0,Binding:1),[..titleRaw],[]),new(124,320,new string('B',64)));
        var a=Participant(1,"cloud:1",10000);
        a=a with {Assets=LocalItemRules.WithItems(a.Assets!,[sword])};
        var b=Participant(2,"cloud:2",10000,title);
        const long now=1770000000;
        var proof=new LocalPlayerTradeProof(Guid.NewGuid(),[new(3,sword,1)],[new(4,title,1)],0,0,now);
        var plan=LocalPlayerTradeRules.Plan(a,b,proof,policy);
        Check.True(LocalItemRules.Same(title,plan.SenderNext.Assets!.Items.Single()));
        var received=LocalItemRules.FromWeapon(plan.RecipientNext.Assets!.Weapons.Single());
        Check.True(LocalItemRules.Same(sword with {Raw119=sword.Raw119.SetItem(0x60,0)},received));
        var projected=Client110AssetsPackets.ItemRow(LocalAssetsModule.ItemView(received));
        Check.Equal((byte)7,projected[10]);Check.Equal((byte)8,projected[87]);
        Check.True(projected.AsSpan(13,9).SequenceEqual(sword.Raw119.AsSpan(13,9)));
        Check.Equal((byte)0,projected[0x60]);
        // The null metadata format has only native bytes for enchantment and upgrade.
        var legacy=LocalItemRules.FromWeapon(LocalItemRules.ToWeapon(sword) with {Attributes=null});
        Check.True(LocalItemRules.Same(sword,legacy));
        LocalPlayerTradeRules.RequireOffer(legacy,1,policy,now);
        // Both representations of the packed reinforcement byte must survive projection.
        var packed=sword with {Raw119=sword.Raw119.SetItem(10,0xA7)};
        foreach(var variant in new[]{packed,packed with {Attributes=packed.Attributes with {Reinforcement=0xA7}}})
        {
            LocalPlayerTradeRules.RequireOffer(variant,1,policy,now);
            Check.Equal((byte)0xA7,Client110AssetsPackets.ItemRow(LocalAssetsModule.ItemView(variant))[10]);
        }
        foreach(int offset in new[]{10,14,18,19,20,87})
        {
            var bad=sword with {Raw119=sword.Raw119.SetItem(offset,(byte)(sword.Raw119[offset]^1))};
            Check.Throws<InvalidDataException>(()=>LocalPlayerTradeRules.RequireOffer(bad,1,policy,now));
            var changed=a with {Assets=LocalItemRules.WithItems(a.Assets!,[bad])};
            var invalid=proof with {SenderOffers=[new(3,bad,1)]};
            Check.Throws<InvalidDataException>(()=>LocalPlayerTradeRules.Plan(changed,b,invalid,policy));
        }
    }
}
