using System.Buffers.Binary;
using Serve100.Game;
using Serve100.Protocol;
using static Serve100.Tests.Client110HostPartyTests;

namespace Serve100.Tests;

internal static class Client110WarPartyTests
{
    public static IEnumerable<(string,Func<Task>)> Cases()
    {
        yield return ("110CN war channel54 normal recruits two real members via C12 C1396 C10 C11",()=>Recruit(0));
        yield return ("110CN war channel54 hard recruits two real members via C12 C1396 C10 C11",()=>Recruit(1));
        yield return ("110CN war party capacities preserve solo modes legacy 100 and channel66",Scopes);
    }

    private static Task Scopes()
    {
        var legacy=LocalPartyPreferences.Default with {Difficulty=5,SemiRaidType=5};
        foreach(ushort mode in new ushort[]{0,1,2,4,6})
        foreach(byte capacity in new byte[]{1,2,3,4})
        {
            var settings=legacy with {SemiRaidMode=mode,Capacity=capacity};
            Check.Equal(capacity==(mode is 0 or 1?4:1),settings.Valid);
            Check.Equal(capacity==(mode is 0 or 1?2:1),(settings with {Client110EvildomWar=true}).Valid);
        }
        var channel66=LocalPartyPreferences.Default with {EvildomChallenge=true};
        Check.True(channel66.Valid&&!(channel66 with {Capacity=2}).Valid&&!(channel66 with {Client110EvildomWar=true}).Valid);
        Check.True(!(legacy with {Client110EvildomWar=true,Capacity=1,SemiRaidMode=3}).Valid);
        return Task.CompletedTask;
    }

    private static async Task Recruit(ushort mode)
    {
        await using var f=await PartyHostFixture.CreateAsync(true,3,54);
        foreach(var player in f.Players)
        {
            var account=player.Account with {Phase=LocalEntryPhase.Selected};
            f.Store.Accounts[account.Account]=new(account,f.Store.Accounts[account.Account].Assets);
            await player.Publish(account,new LocalChannelState(LocalChannelKind.SpecialLobby,true,new(67,1,891,291,0))
                {SpecialChannelId=54,SelectionGeneration=1},
                new LocalPartyPeerState(account.OwnerGuid,account.Epoch,new(0x0100007f,0x0100007f,
                    (ushort)(7000+account.Selected!.Id),0,1500),1));
        }
        LocalPartyIdentity Identity(int n)=>LocalPartyIdentity.CaptureEvildom(f.Players[n].Session,54)!;
        var leader=Identity(0);var peer=Identity(1);var third=Identity(2);
        byte[] Create(byte capacity)=>new PacketWriter().U8(0).U8(0).Block([]).U8(capacity).U32(0).U8(5)
            .U16(0).U8(0).U8(5).U16(mode).U8(7).U32(uint.MaxValue).Bytes();
        static byte[] Invite(ushort uid,byte kind=0)=>new PacketWriter().U16(uid).U8(kind).U32(0).U16(0).U32(0).Bytes();
        Check.Equal("LocalPartyRejected",(await f.SendAsync(0,12,Create(4),1)).Outcome);
        Check.True(f.World.For(leader) is null);
        Check.Equal("LocalPartyCreated",(await f.SendAsync(0,12,Create(2),2)).Outcome);
        var party=f.World.For(leader)!;
        Check.True(party.Settings is {Capacity:2,SemiRaidType:5,Client110EvildomWar:true}&&party.Settings.SemiRaidMode==mode);
        Check.True(LocalPartyWorld.SearchType(peer) is null);
        Check.Equal("LocalPartySearchRejected",(await f.SendAsync(1,1396,BuildSearch110(peer.Character,54,1,semiRaidType:0),3)).Outcome);
        f.ClearFrames();
        var search=BuildSearch110(peer.Character,54,1,semiRaidType:5);
        Check.Equal("LocalPartySearchQueued",(await f.SendAsync(1,1396,search,4)).Outcome);
        var row=f.Sent[1].Single(p=>p.Class==0&&p.Opcode==9).Body;
        Check.Equal((ushort)1,BinaryPrimitives.ReadUInt16LittleEndian(row));
        Check.Equal(party.Id,BinaryPrimitives.ReadUInt16LittleEndian(row.AsSpan(4)));
        Check.Equal((byte)2,row[19]);Check.Equal((byte)5,row[28]);
        Check.Equal(mode,BinaryPrimitives.ReadUInt16LittleEndian(row.AsSpan(29)));
        f.ClearFrames();
        var compact=new PacketWriter().U16(peer.Character).U8(1).U32(0).U32(0).I32(-1)
            .I32(-1).I32(-1).I32(-1).U32(0).U16(0).U16(0).U8(0).Bytes();
        if(mode==1)Array.Resize(ref compact,Client110PartyPackets.SearchRequest80Bytes);
        Check.Equal("LocalPartySearchQueued",(await f.SendAsync(1,1396,compact,14)).Outcome);
        Check.Bytes(row,f.Sent[1].Single(p=>p.Class==0&&p.Opcode==9).Body);
        Check.Equal("LocalNearbyMenuQueued",(await f.SendAsync(1,10,Invite(leader.Character,LocalPartyPeerPackets.NearbyMenuKind),5)).Outcome);
        Check.Equal("LocalPartyInvited",(await f.SendAsync(0,10,Invite(peer.Character),6)).Outcome);
        f.ClearFrames();
        var accept=new PacketWriter().U16(leader.Character).U8(0).U32(0).Bytes();
        Check.Equal("LocalPartyJoined",(await f.SendAsync(1,11,accept,7)).Outcome);
        var joined=f.World.For(peer)!;
        Check.True(joined.Generation==party.Generation&&joined.Members.Select(m=>m.Identity).SequenceEqual(new[]{leader,peer}));
        foreach(var frames in f.Sent.Take(2))
            Check.True(frames.Any(p=>p.Class==0&&p.Opcode==11)&&frames.Any(p=>p.Class==0&&p.Opcode==9));
        Check.Equal("LocalPartyRejected",(await f.SendAsync(0,10,Invite(third.Character),8)).Outcome);
        Check.True(f.World.For(third) is null&&f.World.For(leader)!.Version==joined.Version);
        f.ClearFrames();
        var open=BuildSearch110(third.Character,54,1,semiRaidType:5);
        open[27]=1; // Ready-only search must no longer advertise a full party.
        Check.Equal("LocalPartySearchQueued",(await f.SendAsync(2,1396,open,9)).Outcome);
        Check.Bytes([0,0,0,0],f.Sent[2].Single(p=>p.Class==0&&p.Opcode==9).Body);
    }
}
