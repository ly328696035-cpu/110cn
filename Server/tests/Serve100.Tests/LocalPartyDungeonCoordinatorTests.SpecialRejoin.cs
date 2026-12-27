using Serve100.Game;

namespace Serve100.Tests;

internal static partial class LocalPartyDungeonCoordinatorTests
{
    internal static async Task<Player> SpecialRejoin(LocalPartyWorld world,MemoryStore store,LocalPartyDungeonCoordinator coordinator,
        List<Player> members,int index,Func<Task> waiting)
    {
        var old=members[index];var id=old.Identity;var roster=world.For(id)!;
        var previous=old.Session.Snapshot.Get<LocalDungeonState>()!;
        var slot=roster.Members.Single(m=>m.Identity==id).Slot;
        var ticket=LocalPartyRejoinState.Capture(old.Account,previous)!;
        Check.True(ticket is {Special:true});
        Check.True(LocalPartyRejoinState.Capture(old.Account,previous with {DungeonCleared=true}) is null);
        Check.True(LocalPartyRejoinState.Capture(old.Account,previous with {Phase=LocalDungeonPhase.Loading}) is null);
        var entry=store.Accounts[id.Account];var channel=old.Session.Snapshot.Get<LocalChannelState>()!;
        await old.Session.DisposeAsync();
        var change=await coordinator.SuspendSpecialAsync(old.Session,id.Channel,ticket,DateTimeOffset.UtcNow.AddMinutes(3),default);
        Check.True(change?.Roster is not null,"Special disconnect did not preserve the original challenge");
        await world.CloseAsync(old.Session,default);
        var remaining=change!.Roster!;
        Check.True(coordinator.CanOfferSpecial(remaining,ticket));
        Check.Equal(roster.Members.Length-1,remaining.Members.Length);
        await waiting();
        var session=new GameSession(16,new Publisher());
        var replacement=new Player(session,id.Channel);
        members[index]=replacement;
        var account=entry.Account with {OwnerGuid=session.Id,Epoch=id.Epoch+1};
        var assets=entry.Assets with {Owner=session.Id,Epoch=account.Epoch};
        store.Accounts[id.Account]=new(account,assets);
        await replacement.Publish(account,assets,channel with {SelectionGeneration=channel.SelectionGeneration+1});
        Task<LocalPartyDungeonResult> Try(byte target)=>coordinator.RejoinSpecialAsync(replacement.Identity,roster.Id,roster.Generation,target,ticket,default);
        Check.True(!(await Try((byte)(slot+1))).Accepted,"A different seat inherited a paid admission");
        store.Accounts[id.Account]=new(account,assets with {Receipts=assets.Receipts.Clear()});
        Check.True(!(await Try(slot)).Accepted,"An unproven admission was restored");
        Check.True(world.For(replacement.Identity) is null&&coordinator.CanOfferSpecial(remaining,ticket));
        store.Accounts[id.Account]=new(account,assets);
        var resumed=await Try(slot);
        Check.True(resumed.Accepted,resumed.Reason??"Special rejoin failed");
        Check.Equal(remaining.Leader,resumed.Roster!.Leader);
        Check.Equal(slot,resumed.Roster.Members.Single(m=>m.Identity==replacement.Identity).Slot);
        Check.True(!(await Try(slot)).Accepted);
        var restored=session.Snapshot.Get<LocalDungeonState>()!;
        Check.Equal(previous.RunId,restored.RunId);Check.Equal(previous.FactOwner,restored.FactOwner);
        Check.Equal(previous.FactEpoch,restored.FactEpoch);Check.True(restored.Current(account));
        Check.Equal(entry.Assets.Revision,session.Snapshot.Get<LocalAssetsSnapshot>()!.Revision);
        Check.Equal(entry.Account.Selected!.Gameplay.Progression.Fatigue,replacement.Account.Selected!.Gameplay.Progression.Fatigue);
        Check.True(restored.Progress.SameFacts(previous.Progress));
        return replacement;
    }
}
