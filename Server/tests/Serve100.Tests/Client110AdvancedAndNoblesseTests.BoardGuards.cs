using System.Buffers.Binary;
using System.Collections.Immutable;
using Serve100.Game;
using Serve100.Host;
using Serve100.Protocol;

namespace Serve100.Tests;

public static partial class Client110AdvancedAndNoblesseTests
{
    internal sealed class BoardProbe : IAsyncDisposable
    {
        private const string Account = "cloud:9626";
        private readonly GameSession session;
        private Harness routes = null!;
        private readonly BoardStore store = new();

        private BoardProbe()
        {
            session = new GameSession(64, new BoardDeliveryExecutor(this));
        }

        public static async Task<BoardProbe> Open()
        {
            var b = new BoardProbe();
            var hero = WithFame(MakeTestCharacter(110, 141, 2), 35000);
            var alt = WithFame(MakeTestCharacter(110, 141, 2, 1002, "Other"), 35000) with { StorageSlot = 1 };
            await b.session.SubmitAsync(new SeedStateCommand(
                new LocalAccountSnapshot(Account, b.session.Id, 1, LocalEntryPhase.TownReady, [hero, alt], hero),
                new LocalAssetsSnapshot(b.session.Id, 1, 1001, 1, []),
                new LocalChannelState(LocalChannelKind.SpecialLobby, Ready: true,
                    Position: new LocalTownPoint(141, 2, 25, 218, 0)) { SpecialChannelId = 80 }));
            b.Restart();
            return b;
        }

        public void Restart()
        {
            var frames = new List<WirePacket>();
            var ctx = new RouteContext(session, (bytes, _) =>
            {
                frames.Add(PacketCodec.Decode(bytes, TransportKind.Game, PacketDirection.ServerToClient));
                return ValueTask.CompletedTask;
            }, (_, _) => ValueTask.CompletedTask) { Client110Bridge = true, ChannelId = 80 };
            var exit = new DelegateHandler(async (_, context) =>
            {
                await context.Session.SubmitAsync(new SeedStateCommand(LocalDungeonState.Empty));
                return new RouteResult("InnerOk", "ok");
            });
            var handlers = Client110NoblesseCodeModule.Routes(
                [new(new(TransportKind.Game, PacketDirection.ClientToServer, 1, 42), exit),
                 new(new(TransportKind.Game, PacketDirection.ClientToServer, 1, 72), exit),
                 new(new(TransportKind.Game, PacketDirection.ClientToServer, 1, 35),
                     new DelegateHandler((_, _) => ValueTask.FromResult(new RouteResult("InnerOk", "town"))))],
                () => DateTimeOffset.FromUnixTimeSeconds(Now), itemTemplates: Templates, advancedStore: store);
            routes = new Harness(session, ctx, handlers.ToDictionary(p => p.Key, p => p.Value), frames);
        }

        public Task<Client110NoblessePersistedState> Read() => store.ReadNoblesseAsync(Account, default);

        public async Task Send(ushort op, byte[] payload, bool accepted = true)
        {
            routes.Outbound.Clear();
            var result = await routes.SendAsync(op, payload);
            var reply = routes.Outbound.Single(p => p.Class == 1 && p.Opcode == op);
            Check.True(reply.Body[0] == (accepted ? 1 : 0),
                $"C{op} expected accepted={accepted}, got {result.Outcome} ({result.Detail})");
        }

        public static byte[] Team(ushort op, int second, int index = 0)
        {
            var w = new PacketWriter(65).Raw(Garbage13(2));
            if (op == 1992)
                w.I32(index);
            return w.U32(1).U32(10).I32(1001).U32(1).U32(11).I32(second)
                .U32(0).U32(0).I32(-1).U32(0).U32(0).I32(-1).Bytes();
        }

        public async Task Save(Client110NoblessePersistedState state)
        {
            await store.MutateNoblesseAsync(Account, _ => state, default);
            Restart();
        }

        public static Client110NoblessePersistedState Victory() => new()
        {
            ActiveCharacterId = 1001,
            Difficulty = 2,
            RunCounter = 5,
            RoomState = 4,
            LastRunSucceeded = true,
            UsedEnhancedTicket = true,
            RewardSlots = [new(1001, 2), new(1002, 1)],
            LootItems = [new(100051162, 1, []), new(100051163, 1, [])]
        };

        public static byte[] Args(params int[] values)
        {
            var w = new PacketWriter(13 + 4 * values.Length).Raw(Garbage13(6));
            foreach (var v in values)
                w.I32(v);
            return w.Bytes();
        }

        public int NoticeInt(ushort op, int offset = 0)
        {
            var bytes = routes.Outbound.Last(p => p.Class == 0 && p.Opcode == op).Body;
            return BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(offset, 4));
        }

        public bool FailRead { set => store.FailRead = value; }
        public bool FailNextWrite { set => store.FailNextWrite = value; }
        public bool Active => session.Snapshot.Active;
        public void CheckNoNotices() => Check.True(routes.Outbound.All(p => p.Class != 0),
            "A rejected board edit must not publish an update or teleport the player");
        public bool LoseWriteReply { set => store.LoseWriteReply = value; }
        public Task ReplaceSaved(Client110NoblessePersistedState state)
            => store.MutateNoblesseAsync(Account, _ => state, default);

        public sealed class BoardStore : IClient110AdvancedDungeonStore
        {
            private readonly InMemoryClient110AdvancedDungeonStore inner = new();
            public bool FailRead;
            public bool LoseWriteReply;
            public bool FailNextWrite;

            public Func<Task>? BeforeRead;
            public async Task<Client110NoblessePersistedState> ReadNoblesseAsync(string account, CancellationToken token)
            {
                if (FailRead) throw new IOException("Temporary board read failure");
                if (BeforeRead is { } change)
                {
                    BeforeRead = null;
                    await change();
                }
                return await inner.ReadNoblesseAsync(account, token);
            }

