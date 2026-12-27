using System.Collections.Immutable;

namespace Serve100.Game;

public sealed record LocalSpecialPartyExpiryCommand(Guid RunId):SessionCommand;

internal sealed record LocalExileAdmissionOwner(Guid Owner,long Epoch,long Selection);

// Held by the active challenge, never by the ticket. No account, connection, inventory or
// stale gameplay authority survives the disconnect. The room cannot advance while a seat is missing.
internal sealed record LocalSpecialPartyPause(LocalDungeonState Personal,string Account,uint Created,byte Slot,int Channel,
    long Selection,int NextActor,ImmutableArray<ushort> Members,DateTimeOffset ExpiresAt);

public sealed partial class LocalPartyDungeonCoordinator
{
    private sealed record SpecialRoom(LocalPartyRoster Roster,LocalDungeonState Run,ImmutableHashSet<Guid> Loaded,
        LocalSpecialPartyPause? Pause,LocalPartyDungeonCohort? Weiyang=null,LocalBlackPurgatoryCohort? Black=null,LocalExileState? Exile=null)
    {
        public IModuleState Change(SessionSnapshot snapshot,LocalPartyRoster roster,LocalSpecialPartyPause? next)
        {
            var loaded=roster.Members.Select(m=>m.Identity.Session.Id).ToImmutableHashSet();
            if(Weiyang is {} party)
            {
                var state=snapshot.Get<LocalPartyDungeonWorldState>()!;
                return state with {Cohorts=state.Cohorts.SetItem(roster.Generation,party with {Roster=roster,Loaded=loaded,Rejoin=next})};
            }
            if(Black is {} black)
            {
                var state=snapshot.Get<LocalBlackPurgatoryWorldState>()!;
                return state with {Cohorts=state.Cohorts.SetItem(roster.Generation,black with {Roster=roster,Loaded=loaded,Rejoin=next})};
            }
            var exile=Exile!;
            if(next is null&&Pause is {} old&&!exile.AdmissionOwners.ContainsKey(old.Personal.CharacterId))
                exile=exile with {AdmissionOwners=exile.AdmissionOwners.Add(old.Personal.CharacterId,
                    new(old.Personal.Owner,old.Personal.Epoch,old.Selection))};
            var publication=snapshot.Get<LocalExileWorldState>()!;
            return publication with {Challenges=publication.Challenges.SetItem(roster.Generation,exile with {Roster=roster,Loaded=loaded,Rejoin=next})};
        }

        public bool SameRoom(LocalDungeonState member)=>member is
            {Phase:LocalDungeonPhase.Ready,Death:null,DungeonCleared:false,Room:not null,PendingBossCleanup.Count:0}
            &&member.RunId==Run.RunId&&member.SharedPartyGeneration==Roster.Generation&&member.Seed==Run.Seed
            &&member.Gate==Run.Gate&&member.Definition?.ResourceHash==Run.Definition?.ResourceHash
            &&member.Definition?.Id==Run.Definition?.Id&&member.ActorFirst==Run.ActorFirst
            &&member.Room.MapId==Run.Room?.MapId&&member.Progress.SameFacts(Run.Progress)
            &&(Weiyang is not null&&LocalOperationHopeAdmission.IsWeiyangPartyRun(member)&&SameGuildWorld(Run,member)
                ||Black is not null&&member.BlackPurgatoryEntry?.ChallengeId==Black.ChallengeId&&member.BlackPurgatoryEntry.Matches(member)
                ||Exile is not null&&member.ExileEntry?.Challenge==Exile.Challenge&&member.ExileEntry.Matches(member));
    }

