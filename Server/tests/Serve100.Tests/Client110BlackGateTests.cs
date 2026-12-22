using System.Buffers.Binary;
using System.Collections.Immutable;
using System.Text.Json;
using System.Text.RegularExpressions;
using Serve100.Game;
using Serve100.Host;
using Serve100.Infrastructure.Resources;
using Serve100.Protocol;

namespace Serve100.Tests;

internal static class Client110BlackGateTests
{
    public static IEnumerable<(string, Func<Task>)> FullCases()
    {
        if (Environment.GetEnvironmentVariable("DNF110_PVF_PATH") is not { Length: > 0 } pvf
            || Environment.GetEnvironmentVariable("DNF110_PROFILE_PATH") is not { Length: > 0 } profile)
            yield break;
        yield return ("110CN Black gate actual PVF separates channel 73 from 72 and requires level 100", () => ChannelResource(pvf, profile));
        yield return ("110CN Black gate N342 town and lobby honor current event or capsule without advancing story", () => Projection(pvf, profile));
    }

    private static Task ChannelResource(string pvf, string profile)
    {
        using var provider = new PvfResourceProvider(pvf, profile, budgetPolicy: ResourceBudgetPolicy.Client110);
        string text = provider.ReadText("etc/enterablespecialchannel.cos", provider.BudgetPolicy.MaxScriptBytes);
        var blocks = Regex.Matches(text, @"\[channel\](.*?)\[/channel\]", RegexOptions.Singleline)
            .Select(match => Regex.Replace(match.Groups[1].Value, @"\s+", " ").Trim()).ToArray();
        foreach (var (id, gate) in new (ushort, ushort)[] { (72, 12361), (73, 12392) })
        {
            var block = blocks.Single(b => b.StartsWith($"[type] {id} ", StringComparison.Ordinal));
            Check.True(block.Contains($"[quest index] {gate} [limit level] 100 ", StringComparison.Ordinal));
            var channel = LocalSpecialChannelRules.Find(id)!;
            Check.Equal(gate, channel.RequiredQuest);
            Check.Equal((byte)100, channel.MinimumLevel);
        }
        return Task.CompletedTask;
    }

    private sealed record Seed(params IModuleState[] States) : SessionCommand;
    private sealed record Loaded(ImmutableArray<IModuleState> StateChanges) : IModuleOutcome
    {
        public string Status => "Loaded";
    }
    private sealed class Executor : ICommandExecutor
    {
        public ValueTask<CommandEffect> ExecuteAsync(SessionCommand command, CommandContext context, CancellationToken token) =>
            ValueTask.FromResult(new CommandEffect("Load", new Loaded(((Seed)command).States.ToImmutableArray())));
    }

    private enum Role { Ordinary, Designated, Expired, Capsule }