            public async Task<Client110NoblessePersistedState> MutateNoblesseAsync(string account,
                Func<Client110NoblessePersistedState, Client110NoblessePersistedState> mutate, CancellationToken token)
            {
                if (FailNextWrite)
                {
                    FailNextWrite = false;
                    throw new IOException("Failed to persist the board");
                }
                var saved = await inner.MutateNoblesseAsync(account, mutate, token);
                if (LoseWriteReply)
                {
                    LoseWriteReply = false;
                    throw new IOException("Response lost after board write");
                }
                return saved;
            }

            public Task<Client110AdvancedDungeonWeeklyState> ReadWeeklyAsync(string account, CancellationToken token)
                => inner.ReadWeeklyAsync(account, token);
            public string? WeeklyFault;
            public string? WeeklyFaultAccount;
            public Task EnterUnknownForestAsync(Client110ForestAdmission admission, CancellationToken token)
            {
                if (WeeklyFault == "before")
                {
                    WeeklyFault = null;
                    throw new IOException("Weekly write refused");
                }
                return inner.EnterUnknownForestAsync(admission, token);
            }

            private string? TakeWeeklyFault(string account)
            {
                if (WeeklyFaultAccount is not null && WeeklyFaultAccount != account) return null;
                var fault = WeeklyFault;
                WeeklyFault = fault == "second-write" ? "before" : null;
                if (fault == "before") throw new IOException("Weekly write refused");
                return fault;
            }

            public async Task<ImmutableArray<Client110AdvancedDungeonWeeklyState>> CommitPartyClearsAsync(
                ImmutableArray<LocalAccountSnapshot> members,
                Func<LocalAccountSnapshot, Client110AdvancedDungeonWeeklyState, Client110AdvancedDungeonWeeklyState> apply,
                CancellationToken token)
            {
                bool replyLost = false;
                var saved = await inner.CommitPartyClearsAsync(members, (account, previous) =>
                {
                    replyLost |= TakeWeeklyFault(account.Account) == "after";
                    return apply(account, previous);
                }, token);
                if (replyLost) throw new IOException("Weekly reply lost");
                return saved;
            }

            public async Task<Client110AdvancedDungeonWeeklyState> MutateWeeklyAsync(string account,
                Func<Client110AdvancedDungeonWeeklyState, Client110AdvancedDungeonWeeklyState> mutate, CancellationToken token)
            {
                var fault = TakeWeeklyFault(account);
                var saved = await inner.MutateWeeklyAsync(account, mutate, token);
                if (fault == "after") throw new IOException("Weekly reply lost");
                return saved;
            }
            public Task<Client110ElvenmerePersistedState> ReadElvenmereAsync(string account, CancellationToken token)
                => inner.ReadElvenmereAsync(account, token);
            public Task<Client110ElvenmerePersistedState> MutateElvenmereAsync(string account,
                Func<Client110ElvenmerePersistedState, Client110ElvenmerePersistedState> mutate, CancellationToken token)
                => inner.MutateElvenmereAsync(account, mutate, token);
            public Task<LocalAssetsSnapshot?> ReadAccountCharacterAssetsAsync(string account, ushort id, CancellationToken token)
                => inner.ReadAccountCharacterAssetsAsync(account, id, token);
            public ValueTask<IPreparedLocalAssetsWrite> PrepareSoloEntryAsync(ILocalAssetsStore assetsStore,
                LocalAccountSnapshot account, LocalAssetsSnapshot before, LocalCharacter character, LocalAssetsSnapshot next,
                Client110AdvancedAdmission admission, LocalChannelTownScene? scene, CancellationToken token)
                => inner.PrepareSoloEntryAsync(assetsStore, account, before, character, next, admission, scene, token);
            public Client110NoblesseDistribution? Prepared;
            public bool StopBeforeCommit;
            public ValueTask<IPreparedLocalAssetsWrite> PrepareNoblesseRewardsAsync(LocalAccountSnapshot account,
                LocalAssetsSnapshot assets, Client110NoblesseDistribution distribution, CancellationToken token)
            {
                Prepared = distribution;
                if (StopBeforeCommit) throw new InvalidDataException("Simulated pre-commit failure");
                return inner.PrepareNoblesseRewardsAsync(account, assets, distribution, token);
            }
            public IReadOnlyList<(string DeliveryKey, LocalSystemMailDraft Draft)> ReadDeliveredMails(string account, ushort id)
                => inner.ReadDeliveredMails(account, id);
        }

        public async Task EnterCombat(bool cleared = false)
        {
            await session.SubmitAsync(new SeedStateCommand(new LocalDungeonState(session.Id, 1, 1001,
                LocalDungeonPhase.Ready, 325, [400001979u])
            {
                Definition = new LocalDungeonDefinition(400001979u, 1, 0, 0, 0, new LocalDungeonRoom(0, 0, 1, [])),
                DungeonCleared = cleared
            }));
        }

        public async Task ReturnOrMove(ushort opcode)
        {
            routes.Outbound.Clear();
            await routes.SendAsync(opcode, []);
        }

        public async Task Reselect()
        {
            var channel = session.Snapshot.Get<LocalChannelState>()!;
            await session.SubmitAsync(new SeedStateCommand(channel with { SelectionGeneration = channel.SelectionGeneration + 1 }));
        }

        public async Task StandOnEvent()
        {
            await Send(1996, []);
            var board = await Read();
            var eventCell = board.Areas[2] with { EventType = 4, EventId = 4, HiddenFlag = 1 };
            await Save(board with { CurrentAreaIndex = 2, Areas = board.Areas.SetItem(2, eventCell) });
        }

