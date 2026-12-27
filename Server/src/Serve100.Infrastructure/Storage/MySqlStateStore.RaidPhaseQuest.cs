using System.Collections.Immutable;
using System.Data;
using System.Globalization;
using MySqlConnector;
using Serve100.Game;

namespace Serve100.Infrastructure.Storage;

internal sealed partial class MySqlStateStore:ILocalRaidPhaseQuestStore
{
    public async ValueTask<ImmutableArray<LocalRaidQuestPhase>> ReadRecentRaidPhasesAsync(LocalAccountSnapshot account,
        IReadOnlyDictionary<byte,uint> limits,CancellationToken token)
    {
        try
        {
            using var db=await _factory.OpenAsync(token);
            using var tx=await db.BeginTransactionAsync(IsolationLevel.RepeatableRead,isReadOnly:true,cancellationToken:token);
            FenceAssets(await ReadLocalSnapshot(db,tx,token,account.Account),account);
            using var read=db.CreateCommand();read.Transaction=tx;
            // Rank only after matching the same eligible character's facts. Otherwise
            // later ordinary finishes can evict earlier leader / challenge clears.
            read.CommandText="""
                WITH phases AS (
                    SELECT a.raid_type,c.raid_id,c.stage_index,COALESCE(JSON_EXTRACT(c.manifest,'$.Mode'),0) AS raid_mode,
                           JSON_UNQUOTE(JSON_EXTRACT(c.manifest,'$.CompletedAt')) AS completed_at,
                           COALESCE(m.quest_flags,0) AS quest_flags
                    FROM local_raid_attempts a
                    JOIN local_raid_completions c ON c.raid_id=a.raid_id AND c.stage_index IN (0,1)
                    JOIN JSON_TABLE(c.manifest,'$.Members[*]' COLUMNS (
                        member_num FOR ORDINALITY,
                        quest_flags INT UNSIGNED PATH '$.QuestFlags' NULL ON EMPTY ERROR ON ERROR
                    )) AS m ON JSON_CONTAINS(c.manifest,JSON_OBJECT(
                          'Member',JSON_OBJECT('Uid',CAST(@uid AS UNSIGNED),'Account',@account)),
                          CONCAT('$.Members[',m.member_num-1,']'))
                      AND (JSON_CONTAINS(c.manifest,CAST('true' AS JSON),CONCAT('$.Members[',m.member_num-1,'].Eligible'))
                           OR (a.raid_type=3 AND c.stage_index=0 AND m.quest_flags=@interceptors
                               AND COALESCE(JSON_EXTRACT(c.manifest,'$.Mode'),0)=0))
                    WHERE a.account=@account AND a.character_id=@uid AND
                          ((a.raid_type=6 AND @siroco>0) OR (a.raid_type=7 AND @ozma>0)
                           OR (a.raid_type=3 AND @prey>0)
                           OR (a.raid_type=0 AND @anton>0 AND c.stage_index=1)
                           OR (a.raid_type=1 AND @luke>0 AND c.stage_index=1)
                           OR (a.raid_type=2 AND @fiendwar>0 AND c.stage_index=0))
                      AND COALESCE(JSON_EXTRACT(c.manifest,'$.RaidType'),0)=a.raid_type
                      AND COALESCE(JSON_EXTRACT(c.manifest,'$.StageIndex'),0)=c.stage_index
                ), ranked AS (
                    SELECT phases.*, ROW_NUMBER() OVER(PARTITION BY raid_type,stage_index,raid_mode,quest_flags
                        ORDER BY CAST(completed_at AS DATETIME(6)) DESC,completed_at DESC,raid_id) AS ordinal
                    FROM phases
                )
                SELECT raid_id,stage_index,completed_at,CAST(raid_mode AS UNSIGNED),raid_type,quest_flags
                FROM ranked WHERE ordinal<=CASE raid_type
                    WHEN 0 THEN @anton WHEN 1 THEN @luke WHEN 2 THEN @fiendwar
                    WHEN 3 THEN @prey WHEN 6 THEN @siroco WHEN 7 THEN @ozma ELSE 0 END
                ORDER BY raid_type,stage_index,completed_at DESC,raid_id
                """;
            read.Parameters.AddWithValue("@account",account.Account);read.Parameters.AddWithValue("@uid",account.Selected!.Id);
            read.Parameters.AddWithValue("@anton",limits.GetValueOrDefault((byte)0));
            read.Parameters.AddWithValue("@luke",limits.GetValueOrDefault((byte)1));
            read.Parameters.AddWithValue("@fiendwar",limits.GetValueOrDefault((byte)2));
            read.Parameters.AddWithValue("@prey",limits.GetValueOrDefault((byte)3));
            read.Parameters.AddWithValue("@interceptors",(ushort)LocalRaidQuestFlags.PreyInterceptors);
            read.Parameters.AddWithValue("@siroco",limits.GetValueOrDefault((byte)6));
            read.Parameters.AddWithValue("@ozma",limits.GetValueOrDefault((byte)7));
            var facts=ImmutableArray.CreateBuilder<LocalRaidQuestPhase>();
            using(var rows=await read.ExecuteReaderAsync(token))
                while(await rows.ReadAsync(token))
                    facts.Add(new(Guid.ParseExact(rows.GetString(0),"N"),rows.GetByte(4),rows.GetByte(1),
                        DateTimeOffset.Parse(rows.GetString(2),CultureInfo.InvariantCulture,DateTimeStyles.RoundtripKind))
                        {Mode=(LocalRaidMode)rows.GetByte(3),QuestFlags=(LocalRaidQuestFlags)rows.GetUInt16(5)});
            tx.Commit();return facts.ToImmutable();
        }
        catch(MySqlException ex){throw new LocalEntryPersistenceException("RaidQuestPhaseRead",ex);}
    }
}
