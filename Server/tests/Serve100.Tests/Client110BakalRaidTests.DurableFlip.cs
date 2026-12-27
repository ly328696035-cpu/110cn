using System.Collections.Immutable;
using System.Text.Json;
using Serve100.Game;
using Serve100.Host;
using Serve100.Protocol;
using Coordinator = Serve100.Host.Client110BakalRaidModule.Client110BakalRaidCoordinator;

namespace Serve100.Tests;

public static partial class Client110BakalRaidTests
{
    internal enum FlipFault { None, BeforeCommit, LostReply, LostReplyThenRestart }
    private enum FlipExit { Disconnect, Disband, Leave, Returning }

    // This store survives the coordinator and the session. The actual inventory,
    // overflow and quest changes are planned by the production commerce executor.
    internal sealed class FlipStore(FlipFault fault, bool ticketRefund = false) : InMemoryBakalMailStore, IClient110PendingMailStore
    {
        public List<ImmutableArray<Client110PendingMail>> Attempts { get; } = [];
        public Dictionary<string, Client110PendingMail> Pending { get; init; } = new(StringComparer.Ordinal);
        public int Deliveries { get; private set; }

        public Task AppendPendingMailAsync(IEnumerable<Client110PendingMail> rows, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            var batch = rows.Select(row => row.Freeze()).ToImmutableArray();
            Attempts.Add(batch);
            if (Attempts.Count == 1 && fault == FlipFault.BeforeCommit)
                throw new IOException("Injected failure before recording Bakal rewards");
            foreach (var row in batch)
            {
                if (Pending.TryGetValue(row.DeliveryKey, out var previous))
                    Check.Equal(previous.Fingerprint(), row.Fingerprint());
                else Pending.Add(row.DeliveryKey, row);
            }
            if (Attempts.Count == 1 && fault is FlipFault.LostReply or FlipFault.LostReplyThenRestart)
                throw new IOException("Injected loss of Bakal reward COMMIT reply");
            return Task.CompletedTask;
        }

        public Task<ImmutableArray<Client110PendingMail>> ReadPendingMailAsync(string account, ushort characterId,
            CancellationToken token) => Task.FromResult(Pending.Values
                .Where(row => row.Account == account && row.CharacterId == characterId).ToImmutableArray());

        public async ValueTask<IPreparedLocalAssetsWrite> PreparePendingMailAsync(LocalAccountSnapshot account,
            LocalAssetsSnapshot before, LocalCharacter character, LocalAssetsSnapshot next,
            LocalCommerceCommand command, LocalChannelTownScene? townScene, CancellationToken token)
        {
            if (command is not LocalSystemMailCommand { PendingMail: { } row } delivery ||
                (row.BakalClear is null) != ticketRefund || row.BakalClear != delivery.BakalClear || row.CharacterId != character.Id ||
                row.Account != account.Account || row.Fingerprint() != Pending[delivery.DeliveryKey].Fingerprint())
                throw new InvalidDataException("Unexpected Bakal pending delivery");
            return new FlipWrite(this, delivery.DeliveryKey,
                await PrepareGameplayChangeAsync(account, before, character, next, token));
        }

        private sealed class FlipWrite(FlipStore store, string key, IPreparedLocalAssetsWrite write) : IPreparedLocalAssetsWrite
        {
            public LocalAccountSnapshot ProposedAccount => write.ProposedAccount;
            public LocalAssetsSnapshot ProposedAssets => write.ProposedAssets;
            public void Dispose() => write.Dispose();
            public void Commit()
            {
                write.Commit();
                Check.True(store.Pending.Remove(key));
                store.Deliveries++;
            }
        }
    }

    private sealed class FlipTemplates : ILocalItemTemplates
    {
        public LocalItemTemplate Get(uint id)
            => new(id, LocalItemKind.Stackable, 121, 176, ushort.MaxValue, 1000, 0, 1, ushort.MaxValue, SampleHash);
    }