        public async Task Expand(int index)
        {
            routes.Outbound.Clear();
            await routes.SendAsync(2005, Args(index, 0, 500000, 700000));
            Check.True(routes.Outbound.Count == 0, "C2005 has no response");
        }

        public static byte[] Divide(int main = 0, int alt = -1)
            => Args(main, -1, -1, alt, -1, -1, -1, -1, -1, -1, -1, -1);

        public int AltMailCount => session.Snapshot.Get<LocalAccountSnapshot>()!.Characters
            .Single(c => c.Id == 1002).Gameplay.Mailbox.Mails.Length;
        public int MainMailCount => session.Snapshot.Get<LocalAccountSnapshot>()!.Selected!.Gameplay.Mailbox.Mails.Length;
        public uint? PreparedAt => store.Prepared?.Created;
        public async Task<Client110AdvancedDungeonUsageEntry> Usage()
            => Client110AdvancedDungeonWeeklyRules.ReadUsage(await store.ReadWeeklyAsync(Account, default),
                Client110AdvancedDungeonWeeklyRules.CurrentWeek(DateTimeOffset.FromUnixTimeSeconds(Now)),
                1001, Client110AdvancedDungeonWeeklyRules.NoblesseBoardFinalDungeonId);
        public async Task<byte> RewardUsage() => (await Usage()).RewardUsed;

        public ILocalItemTemplates Templates { get; set; } = new FakeNoblesseItemTemplates();

        public void ChangeSelectionDuringRead() => store.BeforeRead = async () =>
        {
            var channel = session.Snapshot.Get<LocalChannelState>()!;
            await session.SubmitAsync(new SeedStateCommand(channel with { SelectionGeneration = channel.SelectionGeneration + 1 }));
        };

        private sealed class BoardDeliveryExecutor(BoardProbe b) : ICommandExecutor
        {
            private readonly Audit20261205Executor inner = new([]);

            public ValueTask<CommandEffect> ExecuteAsync(SessionCommand command, CommandContext context, CancellationToken token)
            {
                if (command is LocalEndgameAdmissionCommand)
                {
                    if (Interlocked.Increment(ref b.admissions) == 1 && b.pauseAdmission)
                        return PauseThenAdmit(command, context, token);
                }
                return inner.ExecuteAsync(command, context, token);
            }

            private async ValueTask<CommandEffect> PauseThenAdmit(SessionCommand command, CommandContext context, CancellationToken token)
            {
                b.pendingAdmission.TrySetResult();
                await b.releaseAdmission.Task.WaitAsync(token);
                return await inner.ExecuteAsync(command, context, token);
            }
        }

        public int Now { get; set; } = 1800000000;
        public Client110NoblessePersistedState LegacyBound() => Victory() with
        {
            PendingAssignments = [0, -1, -1, 1, -1, -1, -1, -1, -1, -1, -1, -1],
            PendingDeliveryTime = Now
        };

        public async Task PartialDistribution()
        {
            // Recreate an old save where the secondary batch went out before the main mailbox failed.
            await Save(LegacyBound());
            store.StopBeforeCommit = true;
            await Send(2004, Divide(0, 1), false);
            store.StopBeforeCommit = false;
            Check.Equal(0, AltMailCount);
            Check.Equal(0, MainMailCount);
            var draft = store.Prepared!.Mails.Single(m => m.Recipient == 1002).Draft;
            var account = session.Snapshot.Get<LocalAccountSnapshot>()!;
            var alt = account.Characters.Single(c => c.Id == 1002);
            var mail = LocalMailboxRules.Deliver(alt.Id, alt.Gameplay.Mailbox, "noblesse110:1001:run:5:seq:1:to:1002:batch:0",
                draft, checked((uint)Now), allowSupportedNew: true).Next;
            var restored = alt with { Gameplay = (alt.Gameplay with { Mailbox = mail }).MaterializePendingAssets(Guid.NewGuid) };
            await session.SubmitAsync(new SeedStateCommand(account with { Characters = account.Characters.Replace(alt, restored) }));
            Check.Equal(1, AltMailCount);
            Check.True((await Read()).LastRunSucceeded, "Retryable distribution must retain victory");
        }

        public async Task RecoverAllDelivered(bool previousWeek, bool counted)
        {
            await PartialDistribution();
            var account = session.Snapshot.Get<LocalAccountSnapshot>()!;
            var actor = account.Selected!;
            var draft = store.Prepared!.Mails.Single(m => m.Recipient == actor.Id).Draft;
            var delivered = LocalMailboxRules.Deliver(actor.Id, actor.Gameplay.Mailbox,
                "noblesse110:1001:run:5:seq:1:to:1001:batch:0", draft, checked((uint)Now), allowSupportedNew: true).Next;
            var restored = actor with { Gameplay = (actor.Gameplay with { Mailbox = delivered }).MaterializePendingAssets(Guid.NewGuid) };
            await session.SubmitAsync(new SeedStateCommand(account with
                { Characters = account.Characters.Replace(actor, restored), Selected = restored }));
            if (previousWeek) Now += 7 * 86400;
            long week = Client110AdvancedDungeonWeeklyRules.CurrentWeek(DateTimeOffset.FromUnixTimeSeconds(Now));
            const uint id = Client110AdvancedDungeonWeeklyRules.NoblesseBoardFinalDungeonId;
            var history = await store.MutateWeeklyAsync(Account, state =>
            {
                state = Client110AdvancedDungeonWeeklyRules.RecordEntry(state, week, actor.Id,
                    Client110AdvancedDungeonWeeklyRules.WhiteCloudValleyDungeonId);
                if (previousWeek) return state;
                state = Client110AdvancedDungeonWeeklyRules.RecordEntry(state, week, actor.Id, id);
                if (!counted) return state;
                state = Client110AdvancedDungeonWeeklyRules.RecordClearReward(state, week, actor.Id, id);
                return Client110AdvancedDungeonWeeklyRules.RecordEntry(state, week, actor.Id, id);
            }, default);
            Restart();
            await Send(2004, Divide(0, 1));
            Check.Equal(1, MainMailCount);
            Check.Equal(1, AltMailCount);
            Check.Equal(1, (await Read()).RewardDeliverySequence);
            var actual = await store.ReadWeeklyAsync(Account, default);
            if (counted || previousWeek) Check.True(ReferenceEquals(history, actual));
            Check.Equal((byte)(previousWeek ? 0 : 1), await RewardUsage());
        }

