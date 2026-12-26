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

    private static void SpecialTrade(string path,string profile)
    {
        using var resources=new PvfResourceProvider(path,profile,budgetPolicy:ResourceBudgetPolicy.Client110);
        var templates=new LocalPvfItemTemplates(resources);templates.Prepare([WisdomSword,SealedTitle]);
        var policy=new LocalPlayerMailPolicy(resources,templates);policy.Prepare([WisdomSword,SealedTitle]);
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
