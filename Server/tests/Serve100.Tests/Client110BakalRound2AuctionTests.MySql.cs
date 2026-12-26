using System.Collections.Immutable;
using System.Reflection;
using Serve100.Game;
using Serve100.Host;
using Serve100.Infrastructure.Storage;
using Serve100.Protocol;
using Coord = Serve100.Host.Client110BakalRaidModule.Client110BakalRaidCoordinator;

namespace Serve100.Tests;

public static partial class Client110BakalRound2AuctionTests
{
    public static IEnumerable<(string, Func<Task>)> MySqlCases()
    {
        yield return ("110CN Bakal MySQL rolled-back payment retries once and offline dividends survive cold login",
            () => DurableAuction(false));
        yield return ("110CN Bakal MySQL lost COMMIT reply recovers exact prize after restart and mailbox space returns",
            () => DurableAuction(true));
        yield return ("110CN pending MySQL delivers valid items after weekly expiry and cancels stale queued inventory updates", PendingNotification);
    }

    private static async Task PendingNotification()
    {
        await using var fixture = await QuestCinematicTests.Fixture.CreateMySql();
        var store = (IClient110PendingMailStore)fixture.AssetsStore;
        var commerce = new LocalCommerceExecutor(fixture.AssetsStore,
            new Client110BakalRaidTests.DummyCommerceCatalog(), new AuctionTemplates(), new SeedExecutor());
        await using var session = new GameSession(8, commerce);
        await fixture.Reconnect(session.Id);
        var account = fixture.Account;
        var id = account.Selected!.Id;
        var timed = LocalPlayerTradeTests.Stack with
        {
            TemplateId = 10332475, PvfGiftItem = true, WeeklyDeletionDay = (byte)DayOfWeek.Thursday
        };
        Check.True(LocalItemRules.ValidTemplate(timed));
        var expired = Client110LegionPreBakalModule.BuildDirectRewardGrant(timed, 1, DateTimeOffset.UtcNow.AddDays(-8));
        var grant = new Client110PendingMail(account.Account, id, $"ispins:1:0:{Guid.NewGuid():N}:{account.Account}:{id}",
            new("系统", "作战奖励", "通关奖励", 0, [expired, new(LocalPlayerTradeTests.Stack, 3, new(0, 0))]), true);
        Check.True(expired.Attributes.ExpiresAt < DateTimeOffset.UtcNow.ToUnixTimeSeconds(), "Weekly reward fixture must be expired");
        await store.AppendPendingMailAsync([grant], default);
        var durable = (await store.ReadPendingMailAsync(account.Account, id, default)).Single();
        Check.True(durable.Fingerprint() == grant.Fingerprint(), "Frozen weekly reward changed when persisted");
        await session.SubmitAsync(new Seed(account, fixture.Assets));
        bool queued = false;
        var context = new RouteContext(session, (_, _) => throw new InvalidOperationException("Unfenced inventory update"),
            (_, _) => ValueTask.CompletedTask)
        {
            Client110Bridge = true, AuthenticatedAccount = account.Account,
            SendCompletedAsync = async (raw, current, token) =>
            {
                var packet = PacketCodec.Decode(raw, TransportKind.Game, PacketDirection.ServerToClient);
                Check.True(packet.Opcode == 14 && current?.Invoke() == true);
                queued = true;
                var committed = session.Snapshot.Get<LocalAccountSnapshot>()!;
                await session.SubmitAsync(new Seed(committed with { Selected = null }), token);
                Check.True(current?.Invoke() == false);
            }
        };
        await Client110PendingMailDelivery.FlushAsync(store, context, 1, default);
        Check.True((await store.ReadPendingMailAsync(account.Account, id, default)).IsEmpty, "Reward did not commit");
        Check.True(queued, "Direct grant committed without a queued inventory update");
        await fixture.Reconnect(Guid.NewGuid());
        var proof = fixture.Assets.Receipts[$"direct-reward:{grant.DeliveryKey}"];
        using var receipt = System.Text.Json.JsonDocument.Parse(proof.Result);
        var expiredItem = receipt.RootElement.GetProperty("Expired").EnumerateArray().Single();
        Check.Equal(timed.TemplateId, expiredItem.GetProperty("TemplateId").GetUInt32());
        Check.True(fixture.Assets.Items.All(item => item.Template.TemplateId != timed.TemplateId));
        Check.Equal(1u, expiredItem.GetProperty("Count").GetUInt32());
        Check.Equal(expired.Attributes.ExpiresAt!.Value, expiredItem.GetProperty("Deadline").GetInt64());
        Check.Equal(3u, fixture.Assets.Items.Single(i => i.Template.TemplateId == LocalPlayerTradeTests.Stack.TemplateId).Count);
    }