    private SpecialRoom? ReadSpecial(SessionSnapshot owner,Guid generation)
    {
        if(owner.Get<LocalPartyDungeonWorldState>()?.Cohorts.GetValueOrDefault(generation) is
            {PendingGuildEvent:null,Run.WeiyangEntry:not null} w&&LocalOperationHopeAdmission.IsWeiyangPartyRun(w.Run))
            return new(w.Roster,w.Run,w.Loaded,w.Rejoin,Weiyang:w);
        if(owner.Get<LocalBlackPurgatoryWorldState>()?.Cohorts.GetValueOrDefault(generation) is
            {Phase:LocalBlackPurgatoryPhase.Running,RewardsClaimed:false,PendingRewards.Count:0} b
            &&blackCatalog?.Get(b.Mode) is {} black&&black.SourceHash==b.ModeSourceHash
            &&black.Mazes.Any(m=>m.SourceHash==b.Layout.Maze.SourceHash)
            &&_clock.GetElapsedTime(b.StartedAtTimestamp,_clock.GetTimestamp()).TotalSeconds<black.Rules.PlayTimeSeconds)
            return new(b.Roster,b.Run,b.Loaded,b.Rejoin,Black:b);
        if(owner.Get<LocalExileWorldState>()?.Challenges.GetValueOrDefault(generation) is
            {Phase:LocalExilePhase.Running,Admitted:true,RewardsClaimed:false,PendingRewards.Count:0,Run.Definition:{} d} e
            &&exileCatalog?.Get(e.Mode) is {} mode&&mode.SourceHash==e.SourceHash&&mode.GetDungeon(d.Id) is {} dungeon
            &&_clock.GetElapsedTime(e.StartedAtTimestamp,_clock.GetTimestamp()).TotalSeconds<mode.Rules.PlayTimeSeconds
            &&_clock.GetElapsedTime(e.DungeonStartedAtTimestamp,_clock.GetTimestamp()).TotalSeconds<dungeon.TimeLimitSeconds)
            return new(e.Roster,e.Run,e.Loaded,e.Rejoin,Exile:e);
        return null;
    }

    public bool RejoinExpired(LocalPartyDungeonCohort cohort)=>cohort.Rejoin is {} pause&&_clock.GetUtcNow()>=pause.ExpiresAt;
    public bool WaitingForSpecialMember(Guid generation)=>ReadSpecial(world.Owner.Snapshot,generation)?.Pause is not null;
    public bool CanOfferSpecial(LocalPartyRoster roster,LocalPartyRejoinState resume)
        =>ReadSpecial(world.Owner.Snapshot,roster.Generation) is {Pause:{} pause} room&&SameRoster(roster,room.Roster)
            &&resume.Matches(pause.Personal)&&pause.ExpiresAt>_clock.GetUtcNow();

    public async Task<LocalPartyChange?> SuspendSpecialAsync(GameSession departed,int channel,LocalPartyRejoinState resume,
        DateTimeOffset expiresAt,CancellationToken token)
    {
        var snapshot=departed.Snapshot;
        if(!resume.Special||world.ForDisconnectedSession(departed,channel) is not {Members.Length:>=2} original
            ||original.Members.FirstOrDefault(m=>m.Identity.Session==departed) is not {} missing
            ||snapshot.Get<LocalAccountSnapshot>() is not {Selected:{} character} account
            ||snapshot.Get<LocalDungeonState>() is not {} personal||!personal.Current(account)||!resume.Matches(personal)
            ||snapshot.Get<LocalDungeonActorSpace>() is not {} space||space.Owner!=account.OwnerGuid)return null;
        var reservations=new List<SessionReservation>();
        try
        {
            var peers=original.Members.Remove(missing);
            foreach(var session in peers.Select(m=>m.Identity.Session).Append(world.Owner).OrderBy(s=>s.Id))
            {
                if(!session.Snapshot.Active)return null;
                reservations.Add(await session.ReserveAsync(token));
            }
            var owner=reservations.Single(r=>r.Session==world.Owner);
            var topology=owner.Snapshot.Get<LocalPartyWorldState>();
            if(topology is null||ReadSpecial(owner.Snapshot,original.Generation) is not {Pause:null} room
                ||!SameRoster(original,room.Roster)||!room.SameRoom(personal)||character.Gameplay.Progression.Hp==0
                ||!room.Loaded.SetEquals(original.Members.Select(m=>m.Identity.Session.Id))
                ||expiresAt<=_clock.GetUtcNow()||!PeersMatch(room,peers,reservations))return null;
            var change=world.RemoveDungeonMember(topology,departed.Id);
            if(change.Publication?.Parties.GetValueOrDefault(original.Id) is not {} remaining
                ||remaining.Generation!=original.Generation||!peers.SequenceEqual(remaining.Members))return null;
            var pause=new LocalSpecialPartyPause(personal,account.Account,character.Created,missing.Slot,channel,missing.Identity.SelectionGeneration,
                space.NextActor,original.Members.Select(m=>m.Identity.Character).ToImmutableArray(),expiresAt);
            var publication=new LocalPartyDungeonPublication([change.Publication,room.Change(owner.Snapshot,remaining,pause)]);
            var effects=reservations.Select(r=>new CommandEffect("SpecialPartyDisconnected",r==owner?publication:null)).ToArray();
            return SessionCoordination.TryCommit(reservations,effects,()=>true,token) is null?null:change with {Roster=remaining};
        }
        catch(OperationCanceledException) when(!token.IsCancellationRequested&&original.Members.Any(m=>m.Identity.Session!=departed&&!m.Identity.Session.Snapshot.Active))
        {return null;}
        finally {foreach(var reservation in reservations)await reservation.DisposeAsync();}
    }

