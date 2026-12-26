using System.Buffers.Binary;
using Serve100.Game;
using Serve100.Host;
using Serve100.Protocol;

namespace Serve100.Tests;

internal static partial class PlayerTradeHostTests
{
    private static async Task WeiyangSortTrade()
    {
        foreach(int kind in new[]{0,1,2})
        {
            var original=LocalPlayerTradeTests.WeiyangItem(kind);
            var offered=original with {Raw119=original.Raw119.SetItem(0x60,1)};
            await using var f=await Fixture.Create(item:offered,client110:true);
            await f.Accept();
            await f.Move(f.Left,offered.Location,offered.Slot,offered.Template.TemplateId,1,4,0);
            var peer=f.Frames[f.Right.Session.Id];
            var preview=peer.Last(p=>p.Opcode==15).Body;
            Check.Equal(188,preview.Length);Check.Equal((byte)0,preview[0x60]);
            Check.True(LocalItemRules.Same(offered,f.State(f.Left)!.Offers.Single().Source));
            foreach(byte stage in new byte[]{5,1,3}){await f.StateRequest(f.Left,stage);await f.StateRequest(f.Right,stage);}
            Check.Equal(1,f.Store.Commits);
            var buyer=f.Store.Participants["cloud:2"];
            var received=buyer.Assets!.Items.Single();
            Check.True(LocalItemRules.Same(LocalItemTradeRules.AdvanceTransfer(original),received));
            Check.True(LocalItemRules.Same(offered,buyer.Account.Selected!.Gameplay.PlayerTradeReceipts.Single().Value.Received.Single().Source));
            var sync=peer.Last(p=>p.Opcode==13&&p.Body[0]==offered.Location).Body;
            Check.Equal(191,sync.Length);Check.Equal((byte)0,sync[3+0x60]);
            Check.True(sync.AsSpan(3+128,16).SequenceEqual(preview.AsSpan(128,16)));
            if(kind==2)Check.Equal((byte)1,sync[3+120]);
        }
    }

    private static async Task SpecialTitleTrade(int scenario)
    {
        const uint id=10040001;
        var template=new LocalItemTemplate(id,LocalItemKind.Equipment,9,64,13,1,0,1,ushort.MaxValue,new string('A',64))
            {WornSlotIsNative=true};
        var raw=new byte[119];
        raw[13]=1;raw[0x60]=1;
        BinaryPrimitives.WriteUInt32LittleEndian(raw.AsSpan(14),123456);
        var source=LocalTitleEnchantCore.WithState(new(Guid.NewGuid(),template,1,0,9,
            new(321,0,Enchantment:scenario==3?123457U:123456U,Binding:1),[..raw],[]),new(124,320,new string('B',64)));
        await using var f=await Fixture.Create(item:source,client110:true);
        await f.Accept();
        await f.Move(f.Left,0,9,id,1,4,3);
        var peer=f.Frames[f.Right.Session.Id];
        if(scenario==3)
        {
            Check.True(!peer.Any(p=>p.Opcode==15)&&f.State(f.Left)!.Offers.IsEmpty);
            Check.Equal(0,f.Store.Commits);
            return;
        }
        var preview=peer.Last(p=>p.Opcode==15).Body;
        Check.Equal(188,preview.Length);
        Check.Equal((ushort)3,BinaryPrimitives.ReadUInt16LittleEndian(preview));
        Check.Equal((byte)1,preview[13]);
        Check.Equal(123456U,BinaryPrimitives.ReadUInt32LittleEndian(preview.AsSpan(14)));
        Check.Equal((byte)0,preview[0x60]);
        Check.Equal((ushort)124,BinaryPrimitives.ReadUInt16LittleEndian(preview.AsSpan(97)));
        Check.Equal((ushort)320,BinaryPrimitives.ReadUInt16LittleEndian(preview.AsSpan(99)));
        Check.True(LocalItemRules.Same(source,f.State(f.Left)!.Offers.Single().Source));
        if(scenario==0)
        {
            foreach(byte stage in new byte[]{5,1,3}){await f.StateRequest(f.Left,stage);await f.StateRequest(f.Right,stage);}
            Check.Equal(1,f.Store.Commits);
            Check.True(f.Store.Participants["cloud:1"].Assets!.Items.IsEmpty);
            var bag=f.Store.Participants["cloud:2"].Assets!;
            var received=bag.Items.Single();
            Check.True(LocalItemRules.Same(source with {Raw119=source.Raw119.SetItem(0x60,0)},received));
            var expected=Client110AssetsPackets.ItemRow(LocalAssetsModule.ItemView(received));
            Check.True(preview.AsSpan(2).SequenceEqual(expected.AsSpan(2)));
            Check.True(peer.Last(p=>p.Opcode==13).Body.AsSpan().IndexOf(expected)>=0);
            Check.True(peer.Any(p=>p.Opcode==18));
            return;
        }
        if(scenario==1)await f.StateRequest(f.Left,2);
        else {f.Left.Session.Cancel();await f.Module.ClosedAsync(f.Left.Session,[f.Right],default);}
        Check.Equal(0,f.Store.Commits);
        Check.True(peer.Any(p=>p.Opcode==16)&&!peer.Any(p=>p.Opcode==18));
        Check.True(LocalItemRules.Same(source,f.Store.Participants["cloud:1"].Assets!.Items.Single()));
        Check.True(f.Store.Participants["cloud:2"].Assets!.Items.IsEmpty);
    }
}