    private sealed class AuctionTemplates : ILocalItemTemplates
    {
        public LocalItemTemplate? Get(uint template) => template == LocalPlayerTradeTests.Stack.TemplateId ? LocalPlayerTradeTests.Stack : null;
    }

    // Intercept only the commit boundary. Both the wallet and the complete list have
    // already been prepared by the real MySQL implementation at this point.
    private sealed class AuctionFault(ICommandExecutor inner, bool loseReply) : ICommandExecutor
    {
        public LocalGoldDebitCommand? First { get; private set; }
        public async ValueTask<CommandEffect> ExecuteAsync(SessionCommand command, CommandContext context, CancellationToken token)
        {
            var effect = await inner.ExecuteAsync(command, context, token);
            if (command is not LocalGoldDebitCommand debit || First is not null || effect.Prepared is not { } prepared)
                return effect;
            First = debit;
            return effect with { Prepared = new Boundary(prepared, loseReply, context.Snapshot.Get<LocalAccountSnapshot>()!) };
        }

        private sealed class Boundary(IPreparedCommandEffect inner, bool loseReply, LocalAccountSnapshot account) : IPreparedCommandEffect
        {
            public CommandEffect Success => inner.Success;
            public CommandEffect? Commit()
            {
                if (!loseReply)
                    return new("LocalCommerce", new LocalCommerceOutcome(LocalCommerceStatus.PersistenceFailure, account, null));
                Check.True(inner.Commit() is null);
                throw new IOException("lost Bakal COMMIT reply");
            }
            public void Dispose() => inner.Dispose();
        }
    }

    private static async Task DurableAuction(bool loseReply)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = deadline.Token;
        await using var database = await MySqlTestDatabase.CreateAsync(token);
        await using var lease = await MySqlLocalEntryTests.Activate(database);
        var store = new MySqlStateStore(lease, fastRuntimePath: true);
        var templates = new AuctionTemplates();
        const uint price = 300001, balance = 500000;
        const string buyer = "cloud:740", first = "cloud:741", second = "cloud:742";
        LocalCommerceExecutor Commerce() => new(store, new Client110BakalRaidTests.DummyCommerceCatalog(), templates, new SeedExecutor());
        var interceptor = new AuctionFault(Commerce(), loseReply);
        await using var bidder = new GameSession(16, interceptor);
        var payer = await Login(bidder.Id, buyer, "AuctionA", loseReply);
        var peer = await Login(Guid.NewGuid(), first, "AuctionB");
        var other = await Login(Guid.NewGuid(), second, "AuctionC");
        await bidder.SubmitAsync(new Seed(payer, await store.ReadAssetsAsync(payer, token)), token);
        RouteContext Context(GameSession session) => new(session, (_, _) => ValueTask.CompletedTask, (_, _) => ValueTask.CompletedTask)
        { AuthenticatedAccount = session.Snapshot.Get<LocalAccountSnapshot>()!.Account, ChannelId = 1, Client110Bridge = true };

