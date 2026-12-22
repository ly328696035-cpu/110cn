using Serve100.Game;
using Serve100.Host;
using Serve100.Infrastructure.Resources;
using Serve100.Protocol;

namespace Serve100.Tests;

internal static class Client110MissedAwakeningHostTests
{
    public static async Task RecoverOnHostSelection(string pvf, string profile)
    {
        using var provider = new PvfResourceProvider(pvf, profile, budgetPolicy: ResourceBudgetPolicy.Client110);
        var skills = new LocalSkillCatalog(provider);
        skills.Prepare([0]);
        byte rank = checked((byte)skills.Get(0, 88)!.Cap(56, 0x14));
        Check.True(rank > 1);
        var templates = new LocalPvfItemTemplates(provider);
        var catalog = Client110GrowthSupportCatalog.Load(provider, templates);
        var festival = Client110FestivalCatalog.LoadFromDirectory(Path.Combine(Path.GetDirectoryName(profile)!, "110CN"));
        Check.True(festival.GetActiveEventIds().Contains((ushort)851));

        await using var f = await QuestCinematicTests.Fixture.CreateMySql(job: 0);
        var actor = f.Account.Selected!;
        var original = actor.Gameplay with { Progression = actor.Gameplay.Progression with
            { GrowType = 4, FatigueDay = LocalProgressionRules.DayKey(DateTimeOffset.UtcNow) } };
        await f.Save(actor with { Level = 56, Gameplay = original });
        await f.EntryStore.ReleaseOwnerAsync(f.Account.OwnerGuid, default);
        var entry = new LocalEntryExecutor(f.EntryStore, new LocalEntryTests.SyntheticTemplates());
        var executor = new LocalSkillsExecutor(f.AssetsStore, skills, f.Progression, entry, delegatedCombat: true);
        var growth = new Client110GrowthSupportExecutor(f.AssetsStore, (IClient110GrowthSupportStore)f.EntryStore,
            catalog, templates, executor, active368: true, active851: true);
        // A prior session owns the designation. The next connection must load it from MySQL.
        await using (var previous = new GameSession(16, new ChannelEntryExecutor(growth)))
        {
            await previous.SubmitAsync(new LocalLoginCommand());
            await previous.SubmitAsync(new LocalListCommand());
            var result = await previous.SubmitAsync(new Client110GrowthSupportCommand(1,
                Client110GrowthSupportOperation.SongOfBlade851Designate, Arg0: 0, Arg1: 1));
            Check.True(result.Outcome is Client110GrowthSupportOutcome { Accepted: true } assigned
                && assigned.State.SongOfBlade851.FindCharacter(actor.Id) is { IsBlade: true });
            Check.True((await previous.SubmitAsync(new LocalExitCommand(0))).Outcome is LocalEntryOutcome { Status: LocalEntryStatus.Exited });
        }

        using var module = new LocalEntryModule(f.EntryStore, System.Text.Encoding.ASCII.GetBytes("[server]\n0\n19 \x60#ch.19\x60 22 \x60local\x60 0 0 0 0 0 0 0 0 0 0 0 \x60\x60\n[/server]\n"), () => 28019);
        var handlers = module.Routes(client110Bridge: true).ToDictionary(row => row.Key, row => row.Value);
        foreach (ushort opcode in new ushort[] { 7, 8 })
        {
            var key = RouteTableBuilder.GameKey(opcode);
            handlers[key] = Client110GrowthSupportModule.WrapRosterSync(handlers[key], catalog, festival, null, () => DateTimeOffset.UtcNow);
        }
        await using var session = new GameSession(16, new ChannelEntryExecutor(growth));
        var frames = new List<WirePacket>();
        long? repairedRevision = null;
        var context = new RouteContext(session, async (raw, token) =>
        {
            var packet = PacketCodec.Decode(raw, TransportKind.Game, PacketDirection.ServerToClient);
            if (packet is { Class: 1, Opcode: 4 })
            {
                // ACK4 itself has no grow field. Check the committed state at the instant it is sent.
                var account = session.Snapshot.Get<LocalAccountSnapshot>()!;
                var saved = (await f.EntryStore.ReadLocalEntryAsync(session.Id, account.Epoch, token)).Selected!;
                Check.True(account.Phase == LocalEntryPhase.Selected && saved.Id == actor.Id && saved.Level == 56);
                Check.True(Client110AccelerationRoster.Enabled(session.Snapshot, account, saved.Id));
                Check.True(LocalItemRules.SameProfile(saved.Gameplay, account.Selected!.Gameplay));
                Check.Equal(original.Progression with { GrowType = 0x14 }, saved.Gameplay.Progression);
                Check.Equal(rank, saved.Gameplay.Skills.Single(s => s.Id == 88).Level);
                repairedRevision ??= saved.Revision;
                Check.Equal(repairedRevision.Value, saved.Revision);
            }
            frames.Add(packet);
        }, (_, _) => ValueTask.CompletedTask)
        {
            Client110Bridge = true, NativeChannelInformation = true, NativeChannelInformationPreSent = true, SkillCatalog = skills
        };

        ushort sequence = 0;
        async Task Dispatch(ushort opcode, byte[] body)
        {
            var packet = PacketCodec.Decode(PacketCodec.EncodeGame(PacketDirection.ClientToServer, 1, opcode, ++sequence, body),
                TransportKind.Game, PacketDirection.ClientToServer);
            await handlers[RouteTableBuilder.GameKey(opcode)].HandleAsync(packet, context, default);
        }
        async Task SelectAndLoad()
        {
            frames.Clear();
            await Dispatch(4, [0, 0]);
            Check.True(frames.Single(p => p.Class == 1 && p.Opcode == 4).Body[0] == 1);
            await Dispatch(120, []);
            var notice = frames.Single(p => p.Class == 0 && p.Opcode == 19);
            Check.Equal(sequence, notice.Sequence);
            Check.True(notice.Body.AsSpan().IndexOf(new byte[] { 16, 88, 24, rank }) >= 0);
            Check.True(frames.IndexOf(notice) < frames.FindIndex(p => p.Class == 0 && p.Opcode == 124));
            await Dispatch(120, []);
            Check.True(session.Snapshot.Get<LocalAccountSnapshot>() is { Phase: LocalEntryPhase.TownReady });
        }

        await module.OpenedAsync(TransportKind.Game, context, default);
        try
        {
            await Dispatch(1, [1, 2, 3, 4]);
            Check.True(session.Snapshot.Get<Client110AccelerationRoster>() is null);
            await SelectAndLoad(); // Direct C4 without a C8 list.
            string committed = await f.ReadFactsAsync();
            await Dispatch(7, []);
            Check.True(session.Snapshot.Get<LocalAccountSnapshot>() is { Phase: LocalEntryPhase.CharacterList, Selected: null });
            await SelectAndLoad(); // C7 list is sufficient even without C8.
            Check.Equal(committed, await f.ReadFactsAsync());
            await Dispatch(7, []);
            await Dispatch(8, [255, 255, 2]);
            await SelectAndLoad();
            Check.Equal(committed, await f.ReadFactsAsync());
        }
        finally { await module.ClosedAsync(TransportKind.Game, session); }
    }
}
