using System.Buffers.Binary;
using System.Text.Json;
using Serve100.Game;
using Serve100.Infrastructure.Storage;
using Serve100.Protocol;

namespace Serve100.Tests;

internal static partial class ExpertJobHostTests
{
    private static byte[] JadeRequest(ushort owner,ushort real,ushort other=100)
        =>new PacketWriter().U16(owner).U8(47).U8(2).U16(real).U16(other).Bytes();

    private static async Task<LocalSocialParticipant> SeedJade(MySqlTestDatabase database,MySqlStateStore store,
        LocalSocialParticipant participant,WeiyangDisjointTests.Fixture odd,ushort real,CancellationToken token)
    {
        // In the isolated schema only, put both participants in the same public area.
        // The real jade intentionally collides with a customer's list-0 armor slot.
        var account=participant.Account;
        await using(var db=await database.Factory.OpenAsync(token))
        await using(var tx=await db.BeginTransactionAsync(token))
        {
            using var town=db.CreateCommand();town.Transaction=tx;
            town.CommandText="UPDATE local_entry_characters SET town=39,area=0 WHERE account=@account AND id=@character";
            town.Parameters.AddWithValue("@account",account.Account);town.Parameters.AddWithValue("@character",account.Selected!.Id);
            await town.ExecuteNonQueryAsync(token);
            foreach(var row in new[]{odd.Odd(100,real),odd.Odd(101,100)})
            {
                using var insert=db.CreateCommand();insert.Transaction=tx;
                insert.CommandText="""
                    INSERT INTO local_asset_uid_registry(uid) VALUES(@uid);
                    INSERT INTO local_item_assets(account,character_id,instance_id,template_json,count,location,slot,attributes_json,raw119,detail)
                    VALUES(@account,@character,@instance,@template,1,47,@slot,@attributes,@core,'')
                    """;
                insert.Parameters.AddWithValue("@account",account.Account);insert.Parameters.AddWithValue("@character",account.Selected.Id);
                insert.Parameters.AddWithValue("@uid",row.InstanceId.ToByteArray(bigEndian:true));insert.Parameters.AddWithValue("@instance",row.InstanceId.ToString("N"));
                insert.Parameters.AddWithValue("@template",JsonSerializer.SerializeToUtf8Bytes(row.Template));
                insert.Parameters.AddWithValue("@attributes",JsonSerializer.SerializeToUtf8Bytes(row.Attributes));
                insert.Parameters.AddWithValue("@slot",row.Slot);insert.Parameters.AddWithValue("@core",row.Raw119.ToArray());
                await insert.ExecuteNonQueryAsync(token);
            }
            await tx.CommitAsync(token);
        }
        var current=await store.ReadLocalEntryAsync(account.OwnerGuid,account.Epoch,token);
        return await store.ReadSocialParticipantAsync(current,token);
    }

    private static void AssertJadeBatch(List<WirePacket> frames,ushort owner,ushort real,LocalAssetsSnapshot before,
        GameSession session,uint gold,ushort durability)
    {
        var after=session.Snapshot.Get<LocalAssetsSnapshot>()!;
        var original=LocalItemRules.All(before);
        var final=LocalItemRules.All(after);
        Check.Equal((long)gold,after.Gold);
        Check.Equal(before.Receipts.Count+1,after.Receipts.Count);
        Check.Equal(2,original.Count(row=>row.Location==47));
        foreach(var row in original)
            if(row.Location==47)Check.True(final.All(item=>item.InstanceId!=row.InstanceId));
            else Check.True(final.Any(item=>LocalItemRules.Same(item,row)));
        Check.Equal(original.Length,final.Length);
        var ack=frames[0];
        Check.True(ack is {Class:1,Opcode:235});
        Check.Equal(38,ack.Body.Length);
        Check.Equal((byte)1,ack.Body[0]);Check.Equal((byte)2,ack.Body[1]);
        Check.Equal(real,BinaryPrimitives.ReadUInt16LittleEndian(ack.Body.AsSpan(2)));
        Check.Equal((ushort)100,BinaryPrimitives.ReadUInt16LittleEndian(ack.Body.AsSpan(4)));
        Check.Equal((byte)47,ack.Body[6]);
        Check.Equal(owner,BinaryPrimitives.ReadUInt16LittleEndian(ack.Body.AsSpan(7)));
        Check.Equal((byte)2,ack.Body[9]);
        Check.Equal(gold,BinaryPrimitives.ReadUInt32LittleEndian(ack.Body.AsSpan(30)));
        Check.Equal((int)durability,BinaryPrimitives.ReadInt32LittleEndian(ack.Body.AsSpan(34)));
        var cleared=frames.Single(p=>p.Class==0&&p.Opcode==14&&p.Body[0]==47).Body;
        Check.Equal(3+188*2,cleared.Length);
        var bag=frames.Single(p=>p.Class==0&&p.Opcode==14&&p.Body[0]==0).Body;
        int rows=BinaryPrimitives.ReadUInt16LittleEndian(bag.AsSpan(1));
        Check.Equal(3+188*rows,bag.Length);
        for(int i=0;i<2;i++)
        {
            int offset=3+188*i;
            Check.Equal(i==0?real:(ushort)100,BinaryPrimitives.ReadUInt16LittleEndian(cleared.AsSpan(offset)));
            Check.Equal(uint.MaxValue,BinaryPrimitives.ReadUInt32LittleEndian(cleared.AsSpan(offset+2)));
            uint id=i==0?11u:12u,amount=i==0?3u:6u;
            var item=final.Single(row=>row.Location==0&&row.Template.TemplateId==id);
            Check.True(item.InstanceId!=Guid.Empty);Check.Equal(amount,item.Count);
            Check.True(Enumerable.Range(0,2).Any(j=>BinaryPrimitives.ReadUInt16LittleEndian(ack.Body.AsSpan(10+j*10))==item.Slot
                &&BinaryPrimitives.ReadUInt32LittleEndian(ack.Body.AsSpan(12+j*10))==id
                &&BinaryPrimitives.ReadUInt32LittleEndian(ack.Body.AsSpan(16+j*10))==amount));
            Check.True(Enumerable.Range(0,rows).Any(j=>BinaryPrimitives.ReadUInt16LittleEndian(bag.AsSpan(3+j*188))==item.Slot
                &&BinaryPrimitives.ReadUInt32LittleEndian(bag.AsSpan(5+j*188))==id
                &&BinaryPrimitives.ReadUInt32LittleEndian(bag.AsSpan(9+j*188))==amount));
        }
    }
}