        var coordinator = new Coord(new(EnableInvaderWaveTimer: false, EnableAuctionTimer: false),
            itemTemplates: templates, pendingMail: store);
        T Field<T>(string name) => (T)typeof(Coord).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(coordinator)!;
        static Coord.BakalMemberRecord Member(LocalAccountSnapshot owner, byte slot) =>
            new(owner.OwnerGuid, owner.Account, owner.Selected!.Id, owner.Selected.Name, "Player"u8.ToArray(), 0, 0, 110, 1, slot)
                { ClearedDungeonCount = 2 };
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var raid = new Coord.BakalRaidInstance(342, "Auction"u8.ToArray(), false, 0, 0, Member(payer, 0),
            Field<ImmutableArray<Client110BakalDungeonSpec>>("_dungeons"), now);
        raid.StartRaid(now, 3600);
        raid.Members[0].ClearedDungeonCount = 2;
        raid.DisconnectedSlots[(first, peer.Selected!.Id)] = new(Member(peer, 1), now + 120);
        raid.DisconnectedSlots[(second, other.Selected!.Id)] = new(Member(other, 2), now + 120);
        raid.Auction = new([new(LocalPlayerTradeTests.Stack.TemplateId, 3, 100000, false, 0)], [], now + 120);
        Field<Dictionary<uint, Coord.BakalRaidInstance>>("_raidsByWireId").Add(raid.WireRaidId, raid);
        Field<Dictionary<Guid, uint>>("_sessionToRaidId").Add(bidder.Id, raid.WireRaidId);
        var route = Context(bidder);
        var packet = new WirePacket(TransportKind.Game, PacketDirection.ClientToServer, 1, Client110BakalRaidPackets.BiddingBidOpcode,
            9, false, new PacketWriter().U8(1).U32(price).Bytes(), []);
        if (loseReply)
        {
            await Check.ThrowsAsync<IOException>(async () => await coordinator.HandleBidAsync(packet, route, token));
            Check.True(bidder.UncertainCommit is not null);
        }
        else
        {
            await coordinator.HandleBidAsync(packet, route, token);
            Check.True(interceptor.First is not null && !raid.Auction.Closed);
            var unchanged = await store.ReadAssetsAsync(payer, token);
            Check.Equal((long)balance, unchanged.Gold);
            Check.True(!unchanged.Receipts.ContainsKey($"gold-debit:{interceptor.First!.DeliveryKey}"));
            foreach (var owner in new[] { payer, peer, other }) Check.True((await Pending(owner)).IsEmpty);
            Check.True(await coordinator.SettleCurrentAuctionLotAsync(route, 0, token));
            Check.True(raid.Auction.Closed);
            Check.True(!coordinator.HasPendingRewards(route));
        }

        await database.Factory.ClearPoolAsync();
        store = new MySqlStateStore(lease);
        var debit = interceptor.First!;
        Check.Equal(loseReply ? 1 : 0, (await Pending(payer)).Length);
        foreach (var owner in new[] { peer, other })
            Check.Equal(price / 2, (await Pending(owner)).Single().Draft.Gold);
        Check.True((await store.ReadPendingMailAsync(first, payer.Selected!.Id, token)).IsEmpty);