        public async Task ReselectAfterFailedVictory(bool consumed, bool replaced)
        {
            await Send(1996, []);
            var before = await Read();
            await session.SubmitAsync(new SeedStateCommand(new LocalDungeonState(session.Id, 1, 1001,
                LocalDungeonPhase.Ready, 325, [400001978u])
            {
                Definition = new LocalDungeonDefinition(400001978u, 1, 0, 0, 0, new LocalDungeonRoom(0, 0, 1, [])),
                DungeonCleared = true
            }));
            store.FailNextWrite = true;
            await routes.SendAsync(42, []);
            Check.True(!store.FailNextWrite && ReferenceEquals(before, await Read()));
            if (consumed)
                await ReplaceSaved(before with { BoardInitialized = false, RoomState = 4, RewardDeliverySequence = 1 });
            if (replaced)
                await ReplaceSaved(before with { RewardRunId = Guid.NewGuid(), RunCounter = before.RunCounter + 1 });
            var authoritative = await Read();
            await Reselect();
            await Send(2004, Divide(), !replaced);
            if (consumed || replaced)
            {
                Check.Equal(0, MainMailCount);
                Check.True(ReferenceEquals(authoritative, await Read()));
            }
            else
            {
                Check.Equal(1, MainMailCount);
                Check.Equal(1, (await Read()).RewardDeliverySequence);
                Check.Equal((byte)1, await RewardUsage());
            }
        }

        private readonly TaskCompletionSource pendingAdmission = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource releaseAdmission = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private bool pauseAdmission;
        private int admissions;

        public async Task RepeatStart(bool overlap)
        {
            pauseAdmission = overlap;
            var first = routes.SendAsync(1996, []).AsTask();
            Task<RouteResult> second;
            try
            {
                if (overlap)
                    await pendingAdmission.Task.WaitAsync(TimeSpan.FromSeconds(10));
                else
                    await first;
                second = routes.SendAsync(1996, []).AsTask();
            }
            finally
            {
                releaseAdmission.TrySetResult();
            }
            var outcomes = await Task.WhenAll(first, second);
            Check.Equal(1, admissions);
            Check.Equal(1, outcomes.Count(o => o.Outcome == "Client110NoblesseStarted"));
            Check.Equal(1, (await Read()).RunCounter);
        }

