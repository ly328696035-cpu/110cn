using System.Collections.Immutable;

namespace Serve100.Game;

// A ticket is written only by the disconnect path. Do not retain the session,
// account inventory or the whole dungeon definition for its lifetime.
public sealed class LocalPartyRejoinState
{
    private LocalPartyRejoinState(LocalDungeonState run)
    {
        RunId=run.RunId;
        Special=run.WeiyangEntry is not null||run.ExileEntry is not null||run.BlackPurgatoryEntry is not null;
        Generation=run.SharedPartyGeneration;
        Character=run.CharacterId;
        Owner=run.FactOwner;
        Epoch=run.FactEpoch;
        Visited=run.Visited;
        Dead=run.DeadActors;
        Missed=run.OfflineDeaths?.Actors??[];
        Experience=run.MonsterExperienceTotals;
        Drops=run.GroundDrops;
        DeathCycle=run.DeathCycle;
        LastRevived=run.LastRevived;
    }
    public Guid RunId {get;}
    public bool Special {get;}
    internal bool Matches(LocalDungeonState original)=>Special&&Character==original.CharacterId&&RunId==original.RunId
        &&Generation==original.SharedPartyGeneration&&Owner==original.FactOwner&&Epoch==original.FactEpoch;
    private Guid Generation {get;}
    private ushort Character {get;}
    private Guid Owner {get;}
    private long Epoch {get;}
    private ImmutableHashSet<(byte X,byte Y)> Visited {get;}
    private ImmutableHashSet<ushort> Dead {get;}
    private ImmutableHashSet<ushort> Missed {get;}
    private ImmutableArray<uint> Experience {get;}
    private ImmutableDictionary<uint,LocalDungeonGroundDrop> Drops {get;}
    private uint DeathCycle {get;}
    private bool LastRevived {get;}

    public static LocalPartyRejoinState? Capture(LocalAccountSnapshot account,LocalDungeonState? run)
        =>run is {Phase:LocalDungeonPhase.Ready or LocalDungeonPhase.Loading,Death:null,DungeonCleared:false}
            &&run.Current(account)&&run.RunId!=Guid.Empty&&account.Selected!.Gameplay.Progression.Hp>0
            &&(LocalOperationHopeAdmission.IsOrdinaryPartyRun(run)||run.Phase==LocalDungeonPhase.Ready
                &&(LocalOperationHopeAdmission.IsWeiyangPartyRun(run)||run.ExileEntry?.Matches(run)==true
                    ||run.BlackPurgatoryEntry?.Matches(run)==true))?new(run):null;

    // Loading may already have committed this player's move. A room first
    // visited by the party after disconnection cannot silently confer paid access.
    public bool CanResume(LocalPartyDungeonCohort cohort)
        =>!Special&&cohort.PendingGuildEvent is null&&cohort.Roster.Generation==Generation
            &&cohort.Run is {Phase:LocalDungeonPhase.Ready,DungeonCleared:false} run
            &&run.SharedPartyGeneration==Generation&&run.RunId==RunId&&LocalOperationHopeAdmission.IsOrdinaryPartyRun(run)
            &&(run.Definition!.RoomFatigueCost==0||run.Visited.IsSubsetOf(Visited));

    internal LocalDungeonState? Restore(LocalDungeonState run,LocalAccountSnapshot account,LocalAssetsSnapshot assets,
        IEnumerable<SessionSnapshot> peers)
    {
        if(run.CharacterId!=Character||run.RunId!=RunId||run.SharedPartyGeneration!=Generation
            ||!Dead.IsSubsetOf(run.DeadActors)||!Missed.IsSubsetOf(Dead))return null;
        run=run with {ReceiptOwner=Owner,ReceiptEpoch=Epoch,MonsterExperienceTotals=Experience,
            GroundDrops=Drops,Death=null,DeathCycle=DeathCycle,LastRevived=LastRevived,OfflineDeaths=null};
        if(run.DeadActors.IsEmpty)return run;

        var absent=run.DeadActors.Except(Dead).Union(Missed);
        var unknown=run.DeadActors.ToHashSet();
        foreach(var room in LocalDungeonStoryLayers.CombatRooms(run.Definition!))
        {
            int first=LocalDungeonNavigation.ActorBase(run with {Room=room});
            for(int index=0;index<room.Monsters.Length;index++)
            {
                ushort actor=checked((ushort)(first+index));
                if(!unknown.Remove(actor))continue;
                if(!absent.Contains(actor))
                {
                    // A missing pre-disconnect receipt is never an offline kill.
                    LocalDungeonCombatRules.ReadCommittedDeath(account,assets,run,room,actor);
                    continue;
                }
                if(assets.Receipts.ContainsKey(LocalDungeonCombatRules.DeathKey(run,room,actor)))return null;
                if(!Missed.Contains(actor)&&!peers.Any(peer=>Witnessed(peer,room,actor)))return null;
            }
        }
        if(unknown.Count!=0)return null;
        return absent.IsEmpty?run:run with {OfflineDeaths=new(RunId,Generation,Character,absent)};
    }

    private bool Witnessed(SessionSnapshot peer,LocalDungeonRoom room,ushort actor)
    {
        if(peer.Get<LocalAccountSnapshot>() is not {} account||peer.Get<LocalAssetsSnapshot>() is not {} assets
            ||!assets.Current(account)||peer.Get<LocalDungeonState>() is not {} run||!run.Current(account)
            ||run.SharedPartyGeneration!=Generation||run.RunId!=RunId||!run.DeadActors.Contains(actor)
            ||run.OfflineDeaths?.Contains(run,actor)==true)return false;
        return !LocalDungeonCombatRules.ReadCommittedDeath(account,assets,run,room,actor).DungeonCleared;
    }
}

// In-memory, per participant. These monsters stay dead in the shared scene
// but never count towards this character's kills, experience or reward weight.
internal sealed record LocalOfflinePartyDeaths(Guid Run,Guid Generation,ushort Character,ImmutableHashSet<ushort> Actors)
{
    internal bool Contains(LocalDungeonState run,ushort actor)=>run.RunId==Run&&run.SharedPartyGeneration==Generation
        &&run.CharacterId==Character&&Actors.Contains(actor);
}