    private static async Task Projection(string pvf, string profile)
    {
        using var provider = new PvfResourceProvider(pvf, profile, budgetPolicy: ResourceBudgetPolicy.Client110);
        var catalog = new LocalQuestCatalog(provider);
        catalog.Prepare();
        var quest = catalog.Get(12392)!;
        Check.True(quest is { Client110Verified: true, Grade: "epic", Kind: LocalQuestKind.ReachRange, MinimumLevel: 99 });
        await using var session = new GameSession(16, new Executor());
        var sent = new List<WirePacket>();
        var context = new RouteContext(session, (raw, _) =>
        {
            sent.Add(PacketCodec.Decode(raw, TransportKind.Game, PacketDirection.ServerToClient));
            return ValueTask.CompletedTask;
        }, (_, _) => ValueTask.CompletedTask) { Client110Bridge = true };
        var town = new LocalChannelState(LocalChannelKind.Town, true) { RelaxedClient110Admission = true };
        var lobby = new LocalChannelState(LocalChannelKind.SpecialLobby, true, new(85, 1, 450, 234, 5))
            { SpecialChannelId = 73, RelaxedClient110Admission = true, SelectionGeneration = 9 };
        var other = lobby with { SpecialChannelId = 72, Position = new(93, 1, 450, 234, 5) };

        async Task Verify(Role role, LocalChannelState channel, byte level, bool expected,
            bool unlock = true, ushort prerequisite = 0, bool active = false, bool completed = false)
        {
            var template = TownRouteCatalogTests.Character(level);
            var story = template.Gameplay.Quests;
            if (prerequisite != 0)
                story = story with { Cleared = story.Cleared.Add(prerequisite, 1) };
            if (active)
                story = story with { Active = story.Active.Add(12392, new(quest.Hash, [1], [])) };
            if (completed)
                story = story with { Cleared = story.Cleared.Add(12392, 1) };
            var actor = template with { Town = 39, Area = 0, Revision = 12,
                Gameplay = template.Gameplay with { Initialized = true, Quests = story } };
            var phase = channel.Kind == LocalChannelKind.Town ? LocalEntryPhase.TownReady : LocalEntryPhase.Selected;
            var account = new LocalAccountSnapshot(LocalAccountSnapshot.LocalAccount, session.Id, 3, phase, [actor], actor);
            var assets = new LocalAssetsSnapshot(session.Id, account.Epoch, actor.Id, actor.Revision, []);
            if (role == Role.Capsule)
            {
                var source = Guid.NewGuid();
                var receipt = new LocalRewardReceipt($"level100-capsule:{source:N}:10",
                    JsonSerializer.Serialize(new { Request = new LocalLevel100CapsuleCommand(65, 0, 0, 193, 1, 0, 7),
                        Source = source, Template = 490016725u, Hash = new string('D', 64), Target = (byte)100 }),
                    JsonSerializer.Serialize(new { Version = 1, Level = (byte)100, Experience = 123456789UL, Sp = 19, Tp = 11, Grow = 1 }), 10);
                assets = assets with { Receipts = assets.Receipts.Add(receipt.Key, receipt) };
            }
            var roster = new Client110AccelerationRoster(account.Account, session.Id,
                role == Role.Expired ? account.Epoch - 1 : account.Epoch, role is Role.Designated or Role.Expired ? [actor.Id] : []);
            await session.SubmitAsync(new Seed(account, assets, roster, channel));
            // A session may keep the previous immutable instance when the value is equal.
            var before = session.Snapshot;
            Check.True(assets == before.Get<LocalAssetsSnapshot>());
            Check.True(account == before.Get<LocalAccountSnapshot>());
            sent.Clear();
            await Client110QuestsCommerceModule.ProjectQuestsInternalAsync(context, 7, actor, catalog, assets, default,
                unlockSpecialChannelQuests: unlock);

            Check.True(sent[^3].Opcode == 561 && sent[^2].Opcode == 21 && sent[^1].Opcode == 342);
            var body = sent[^1].Body;
            int count = BinaryPrimitives.ReadInt32LittleEndian(body);
            Check.Equal(4 + count * 4, body.Length);
            var flags = Enumerable.Range(0, count).Select(i => BinaryPrimitives.ReadUInt32LittleEndian(body.AsSpan(4 + 4 * i))).ToArray();
            Check.True(flags.SequenceEqual(flags.Distinct().Order()));
            Check.True(flags.Contains(12392u) == expected,
                $"Lv{level} {role} {channel.Kind} ch{channel.SpecialChannelId} relaxed={channel.RelaxedClient110Admission} unlock={unlock} prerequisite={prerequisite} active={active} completed={completed}");
            Check.False(flags.Contains(12361u));
            Check.False(flags.Intersect(Client110QuestPackets.ProtectedSpecialChannelQuestIds.Where(id => id != 12392u)).Any());
            Check.True(ReferenceEquals(before.Get<LocalAccountSnapshot>(), session.Snapshot.Get<LocalAccountSnapshot>()));
            Check.True(ReferenceEquals(before.Get<LocalAssetsSnapshot>(), session.Snapshot.Get<LocalAssetsSnapshot>()));
            Check.True(ReferenceEquals(story, actor.Gameplay.Quests));
            Check.Equal(completed, actor.Gameplay.Quests.Cleared.ContainsKey(12392));
            Check.Equal(active, actor.Gameplay.Quests.Active.ContainsKey(12392));
            if (prerequisite != 0)
                Check.True(flags.Contains(prerequisite));
            if (active)
            {
                Check.Equal(1u, BinaryPrimitives.ReadUInt32LittleEndian(sent[^3].Body));
                Check.Equal((ushort)12392, BinaryPrimitives.ReadUInt16LittleEndian(sent[^3].Body.AsSpan(4)));
            }
            else if (prerequisite != 0)
            {
                Check.True(LocalQuestsRules.AcceptanceIssue(actor, quest, catalog) is null);
                var available = Client110QuestsCommerceModule.BuildAvailableQuestIds(actor, catalog, assets, account: account);
                Check.True(available.Contains((ushort)12392));
                Check.Bytes(Client110QuestPackets.AvailableQuests(actor.Level, available), sent[^2].Body);
            }
        }

        foreach (var channel in new[] { town, lobby })
        {
            foreach (var role in new[] { Role.Designated, Role.Capsule })
            {
                await Verify(role, channel, 100, true);
                await Verify(role, channel, 110, true);
                await Verify(role, channel, 110, false, unlock: false);
                await Verify(role, channel with { RelaxedClient110Admission = false }, 110, false);
                await Verify(role, other, 110, false);
            }
            await Verify(Role.Ordinary, channel, 110, false);
            await Verify(Role.Expired, channel, 110, false);
            await Verify(Role.Designated, channel, 99, false);
            await Verify(Role.Designated, channel, 100, false, prerequisite: 12391);
            await Verify(Role.Capsule, channel, 110, false, prerequisite: 12401);
            await Verify(Role.Designated, channel, 100, false, prerequisite: 12391, active: true);
            await Verify(Role.Ordinary, channel, 100, true, unlock: false, completed: true);
        }
        await Verify(Role.Designated, lobby with { Ready = false }, 100, false);
    }
}