        public ValueTask DisposeAsync() => session.DisposeAsync();
    }

    private static async Task NoblesseFailedWipe()
    {
        await using var b = await BoardProbe.Open();
        await b.Send(1996, []);
        await b.Send(2001, BoardProbe.Args(0, 0, 850000, 400000));
        var before = await b.Read();
        b.FailNextWrite = true;
        var wipe = BoardProbe.Args(0, 0, 0, 0);
        await b.Send(2001, wipe, false);
        b.CheckNoNotices();
        Check.True(ReferenceEquals(before, await b.Read()));
        await b.Send(1997, []);
        Check.Equal(1, b.NoticeInt(2185));
        Check.Equal(850000, b.NoticeInt(2187, 12));
        await b.Send(2001, wipe);
        b.Restart();
        await b.Send(1997, []);
        Check.Equal(2, b.NoticeInt(2185));
        Check.Equal(0, b.NoticeInt(2187, 12));
    }

    private static async Task NoblesseFailedMovie(byte phase)
    {
        await using var b = await BoardProbe.Open();
        await b.Send(1996, []);
        var source = phase == 2 ? BoardProbe.Victory() : await b.Read();
        await b.Save(source with { RoomState = phase, BoardInitialized = true });
        var before = await b.Read();
        b.FailNextWrite = true;
        await b.Send(2003, [], false);
        b.CheckNoNotices();
        Check.True(ReferenceEquals(before, await b.Read()));
        await b.Send(1997, []);
        Check.Equal((int)phase, b.NoticeInt(2185));
        await b.Send(2003, []);
        b.Restart();
        await b.Send(1997, []);
        Check.Equal(phase == 2 ? 4 : 1, b.NoticeInt(2185));
        Check.Equal(before.LootItems.Length, (await b.Read()).LootItems.Length);
    }

    private static async Task NoblesseFailedExit(bool wipe, bool reselect)
    {
        await using var b = await BoardProbe.Open();
        await b.Send(1996, []);
        await b.Send(1998, BoardProbe.Args(1));
        if (wipe)
        {
            // Load the member snapshot from a combat update before the exit.
            var board = await b.Read();
            await b.Save(board with { Members = board.Members.SetItem(0, board.Members[0] with { CurHp = 0, MaxHp = 1 }) });
            await b.Send(1997, []);
        }
        var before = await b.Read();
        await b.EnterCombat(cleared: !wipe);
        b.FailNextWrite = true;
        await b.ReturnOrMove(wipe ? (ushort)72 : (ushort)42);
        Check.True(ReferenceEquals(before, await b.Read()));
        b.CheckNoNotices();
        if (reselect)
        {
            await b.Reselect();
            await b.Send(1997, []);
        }
        else
        {
            await b.ReturnOrMove(35);
            Check.Equal(wipe ? 2 : 1, b.NoticeInt(2185));
            await b.ReturnOrMove(35);
            b.CheckNoNotices();
        }
        var saved = await b.Read();
        Check.Equal(before.RewardRunId, saved.RewardRunId);
        Check.Equal(wipe ? 0 : 1, saved.LootItems.Length);
        Check.Equal(wipe ? 0 : 1, (int)saved.Areas[1].IsCleared);
        Check.Equal((byte)1, (await b.Usage()).EntryUsed);
        b.Restart();
        await b.Send(1997, []);
        Check.Equal(wipe ? 2 : 1, b.NoticeInt(2185));
    }

    private static async Task NoblesseSupersededExit()
    {
        await using var b = await BoardProbe.Open();
        await b.Send(1996, []);
        await b.EnterCombat(cleared: true);
        var newer = BoardProbe.Victory() with { ActiveCharacterId = 1002 };
        await b.ReplaceSaved(newer);
        await b.ReturnOrMove(42);
        b.CheckNoNotices();
        await b.ReturnOrMove(35);
        b.CheckNoNotices();
        await b.Send(1997, [], false);
        Check.True(ReferenceEquals(newer, await b.Read()));
    }

    private static async Task NoblesseTownRefreshAfterEdit()
    {
        await using var b = await BoardProbe.Open();
        await b.Send(1992, BoardProbe.Team(1992, 1002));
        await b.Send(1996, []);
        await b.Send(1998, BoardProbe.Args(1));
        await b.EnterCombat(cleared: true);
        await b.ReturnOrMove(42);
        await b.Send(1999, BoardProbe.Args(1));
        await b.ReturnOrMove(35);
        Check.Equal(1, b.NoticeInt(2185));
        await b.ReturnOrMove(35);
        b.CheckNoNotices();
    }

    private static async Task NoblesseFailedBoardEdit(ushort edit)
    {
        await using var b = await BoardProbe.Open();
        if (edit == 2000)
            await b.StandOnEvent();
        else
        {
            await b.Send(1992, BoardProbe.Team(1992, 1002));
            await b.Send(1996, []);
        }
        var original = await b.Read();
        var body = BoardProbe.Args(edit == 2000 ? 0 : 1);
        b.FailNextWrite = true;
        await b.Send(edit, body, false);
        b.CheckNoNotices();
        Check.True(ReferenceEquals(original, await b.Read()));
        await b.Send(edit, body);
        b.Restart();
        await b.Send(1997, []);
        var saved = await b.Read();
        Check.Equal(original.RewardRunId, saved.RewardRunId);
        Check.Equal((byte)1, (await b.Usage()).EntryUsed);
        if (edit == 1998) Check.Equal(1u, saved.CurrentAreaIndex);
        if (edit == 1999) Check.Equal(1, saved.ActiveMemberIndex);
        if (edit == 2000)
        {
            Check.Equal(1, b.NoticeInt(2187, 96));
            await b.Send(2000, body, false);
        }
    }

    private static async Task NoblesseFailedTeamSave(bool refresh)
    {
        await using var b = await BoardProbe.Open();
        if (refresh)
        {
            await b.Send(1992, BoardProbe.Team(1992, 1002, 3));
            await b.Send(1993, BoardProbe.Team(1993, 1002));
        }
        var original = await b.Read();
        b.FailNextWrite = true;
        if (refresh)
            await b.Send(1993, BoardProbe.Team(1993, -1), false);
        else
            await b.Send(1992, BoardProbe.Team(1992, 1002, 7), false);
        b.CheckNoNotices();
        Check.True(ReferenceEquals(original, await b.Read()));
        Check.Equal((byte)0, (await b.Usage()).EntryUsed);

        // Start in the very same room. A rejected edit must not become the paid roster.
        await b.Send(1996, []);
        var board = await b.Read();
        Check.Equal(refresh ? 3 : 0, board.SelectedTeamIndex);
        Check.Equal(1001, board.Members[0].CharacNo);
        Check.Equal(refresh ? 1002 : -1, board.Members[1].CharacNo);
        Check.Equal((byte)1, (await b.Usage()).EntryUsed);
        b.Restart();
        await b.Send(1997, []);
        Check.Equal(board.RewardRunId, (await b.Read()).RewardRunId);
    }

    private static async Task NoblesseStaleTeamSave()
    {
        await using var b = await BoardProbe.Open();
        await b.Send(1992, BoardProbe.Team(1992, 1002));
        var victory = BoardProbe.Victory() with { ActiveCharacterId = 1002 };
        await b.ReplaceSaved(victory);
        await b.Send(1992, BoardProbe.Team(1992, 1002, 7), false);
        b.CheckNoNotices();
        await b.Send(1996, [], false);
        Check.True(ReferenceEquals(victory, await b.Read()));
        Check.Equal((byte)0, (await b.Usage()).EntryUsed);
    }

    private static async Task NoblesseFailedRoomSave()
    {
        foreach (ushort edit in new ushort[] { 1994, 1995 })
        {
            await using var b = await BoardProbe.Open();
            await b.Send(1994, BoardProbe.Args(1));
            b.FailNextWrite = true;
            await b.Send(edit, BoardProbe.Args(2), false);
            b.CheckNoNotices();
            Check.Equal(1, (await b.Read()).Difficulty);
            await b.Send(1996, []);
            Check.Equal(1, (await b.Read()).Difficulty);
            Check.Equal((byte)1, (await b.Usage()).EntryUsed);
        }
    }

    private static async Task NoblesseUncertainRoomSave()
    {
        await using var b = await BoardProbe.Open();
        b.LoseWriteReply = true;
        await Check.ThrowsAsync<IOException>(() => b.Send(1992, BoardProbe.Team(1992, 1002, 3)));
        Check.False(b.Active);
        b.CheckNoNotices();
        var committed = await b.Read();
        Check.Equal(3, committed.SelectedTeamIndex);
        Check.Equal(1002, committed.Teams[3].MemberCharacNos[1]);
        Check.Equal((byte)0, (await b.Usage()).EntryUsed);
    }

    private static async Task NoblesseFailedAbandon()
    {
        await using var b = await BoardProbe.Open();
        await b.Send(1996, []);
        await b.Send(1998, BoardProbe.Args(1));
        var original = await b.Read();
        b.FailNextWrite = true;
        await b.Send(2002, [], false);
        b.CheckNoNotices();
        Check.True(ReferenceEquals(original, await b.Read()));
        await b.Send(1997, []);
        Check.Equal(1, b.NoticeInt(2186));
        b.Restart();
        await b.Send(1997, []);
        Check.Equal(1, b.NoticeInt(2186));
        Check.Equal(original.RewardRunId, (await b.Read()).RewardRunId);
        await b.Send(2002, []);
        Check.True(!(await b.Read()).BoardInitialized);
        Check.Equal(new Client110AdvancedDungeonUsageEntry(1, 0), await b.Usage());
    }

    private static async Task NoblesseTeamPreset(bool duplicate)
    {
        await using var b = await BoardProbe.Open();
        await b.Send(1992, BoardProbe.Team(1992, duplicate ? 1001 : 1002, 3), !duplicate);
        var saved = await b.Read();
        Check.Equal(duplicate ? 0 : 3, saved.SelectedTeamIndex);
        if (!duplicate)
            Check.Equal(1002, saved.Teams[3].MemberCharacNos[1]);
    }

    private static async Task NoblesseTeamRefresh(bool duplicate)
    {
        await using var b = await BoardProbe.Open();
        await b.Send(1992, BoardProbe.Team(1992, 1002));
        await b.Send(1993, BoardProbe.Team(1993, duplicate ? 1001 : 1002), !duplicate);
        var saved = await b.Read();
        Check.Equal(1002, saved.Teams[0].MemberCharacNos[1]);
        if (!duplicate)
            Check.Equal(1002, saved.Members[1].CharacNo);
    }

    private static async Task NoblesseTeamDuringRun(bool running)
    {
        await using var b = await BoardProbe.Open();
        await b.Send(1992, BoardProbe.Team(1992, 1002));
        if (running)
            await b.Send(1996, []);
        await b.Send(1992, BoardProbe.Team(1992, 1002, 7), !running);
        var saved = await b.Read();
        Check.Equal(running ? 0 : 7, saved.SelectedTeamIndex);
        Check.Equal(running, saved.BoardInitialized);
    }

    private static async Task NoblesseStartWithRewards(bool pending)
    {
        await using var b = await BoardProbe.Open();
        if (pending)
            await b.Save(BoardProbe.Victory());
        await b.Send(1996, [], !pending);
        var next = await b.Read();
        Check.Equal(pending ? 5 : 1, next.RunCounter);
        Check.Equal(pending ? 2 : 0, next.LootItems.Length);
        Check.Equal(!pending, next.BoardInitialized);
    }

    private static async Task NoblesseRewardDifficulty(bool pending)
    {
        await using var b = await BoardProbe.Open();
        if (pending)
            await b.Save(BoardProbe.Victory());
        else
            await b.Send(1994, BoardProbe.Args(2));
        await b.Send(1995, BoardProbe.Args(1), !pending);
        if (pending)
            await b.Send(1997, []);
        Check.Equal(pending ? 2 : 1, b.NoticeInt(2185, 4));
    }

    private static async Task NoblesseFailedRead(bool unreadable)
    {
        await using var b = await BoardProbe.Open();
        if (unreadable)
            await b.Save(BoardProbe.Victory());
        b.FailRead = unreadable;
        await b.Send(1994, BoardProbe.Args(1), !unreadable);
        b.FailRead = false;
        if (unreadable)
        {
            await b.Send(1997, []);
            Check.Equal(2, (await b.Read()).LootItems.Length);
        }
        else
            Check.Equal(1, b.NoticeInt(2185, 4));
    }

    private static async Task NoblesseSavedOwner(bool other)
    {
        await using var b = await BoardProbe.Open();
        var saved = BoardProbe.Victory() with { ActiveCharacterId = other ? 1002u : 1001u };
        await b.Save(saved);
        await b.Send(1993, BoardProbe.Team(1993, 1002), !other);
        Check.Equal(saved.ActiveCharacterId, (await b.Read()).ActiveCharacterId);
        Check.Equal(2, (await b.Read()).LootItems.Length);
    }

    private static async Task NoblesseCreatedDifficulty(bool hard)
    {
        await using var b = await BoardProbe.Open();
        int difficulty = hard ? 2 : 0;
        await b.Send(1994, BoardProbe.Args(difficulty));
        b.Restart();
        await b.Send(1996, []);
        var saved = await b.Read();
        Check.Equal(difficulty, saved.Difficulty);
        Check.Equal(1001, saved.Members[0].CharacNo);
    }

    private static async Task NoblesseStaleWriter(bool stale)
    {
        await using var b = await BoardProbe.Open();
        await b.Send(1992, BoardProbe.Team(1992, 1002));
        if (stale)
            await b.ReplaceSaved(BoardProbe.Victory() with { ActiveCharacterId = 1002 });
        await b.Send(1995, BoardProbe.Args(1), !stale);
        if (stale)
        {
            Check.Equal(1002u, (await b.Read()).ActiveCharacterId);
            Check.Equal(2, (await b.Read()).LootItems.Length);
        }
        else
            Check.Equal(1, b.NoticeInt(2185, 4));
    }

    private static async Task NoblesseChangedDifficulty(bool adventure)
    {
        await using var b = await BoardProbe.Open();
        await b.Send(1994, BoardProbe.Args(2));
        int difficulty = adventure ? 1 : 0;
        await b.Send(1995, BoardProbe.Args(difficulty));
        b.Restart();
        await b.Send(1996, []);
        Check.Equal(difficulty, (await b.Read()).Difficulty);
    }

    private static async Task NoblesseAbandonVictory(bool pending)
    {
        await using var b = await BoardProbe.Open();
        if (pending)
            await b.Save(BoardProbe.Victory());
        else
            await b.Send(1996, []);
        await b.Send(2002, [], !pending);
        var saved = await b.Read();
        Check.Equal(pending, saved.LastRunSucceeded);
        Check.Equal(pending ? 2 : 0, saved.LootItems.Length);
        Check.True(!saved.BoardInitialized, "No board should be active in the waiting area");
    }

    private static async Task NoblesseRejoinInDungeon(bool live)
    {
        await using var b = await BoardProbe.Open();
        await b.Send(1996, []);
        await b.Send(1998, BoardProbe.Args(1));
        if (live)
            await b.EnterCombat();
        b.Restart();
        await b.Send(1997, [], !live);
        if (!live)
            Check.Equal(1, b.NoticeInt(2186));
        Check.Equal(1u, (await b.Read()).CurrentAreaIndex);
    }

    private static async Task NoblesseSearchMember(bool empty)
    {
        await using var b = await BoardProbe.Open();
        await b.Send(1992, BoardProbe.Team(1992, 1002));
        await b.Send(1996, []);
        await b.Send(1999, BoardProbe.Args(empty ? 2 : 1), !empty);
        await b.Send(1998, BoardProbe.Args(1));
        Check.Equal(empty ? 0 : 1, (await b.Read()).ActiveMemberIndex);
    }

    private static async Task NoblesseRejectedBehavior(bool switchOnFailure)
    {
        await using var b = await BoardProbe.Open();
        await b.Send(1992, BoardProbe.Team(1992, 1002));
        await b.Send(1996, []);
        await b.Send(1998, BoardProbe.Args(1));
        await b.Send(1999, BoardProbe.Args(1));
        await b.Send(2000, BoardProbe.Args(switchOnFailure ? 0 : 1), false);
        await b.Send(1993, BoardProbe.Team(1993, 1002));
        Check.Equal(1, (await b.Read()).ActiveMemberIndex);
    }

    private static async Task NoblesseEventRestart(bool restart)
    {
        await using var b = await BoardProbe.Open();
        await b.StandOnEvent();
        await b.Send(2000, BoardProbe.Args(0));
        if (restart)
            b.Restart();
        await b.Send(1997, []);
        Check.Equal(1, b.NoticeInt(2187, 96));
        await b.Send(2000, BoardProbe.Args(0), false);
    }

    private static async Task NoblesseLateHp(bool defeated)
    {
        await using var b = await BoardProbe.Open();
        await b.Send(1996, []);
        if (defeated)
            await b.Send(2001, BoardProbe.Args(0, 0, 0, 0));
        await b.Send(2001, BoardProbe.Args(0, 0, 850000, 400000));
        await b.Send(1997, []);
        Check.Equal(defeated ? 0 : 850000, b.NoticeInt(2187, 12));
        Check.Equal(defeated ? 2 : 1, b.NoticeInt(2185));
    }

    private static async Task NoblesseWipeRestart(bool wipe)
    {
        await using var b = await BoardProbe.Open();
        await b.Send(1996, []);
        await b.Send(2001, BoardProbe.Args(0, 0, wipe ? 0 : 1000000, 500000));
        b.Restart();
        await b.Send(1997, []);
        Check.Equal(wipe ? 2 : 1, b.NoticeInt(2185));
        Check.Equal(wipe ? 0 : 1000000, b.NoticeInt(2187, 12));
    }

    private static async Task NoblessePartsRestart(bool restart)
    {
        await using var b = await BoardProbe.Open();
        await b.Send(1996, []);
        await b.Expand(8);
        await b.Send(1998, BoardProbe.Args(1));
        if (restart)
            b.Restart();
        await b.Send(1997, []);
        const int area = 8 + 8 * 40;
        Check.Equal(0, b.NoticeInt(2186, area + 28));
        Check.Equal(500000, b.NoticeInt(2186, area + 32));
        Check.Equal(700000, b.NoticeInt(2186, area + 36));
    }

    private static async Task NoblesseMovieRestart(bool settled)
    {
        await using var b = await BoardProbe.Open();
        if (settled)
            await b.Save(BoardProbe.Victory() with { RoomState = 2, BoardInitialized = true });
        else
            await b.Send(1996, []);
        await b.Send(2003, []);
        b.Restart();
        await b.Send(1997, []);
        Check.Equal(settled ? 4 : 1, b.NoticeInt(2185));
        Check.Equal(settled ? 2 : 0, (await b.Read()).LootItems.Length);
    }

    private static async Task NoblessePrematureDivision(bool premature)
    {
        await using var b = await BoardProbe.Open();
        var saved = BoardProbe.Victory();
        if (premature)
            saved = saved with { BoardInitialized = true, LastRunSucceeded = false, RoomState = 1, RewardSlots = [] };
        await b.Save(saved);
        await b.Send(2004, BoardProbe.Divide(), !premature);
        var next = await b.Read();
        Check.Equal(premature, next.BoardInitialized);
        Check.Equal(premature ? 0 : 1, next.RewardDeliverySequence);
        Check.Equal(premature ? 0 : 1, b.MainMailCount);
    }

    private static async Task NoblesseDivisionFallback(bool invalid)
    {
        await using var b = await BoardProbe.Open();
        await b.Save(BoardProbe.Victory());
        await b.Send(2004, BoardProbe.Divide(invalid ? 9 : -1), !invalid);
        Check.Equal(invalid ? 2 : 0, (await b.Read()).LootItems.Length);
        Check.Equal(invalid ? 0 : 1, b.MainMailCount);
    }

    private static async Task NoblesseMissingEquipment(bool missing)
    {
        await using var b = await BoardProbe.Open();
        var state = BoardProbe.Victory();
        if (missing)
            state = state with { LootItems = state.LootItems.SetItem(1, new(19, 1, [])) };
        await b.Save(state);
        await b.Send(2004, BoardProbe.Divide(0, 1), !missing);
        Check.Equal(missing ? 0 : 1, b.MainMailCount);
        Check.Equal(missing ? 0 : 1, b.AltMailCount);
        Check.Equal(missing, (await b.Read()).LastRunSucceeded);
    }

    private sealed class MissingNoblesseMaterial : ILocalItemTemplates
    {
        private readonly FakeNoblesseItemTemplates inner = new();
        public LocalItemTemplate? Get(uint id)
            => id == Client110NoblesseCodeModule.DarkEyeBatteryItemId ? null : inner.Get(id);
    }

    private static async Task NoblesseMissingMaterials(bool missing)
    {
        await using var b = await BoardProbe.Open();
        if (missing)
            b.Templates = new MissingNoblesseMaterial();
        await b.Save(BoardProbe.Victory());
        await b.Send(2004, BoardProbe.Divide(0, 1), !missing);
        Check.Equal(missing ? 0 : 1, b.MainMailCount);
        Check.Equal(missing ? 0 : 1, b.AltMailCount);
        Check.Equal(missing ? 2 : 0, (await b.Read()).LootItems.Length);
    }

    private static async Task NoblesseMissingRecipient(bool missing)
    {
        await using var b = await BoardProbe.Open();
        var state = BoardProbe.Victory();
        if (missing)
            state = state with { RewardSlots = [new(1001, 2), new(1234, 1)] };
        await b.Save(state);
        await b.Send(2004, BoardProbe.Divide(0, 1), !missing);
        Check.Equal(missing ? 0 : 1, b.MainMailCount);
        Check.Equal(missing ? 0 : 1, b.AltMailCount);
        Check.Equal(missing, (await b.Read()).LastRunSucceeded);
    }

    private static async Task NoblesseDeliverySelection(bool stale)
    {
        await using var b = await BoardProbe.Open();
        await b.Save(BoardProbe.Victory());
        if (stale) b.ChangeSelectionDuringRead();
        await b.Send(2004, BoardProbe.Divide(), !stale);
        Check.Equal(stale ? 0 : 1, b.MainMailCount);
        Check.Equal(stale, (await b.Read()).LastRunSucceeded);
    }

    private static async Task NoblesseRetryLater(bool later)
    {
        await using var b = await BoardProbe.Open();
        await b.PartialDistribution();
        if (later)
            b.Now += 7 * 86400 + 31;
        b.Restart();
        await b.Send(2004, BoardProbe.Divide(0, 1));
        Check.Equal((byte)1, await b.RewardUsage());
        Check.Equal((uint)1800000000, b.PreparedAt!.Value);
        Check.Equal(1, b.AltMailCount);
        Check.Equal(1, b.MainMailCount);
        Check.Equal(1, (await b.Read()).RewardDeliverySequence);
    }

    private static async Task NoblesseLostPlanReply(bool lost)
    {
        await using var b = await BoardProbe.Open();
        await b.Save(BoardProbe.Victory());
        if (lost)
        {
            b.LoseWriteReply = true;
            await Check.ThrowsAsync<IOException>(() => b.ReplaceSaved(b.LegacyBound()));
            Check.Equal(0, b.MainMailCount);
            Check.Equal(0, b.AltMailCount);
            b.Now += 31;
        }
        await b.Send(2004, BoardProbe.Divide(0, 1));
        Check.Equal((uint)1800000000, b.PreparedAt!.Value);
        Check.Equal(1, b.MainMailCount);
        Check.Equal(1, b.AltMailCount);
        Check.Equal(1, (await b.Read()).RewardDeliverySequence);
    }

    private static async Task NoblesseRetryPlan(bool changed)
    {
        await using var b = await BoardProbe.Open();
        await b.PartialDistribution();
        b.Restart();
        if (changed)
        {
            await b.Send(2004, BoardProbe.Divide(1, 0), false);
            Check.Equal(0, b.MainMailCount);
            Check.True((await b.Read()).LastRunSucceeded, "Rejected plan must preserve the pending victory");
        }
        await b.Send(2004, BoardProbe.Divide(0, 1));
        Check.Equal(1, b.MainMailCount);
        Check.Equal(1, b.AltMailCount);
    }

    private static async Task NoblesseCompleteReceipts()
    {
        foreach (var (previousWeek, counted) in new[] { (false, true), (true, true), (false, false) })
        {
            await using var b = await BoardProbe.Open();
            await b.RecoverAllDelivered(previousWeek, counted);
        }
    }

    private static async Task NoblesseUnsavedVictory()
    {
        foreach (var (consumed, replaced) in new[] { (false, false), (true, false), (false, true) })
        {
            await using var b = await BoardProbe.Open();
            await b.ReselectAfterFailedVictory(consumed, replaced);
        }
    }

    private static async Task NoblesseOverlappingStart(bool overlap)
    {
        await using var b = await BoardProbe.Open();
        await b.RepeatStart(overlap);
    }
}
