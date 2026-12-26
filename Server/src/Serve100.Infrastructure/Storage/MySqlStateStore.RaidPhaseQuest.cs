using System.Collections.Immutable;
using System.Data;
using System.Globalization;
using MySqlConnector;
using Serve100.Game;

namespace Serve100.Infrastructure.Storage;

internal sealed partial class MySqlStateStore:ILocalRaidPhaseQuestStore
{
    public async ValueTask<ImmutableArray<LocalRaidQuestPhase>> ReadRecentRaidPhasesAsync(LocalAccountSnapshot account,
        uint sirocoLimit,uint ozmaLimit,CancellationToken token)
    {
        try
        {
            using var db=await _factory.OpenAsync(token);
            using var tx=await db.BeginTransactionAsync(IsolationLevel.RepeatableRead,isReadOnly:true,cancellationToken:token);
            FenceAssets(await ReadLocalSnapshot(db,tx,token,account.Account),account);
            using var read=db.CreateCommand();read.Transaction=tx;
            // Bound each raid, stage and mode independently. Later guide runs must not
            // displace qualifying clears. Normal omits Mode in the stored manifest.
            read.CommandText="""
                WITH phases AS (
                    SELECT a.raid_type,c.raid_id,c.stage_index,COALESCE(JSON_EXTRACT(c.manifest,'$.Mode'),0) AS raid_mode,
                           JSON_UNQUOTE(JSON_EXTRACT(c.manifest,'$.CompletedAt')) AS completed_at
                    FROM local_raid_attempts a
                    JOIN local_raid_completions c ON c.raid_id=a.raid_id AND c.stage_index IN (0,1)
                    WHERE a.account=@account AND a.character_id=@uid AND
                          ((a.raid_type=6 AND @siroco>0) OR (a.raid_type=7 AND @ozma>0 AND c.stage_index=1))
                      AND JSON_EXTRACT(c.manifest,'$.RaidType')=a.raid_type
                      AND JSON_CONTAINS(c.manifest,JSON_OBJECT('Eligible',CAST('true' AS JSON),
                          'Member',JSON_OBJECT('Uid',CAST(@uid AS UNSIGNED),'Account',@account)),'$.Members')
                ), ranked AS (
                    SELECT phases.*, ROW_NUMBER() OVER(PARTITION BY raid_type,stage_index,raid_mode
                        ORDER BY CAST(completed_at AS DATETIME(6)) DESC,completed_at DESC,raid_id) AS ordinal
                    FROM phases
                )
                SELECT raid_id,stage_index,completed_at,CAST(raid_mode AS UNSIGNED),raid_type
                FROM ranked WHERE ordinal<=IF(raid_type=7,@ozma,@siroco)
                ORDER BY raid_type,stage_index,ordinal,raid_mode
                """;
            read.Parameters.AddWithValue("@account",account.Account);read.Parameters.AddWithValue("@uid",account.Selected!.Id);
            read.Parameters.AddWithValue("@siroco",sirocoLimit);read.Parameters.AddWithValue("@ozma",ozmaLimit);
            var facts=ImmutableArray.CreateBuilder<LocalRaidQuestPhase>();
            using(var rows=await read.ExecuteReaderAsync(token))
                while(await rows.ReadAsync(token))
                    facts.Add(new(Guid.ParseExact(rows.GetString(0),"N"),rows.GetByte(4),rows.GetByte(1),
                        DateTimeOffset.Parse(rows.GetString(2),CultureInfo.InvariantCulture,DateTimeStyles.RoundtripKind)){Mode=(LocalRaidMode)rows.GetByte(3)});
            tx.Commit();return facts.ToImmutable();
        }
        catch(MySqlException ex){throw new LocalEntryPersistenceException("RaidQuestPhaseRead",ex);}
    }
}