    private static bool PeersMatch(SpecialRoom room,ImmutableArray<LocalPartyMember> peers,List<SessionReservation> reservations)
    {
        foreach(var member in peers)
        {
            var snapshot=reservations.Single(r=>r.Session==member.Identity.Session).Snapshot;
            if(!member.Identity.IsCurrent(false)||snapshot.Get<LocalAccountSnapshot>() is not {Selected.Gameplay.Progression.Hp:>0} account
                ||snapshot.Get<LocalDungeonState>() is not {} run||!run.Current(account)||!room.SameRoom(run))return false;
        }
        return true;
    }

    public async Task<LocalPartyDungeonResult> RejoinSpecialAsync(LocalPartyIdentity player,ushort partyId,Guid generation,
        byte slot,LocalPartyRejoinState resume,CancellationToken token)
    {
        if(ReadSpecial(world.Owner.Snapshot,generation) is not {Pause:{} pause} observed||!resume.Matches(pause.Personal))
            return Rejected(null,"The original special challenge is unavailable");
        var reservations=new List<SessionReservation>();
        try
        {
            foreach(var session in observed.Roster.Members.Select(m=>m.Identity.Session).Append(player.Session).Append(world.Owner).Distinct().OrderBy(s=>s.Id))
            {
                if(!session.Snapshot.Active)return Rejected(observed.Roster,"A participant disconnected");
                reservations.Add(await session.ReserveAsync(token));
            }
            var owner=reservations.Single(r=>r.Session==world.Owner);
            var topology=owner.Snapshot.Get<LocalPartyWorldState>();
            var snapshot=reservations.Single(r=>r.Session==player.Session).Snapshot;
            if(topology is null||ReadSpecial(owner.Snapshot,generation) is not {} room||!ReferenceEquals(room.Pause,pause)
                ||!SameRoster(room.Roster,topology.Parties.GetValueOrDefault(partyId))||!room.SameRoom(pause.Personal)
                ||!PeersMatch(room,room.Roster.Members,reservations)||room.Roster.Members.Any(m=>!PeerReady(m.Identity))
                ||!player.IsCurrent()||!PeerReady(player)||player.Channel!=pause.Channel||player.Character!=pause.Personal.CharacterId
                ||player.Account!=pause.Account||player.Epoch<=pause.Personal.Epoch||slot!=pause.Slot
                ||snapshot.Get<LocalAccountSnapshot>() is not {Selected:{} character} account
                ||character.Created!=pause.Created||character.Gameplay.Progression.Hp==0||pause.ExpiresAt<=_clock.GetUtcNow())
                return Rejected(observed.Roster,"The original slot, room or selected character changed");
            var change=world.AddDungeonMember(topology,player,partyId,generation,slot);
            if(!change.Accepted||change.Publication is null||change.Roster is not {} restored
                ||!restored.Members.Select(m=>m.Identity.Character).SequenceEqual(pause.Members)
                ||!restored.Members.Any(m=>m.Identity==player&&m.Slot==slot))
                return Rejected(room.Roster,"The original special roster could not be restored");
            var leader=room.Roster.Members.Single(m=>m.Identity.Session.Id==room.Roster.Leader);
            if(room.Weiyang is not null&&!SameEntrance(new(leader,reservations.Single(r=>r.Session==leader.Identity.Session)),
                    new(restored.Members.Single(m=>m.Identity==player),reservations.Single(r=>r.Session==player.Session)),character,true))
                return Rejected(room.Roster,"Return to the original Weiyang entrance");
            await entryStore.ValidateLocalCharacterAsync(account,token);
            var assets=await assetsStore.ReadAssetsAsync(account,token);
            var run=pause.Personal with {Owner=account.OwnerGuid,Epoch=account.Epoch,
                ReceiptOwner=pause.Personal.FactOwner,ReceiptEpoch=pause.Personal.FactEpoch};
            if(!run.Current(account)||!assets.Current(account))return Rejected(room.Roster,"Invalid special participant");
            var update=room.Change(owner.Snapshot,restored,null);
            if(room.Weiyang is not null)LocalWeiyangEntryRules.RequireCommitted(account,assets,run);
            else if(room.Black is not null)LocalBlackPurgatoryEntryRules.Require(account,assets,run);
            else
            {
                var state=((LocalExileWorldState)update).Challenges[generation];
                LocalExileEntryRules.Require(account,assets,state,exileCatalog!.Get(state.Mode)!,player);
            }
            // Reject a missing kill receipt before restoring the roster or publishing any ground items.
            if(run.DeadActors.Count>0)
            {
                var actors=run.DeadActors.ToHashSet();
                foreach(var roomSource in LocalDungeonStoryLayers.CombatRooms(run.Definition!))
                {
                    int first=LocalDungeonNavigation.ActorBase(run with {Room=roomSource});
                    for(int index=0;index<roomSource.Monsters.Length;index++)
                    {
                        ushort actor=checked((ushort)(first+index));
                        if(actors.Remove(actor))LocalDungeonCombatRules.ReadCommittedDeath(account,assets,run,roomSource,actor);
                    }
                }
                if(actors.Count!=0)return Rejected(restored,"Unknown actor in the original special room");
            }
            var currentSpace=snapshot.Get<LocalDungeonActorSpace>();
            var outcome=new LocalDungeonOutcome(LocalDungeonStatus.EntryResumed,account,run,true)
                {Assets=assets,ActorSpace=new(account.OwnerGuid,Math.Max(pause.NextActor,currentSpace?.NextActor??402))};
            var publication=new LocalPartyDungeonPublication([change.Publication,update]);
            var effects=reservations.Select(r=>new CommandEffect("SpecialPartyRejoined",r==owner?publication:r.Session==player.Session?outcome:null)).ToArray();
            if(pause.ExpiresAt<=_clock.GetUtcNow()||ReadSpecial(owner.Snapshot,generation) is null
                ||SessionCoordination.TryCommit(reservations,effects,()=>true,token) is null)
                return Rejected(room.Roster,"The special challenge expired or changed");
            return new(true,"MemberRejoined",null,restored,[new(player,outcome)]){PartyChange=change};
        }
        catch(InvalidDataException error){return Rejected(observed.Roster,error.Message);}
        catch(OperationCanceledException) when(!token.IsCancellationRequested&&observed.Roster.Members.Any(m=>!m.Identity.Session.Snapshot.Active))
        {return Rejected(observed.Roster,"A participant disconnected during rejoin");}
        finally {foreach(var reservation in reservations)await reservation.DisposeAsync();}
    }
}