        // New sessions and coordinator, with no raid, former queue, or item catalog.
        var cold = new Coord(pendingMail: store);
        var handler = Client110BakalRaidModule.WrapGameplayBridge(cold, new ReadyTown());
        foreach (var owner in new[] { peer, other, payer })
        {
            await using var fresh = new GameSession(16, Commerce());
            var account = await Login(fresh.Id, owner.Account);
            var wallet = await store.ReadAssetsAsync(account, token);
            Check.Equal((long)(owner == payer ? balance - price : balance), wallet.Gold);
            await fresh.SubmitAsync(new Seed(account, wallet), token);
            var context = Context(fresh);
            async Task Ready(ushort opcode) => await handler.HandleAsync(
                new(TransportKind.Game, PacketDirection.ClientToServer, 1, opcode, 1, false, [], []), context, token);
            if (owner != payer)
            {
                // Already standing in town: ordinary C35 movement cannot trigger another recovery.
                await Ready(35);
                Check.Equal(1, (await Pending(account)).Length);
            }
            await Ready(120);
            if (owner == payer)
            {
                var scope = new LocalCommerceOwnerScope(buyer, account.OwnerGuid, account.Epoch, account.Selected!.Id, 0);
                Check.True((await fresh.SubmitAsync(debit with { ExpectedScope = scope }, token)).Outcome
                    is LocalCommerceOutcome { Result: LocalCommerceStatus.GoldDebited, Apply: false });
                if (loseReply)
                {
                    Check.Equal(1, (await Pending(account)).Length);
                    var id = LocalMailboxRules.Project(account.Selected.Gameplay.Mailbox).Mails.First().MailId;
                    Check.True((await fresh.SubmitAsync(new LocalMailChangeCommand(3, [id], 0), token)).Outcome
                        is LocalCommerceOutcome { Result: LocalCommerceStatus.MailChanged });
                    await Ready(134);
                }
            }
            await Ready(120);
            Check.True((await Pending(account)).IsEmpty);
            var actual = await new MySqlStateStore(lease).ReadLocalEntryAsync(account.OwnerGuid, account.Epoch, token);
            var mail = actual.Selected!.Gameplay.Mailbox.Mails.Single(m => m.DeliveryKey.StartsWith("bakal-raid:", StringComparison.Ordinal));
            Check.Equal(debit.AuctionMail.Single(row => row.Account == owner.Account).DeliveryKey, mail.DeliveryKey);
            if (owner == payer)
            {
                var attachment = mail.Attachments.Single().Asset;
                Check.Equal(3u, attachment.Count);
                Check.Equal(LocalPlayerTradeTests.Stack.TemplateId, attachment.Template.TemplateId);
                Check.True(attachment.InstanceId != Guid.Empty);
                Check.Equal((long)(balance - price), (await store.ReadAssetsAsync(actual, token)).Gold);
            }
            else Check.True(mail.Gold == price / 2 && mail.Attachments.IsEmpty);
        }

        Task<ImmutableArray<Client110PendingMail>> Pending(LocalAccountSnapshot owner)
            => store.ReadPendingMailAsync(owner.Account, owner.Selected!.Id, token);

        async Task<LocalAccountSnapshot> Login(Guid sessionId, string identity, string? name = null, bool fill = false)
        {
            var account = MySqlLocalEntryTests.Commit(await store.PrepareLoginAsync(sessionId, identity, token));
            account = MySqlLocalEntryTests.Commit(await store.PrepareSaveAsync(account, account with { Phase = LocalEntryPhase.CharacterList }, false, token));
            if (name is not null)
                account = MySqlLocalEntryTests.Commit(await store.PrepareCreateAsync(account, name, new LocalEntryTests.SyntheticTemplates().Get(0)!, 1, token));
            account = MySqlLocalEntryTests.Commit(await store.PrepareSaveAsync(account,
                account with { Phase = LocalEntryPhase.TownReady, Selected = account.Characters.Single() }, false, token));
            if (name is null) return account;
            var assets = await store.ReadAssetsAsync(account, token);
            var mailbox = LocalMailboxState.Empty;
            if (fill)
                for (int i = 0; i < 100; i++)
                    mailbox = LocalMailboxRules.Deliver(account.Selected!.Id, mailbox, $"filler-{i}", new("Test", "Test", "Test", 0, []), 100).Next;
            var actor = account.Selected! with { Level = 110, Gameplay = account.Selected.Gameplay with { Initialized = true, Mailbox = mailbox } };
            var planned = LocalAssetsRules.PlanChange(account, assets, [], [], new(Gold: balance - assets.Gold));
            using var write = await store.PrepareGameplayChangeAsync(account, assets, actor, planned, token);
            write.Commit();
            return write.ProposedAccount;
        }
    }
}