    private static async Task DurableFlip(FlipFault fault, FlipExit exit = FlipExit.Disconnect)
    {
        var store = new FlipStore(fault);
        var templates = new FlipTemplates();
        var clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        var options = new Client110BakalRaidOptions(StrictGates: false, ItemTemplates: templates, Clock: clock,
            EnableInvaderWaveTimer: false, EnableAuctionTimer: false, EventDrivenEndingEnabled: true,
            ReconnectHoldSeconds: exit == FlipExit.Disconnect ? 0u : 300u);
        var coordinator = new Coordinator(options, pendingMail: store);
        var announced = new List<(ushort Opcode, int Issued)>();
        void Observe(WirePacket frame)
        {
            if (frame.Class == 0 && frame.Opcode is 2308 or 588 or 587)
                announced.Add((frame.Opcode, store.Pending.Count));
        }

        async Task<BakalHarness> Login(Coordinator current, int channel, bool reconnect)
        {
            ICommandExecutor commerce = new LocalCommerceExecutor(store, new DummyCommerceCatalog(), templates, new SeedExecutor());
            var h = await CreateHarnessAsync(channel, Client110BakalRaidPackets.TownId,
                checked((byte)Client110BakalRaidPackets.MainBaseAreaId), options, current,
                innerFallback: (_, _) => ValueTask.FromResult(new RouteResult("Passthrough")),
                observeOutbound: Observe, executor: new SeedChainExecutor(new LocalMailboxPresentationExecutor(commerce)));
            var session = h.Context.Session;
            var account = reconnect ? store.Account : session.Snapshot.Get<LocalAccountSnapshot>()!;
            var hero = account.Selected!;
            if (!reconnect)
            {
                var quest = new LocalActiveQuest(SampleHash, [1], []) { RaidAcceptedAt = clock.GetUtcNow().AddMinutes(-1) };
                var gameplay = hero.Gameplay;
                hero = hero with { Gameplay = gameplay with
                {
                    Quests = gameplay.Quests with { Active = gameplay.Quests.Active.Add(21390, quest) }
                } };
            }
            account = account with { OwnerGuid = session.Id, Epoch = reconnect ? account.Epoch + 1 : account.Epoch,
                Phase = LocalEntryPhase.TownReady, Selected = hero, Characters = [hero] };
            var assets = reconnect ? await store.ReadAssetsAsync(account, default)
                : new LocalAssetsSnapshot(session.Id, account.Epoch, hero.Id, hero.Revision, []);
            store.Seed(account, assets);
            await session.SubmitAsync(new SeedStateCommand(account, assets));
            return h;
        }

        await using var player = await Login(coordinator, 83, reconnect: false);
        await player.SendAsync(656, BuildC656(8, "DurableFlip"), 1);
        await player.SendAsync(661, RosterOrder(0, 1001, 1), 2);
        await player.SendAsync(658, [], 3);
        var raid = GetLifecycleRaid(coordinator, player);
        var leader = raid.Members.Single();
        leader.ClearedDungeonCount = 1;
        var now = clock.GetUtcNow();
        void Held(ushort id, byte slot, uint clears, long delta)
        {
            var member = RosterMember(id, 2, slot);
            member.ClearedDungeonCount = clears;
            raid.DisconnectedSlots.Add((member.Account, id), new(member, now.ToUnixTimeSeconds() + delta));
        }
        if (exit is FlipExit.Leave or FlipExit.Returning)
        {
            var remaining = RosterMember(1002, 2, 0);
            remaining.ClearedDungeonCount = 2;
            raid.Members.Add(remaining);
        }
        else Held(1002, 0, 2, 300); // eligible disconnected member
        Held(1003, 1, 1, 300); // insufficient clears
        Held(1004, 2, 2, -1);  // hold expired
        player.ClearOutbound();
        ValueTask<bool> Clear() => coordinator.CommitDungeonClearAsync(player.Context,
            Client110BakalRaidModule.BakalFinalStrikeDungeonId, 4, default);

        if (fault != FlipFault.None)
        {
            Check.True(!await Clear());
            Check.Equal(0, announced.Count);
            Check.Equal(1, store.Attempts.Count);
            Check.Equal(fault == FlipFault.BeforeCommit ? 0 : 2, store.Pending.Count);
            clock.AdvanceSeconds(7);
        }
        if (fault != FlipFault.LostReplyThenRestart)
        {
            Check.True(await Clear());
            Check.True(announced.Any(entry => entry.Opcode == 588) && announced.All(entry => entry.Issued == 2));
            Check.Equal(fault == FlipFault.None ? 1 : 2, store.Attempts.Count);
            Check.Equal(2u, leader.ClearedDungeonCount);
            Check.True(store.Attempts[0].Select(row => row.Fingerprint())
                .SequenceEqual(store.Attempts[^1].Select(row => row.Fingerprint())));
            Check.True(Client110PendingMail.Ready(player.Context.Session.Snapshot, player.Context.Session.Id));
            // The generic legion path shares the database, but cannot authorize a Bakal flip.
            await Client110PendingMailDelivery.FlushAsync(store, player.Context, 5, default);
            await coordinator.FlushPersistedMailAsync(player.Context, 5, default);
            await player.SendAsync(Client110BakalRaidPackets.SelectRewardCardOpcode, [0, 0], 6);
        }
        Check.Equal(2, store.Pending.Count);
        Check.Equal(2, store.Attempts[0].Length);
        var grant = store.Pending.Values.Single(row => row.CharacterId == 1001);
        Check.True(grant.PreferDirectBag && grant.BakalClear is { RaidLeader: true } clear &&
            clear.CompletedAt == now && clear.DeliveryKey == grant.DeliveryKey);
        Check.True(store.Pending.Values.Single(row => row.CharacterId == 1002).BakalClear is { RaidLeader: false });
        Check.Equal(0, store.Deliveries);
        Check.True(store.Account.Selected!.Gameplay.Quests.Active[21390].Remaining is [1]);
        Check.True(!LocalItemRules.All(store.CurrentAssets).Any());

        if (exit != FlipExit.Disconnect)
        {
            var session = player.Context.Session;
            if (exit == FlipExit.Returning)
            {
                await session.SubmitAsync(new SeedStateCommand(
                    new LocalTownRecovery(session.Id, store.Account.Epoch, leader.CharacterId, Guid.NewGuid())));
                Check.True(!Client110PendingMail.Ready(session.Snapshot, session.Id));
            }
            var frames = await player.SendAsync(657, [0, 0], 7);
            Check.True(coordinator.TryGetRaidId(session.Id) is null);
            int camp = frames.FindIndex(frame => frame.Class == 0 && frame.Opcode == LocalEntryPackets.TownOpcode);
            Check.True(camp >= 0);
            if (exit != FlipExit.Disband)
                Check.True(raid.CardCompletion is not null && raid.Auction is null);
            if (exit == FlipExit.Returning)
            {
                Check.Equal(0, store.Deliveries);
                Check.True(frames.All(frame => frame.Class != 0 || frame.Opcode != 14));
                await session.SubmitAsync(new SeedStateCommand(LocalTownRecovery.Empty));
                frames = await player.SendAsync(120, [], 8);
            }
            else
                Check.True(frames.FindIndex(frame => frame.Class == 0 && frame.Opcode == 14) > camp,
                    "Leaving the completed raid should deliver the earned flip after the camp return");
            Check.Equal(1, store.Deliveries);
            Check.Equal(1, frames.Count(frame => frame.Class == 0 && frame.Opcode == 14));
            foreach (var replay in new[] { await player.SendAsync(657, [0, 0], 9), await player.SendAsync(120, [], 10) })
                Check.True(replay.All(frame => frame.Class != 0 || frame.Opcode != 14));
        }
        else if (fault == FlipFault.None)
        {
            await coordinator.ClosedAsync(player.Context.Session, [], default);
            await player.Context.Session.SubmitAsync(new SeedStateCommand(
                new LocalChannelState(LocalChannelKind.Town, Ready: true)));
            await coordinator.FlushPersistedMailAsync(player.Context with { ChannelId = 1 }, 7, default);
        }
        else
        {
            // The replacement coordinator has no raid, presentation or in-memory grants.
            var cold = new Coordinator(options, pendingMail: store);
            await using var returned = await Login(cold, 1, reconnect: true);
            var frames = await returned.SendAsync(120, [], 7);
            Check.True(frames.Any(frame => frame.Class == 0 && frame.Opcode == 14));
            var repeated = await returned.SendAsync(120, [], 8);
            Check.True(repeated.All(frame => frame.Class != 0 || frame.Opcode != 14));
        }
        Check.Equal(1, store.Deliveries);
        Check.Equal((ushort)1002, store.Pending.Values.Single().CharacterId);
        Check.Equal(197u, LocalItemRules.All(store.CurrentAssets).Single(item => item.Template.TemplateId == 10336284u).Count);
        var active = store.Account.Selected!.Gameplay.Quests.Active[21390];
        Check.True(active.Remaining is [0]);
        Check.Equal("direct-reward:" + grant.DeliveryKey, active.Receipts.Single());
        Check.Equal(JsonSerializer.Serialize(grant.BakalClear), store.CurrentAssets.Receipts[active.Receipts.Single()].Result);
    }
}
