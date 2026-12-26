using System.Buffers.Binary;
using System.Text;
using Serve100.Game;
using Serve100.Host;
using Serve100.Protocol;

namespace Serve100.Tests;

internal static partial class LocalGuildTests
{
    private static IEnumerable<(string, Func<Task>)> GuildExtensionCases()
    {
        yield return ("110CN B501 guild unrecognized file fields cannot be overwritten", () => SnapshotOpen(true));
        yield return ("110CN B501 guild known version one file survives reopening", () => SnapshotOpen(false));
        yield return ("110CN B502 guild failed callback leaves no changed balance or history", () => CallbackCommit(true));
        yield return ("110CN B502 guild successful callback publishes balance and history together", () => CallbackCommit(false));
        yield return ("110CN B503 guild write failure preserves prior disk and memory state", () => SnapshotSave(true));
        yield return ("110CN B503 guild successful file commit preserves unrelated guilds", () => SnapshotSave(false));
        yield return ("110CN B504 guild returned member cannot edit committed assets outside the owner", () => RetainedMember(true));
        yield return ("110CN B504 guild explicit second mutation can spend committed coins", () => RetainedMember(false));
        yield return ("110CN B505 guild nested writer cannot report a lost commit", () => NestedMutation(true));
        yield return ("110CN B505 guild sequential writers accumulate both credits", () => NestedMutation(false));
        yield return ("110CN B506 guild detached guild membership still has a rank without an index", () => RankWithNoDirectory(true));
        yield return ("110CN B506 guild rank includes a saved guild without a directory", () => RankWithNoDirectory(false));
        yield return ("110CN B507 guild queries cannot create rows or consume future resets", () => PreviewGuild(true));
        yield return ("110CN B507 guild explicit changes advance the saved period", () => PreviewGuild(false));
        yield return ("110CN B508 guild a facility cannot carry the identity of a different station", () => SnapshotFacility(true));
        yield return ("110CN B508 guild matching persisted facility identity keeps its upgrade", () => SnapshotFacility(false));
        yield return ("110CN B509 guild null gift history cannot disable all subsequent claims", () => SnapshotRows(true));
        yield return ("110CN B509 guild empty legacy gift history survives opening", () => SnapshotRows(false));
        yield return ("110CN B510 guild an incomplete trainer purchase array cannot be silently reset", () => SnapshotSlots(true));
        yield return ("110CN B510 guild absent trainer slots retain legacy defaults", () => SnapshotSlots(false));
        yield return ("110CN B511 guild another guild cannot seed an extension balance", () => GuildCoreIdentity(true));
        yield return ("110CN B511 guild matching core seeds only its own extension", () => GuildCoreIdentity(false));
        yield return ("110CN B512 guild core funds and crystals cannot reappear after spending", () => CoreBalance(true));
        yield return ("110CN B512 guild extension funds and crystals remain independently spendable", () => CoreBalance(false));
        yield return ("110CN B513 guild maturing crystal production never shrinks an overcap balance", () => CrystalOverflow(true));
        yield return ("110CN B513 guild crystal production fills the last available slot", () => CrystalOverflow(false));
        yield return ("110CN B514 guild out of range deadlines are rejected before spending", () => HallDeadlines(true));
        yield return ("110CN B514 guild last representable second remains available for timed purchases", () => HallDeadlines(false));
        yield return ("110CN B515 guild a supplementary character survives grade refresh", () => GradeUnicode(true));
        yield return ("110CN B515 guild a two byte character survives grade refresh", () => GradeUnicode(false));
        yield return ("110CN B516 guild overflow cannot erase experience earned before attendance or donation", () => GuildExperience(true));
        yield return ("110CN B516 guild full available experience room is credited and recorded", () => GuildExperience(false));
        yield return ("110CN B517 guild late awards cannot occupy the next contribution week", () => WeeklyCredits(true));
        yield return ("110CN B517 guild same week awards update guild and member totals", () => WeeklyCredits(false));
        yield return ("110CN B518 guild partial point credit records only available room", () => GuildPointHistory(true));
        yield return ("110CN B518 guild full point credit matches its history", () => GuildPointHistory(false));
        yield return ("110CN B519 guild gift claim honors the higher guardian level from the current roster", () => CoreGiftCap(true));
        yield return ("110CN B519 guild same gift fits existing extension guardian capacity", () => CoreGiftCap(false));
        yield return ("110CN B520 guild late issue and claim do not consume next day limits", () => GiftPriorDay(true));
        yield return ("110CN B520 guild current day issue and claim consume one allowance each", () => GiftPriorDay(false));
        yield return ("110CN B521 guild claim excludes gifts created after the request", () => GiftCreationTime(true));
        yield return ("110CN B521 guild claim accepts a gift created at the same second", () => GiftCreationTime(false));
        yield return ("110CN B522 guild former members cannot receive common benefits through a stale projection", () => BenefitRoster(true));
        yield return ("110CN B522 guild rostered peers retain common benefits", () => BenefitRoster(false));
        yield return ("110CN B523 guild login and appearance notices skip departed peers", () => ManagementAudience(true));
        yield return ("110CN B523 guild login and appearance notices reach current members", () => ManagementAudience(false));
        yield return ("110CN B524 guild demotion invalidates queued master information", () => QueuedHallRole(true));
        yield return ("110CN B524 guild unchanged grade keeps queued hall information", () => QueuedHallRole(false));
        yield return ("110CN B525 guild demotion while reading a roster cancels privileged writes", () => RoleDuringLookup(true));
        yield return ("110CN B525 guild ordinary movement preserves privileged writes", () => RoleDuringLookup(false));
    }

    private sealed class GuildFiles : IDisposable
    {
        private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory("guild-extension-");
        public string FileName => Path.Combine(_folder.FullName, "state.json");
        public void Dispose() => _folder.Delete(recursive: true);
    }

    private static Task SnapshotOpen(bool unknown)
    {
        using var files = new GuildFiles();
        string json = """{"Version":1,"Guilds":{"7":{"GuildId":7,"PublicFunds":123}}}""";
        if (unknown) json = json.Replace("PublicFunds", "UnrecognizedBalance");
        File.WriteAllText(files.FileName, json, Encoding.UTF8);
        if (unknown)
        {
            Check.Throws<InvalidDataException>(() => _ = new Client110GuildStateStore(files.FileName));
            Check.Equal(json, File.ReadAllText(files.FileName));
        }
        else
        {
            new Client110GuildStateStore(files.FileName).Mutate(7, GuildNow, row => row.PublicFunds++);
            Check.Equal(124u, new Client110GuildStateStore(files.FileName).Read(7, GuildNow, row => row.PublicFunds));
        }
        return Task.CompletedTask;
    }

    private static Task CallbackCommit(bool fail)
    {
        var store = new Client110GuildStateStore();
        store.Mutate(7, GuildNow, row => row.PublicFunds = 200);
        bool Change(Client110GuildRecord row)
        {
            row.PublicFunds -= 100;
            row.MileageHistory.Add(new() { DeltaFunds = -100 });
            if (fail) throw new InvalidDataException("Cancelled purchase");
            return true;
        }
        if (fail) Check.Throws<InvalidDataException>(() => store.Mutate(7, GuildNow, Change));
        else Check.True(store.Mutate(7, GuildNow, Change));
        var saved = store.Read(7, GuildNow, row => row);
        Check.Equal(fail ? 200u : 100u, saved.PublicFunds);
        Check.Equal(fail ? 0 : 1, saved.MileageHistory.Count);
        return Task.CompletedTask;
    }

    private static Task SnapshotSave(bool fail)
    {
        using var files = new GuildFiles();
        var store = new Client110GuildStateStore(files.FileName);
        store.Mutate(7, GuildNow, row => row.PublicFunds = 200);
        store.Mutate(8, GuildNow, row => row.PublicFunds = 300);
        if (fail)
        {
            string original = files.FileName + ".saved";
            File.Move(files.FileName, original);
            Directory.CreateDirectory(files.FileName);
            try
            {
                bool rejected = false;
                try { store.Mutate(7, GuildNow, row => row.PublicFunds -= 50); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { rejected = true; }
                Check.True(rejected);
            }
            finally
            {
                Directory.Delete(files.FileName);
                File.Move(original, files.FileName);
            }
        }
        else store.Mutate(7, GuildNow, row => row.PublicFunds -= 50);
        foreach (var source in new[] { store, new Client110GuildStateStore(files.FileName) })
        {
            Check.Equal(fail ? 200u : 150u, source.Read(7, GuildNow, row => row.PublicFunds));
            Check.Equal(300u, source.Read(8, GuildNow, row => row.PublicFunds));
        }
        return Task.CompletedTask;
    }

    private static Task RetainedMember(bool escaped)
    {
        var store = new Client110GuildStateStore();
        var member = store.Mutate(7, GuildNow, row =>
        {
            var entry = Client110GuildStateStore.EnsureMember(row, 2, "Cinema", GuildNow);
            entry.GuildCoin = 300;
            return entry;
        });
        if (escaped) member.GuildCoin = 0;
        else store.Mutate(7, GuildNow, row => row.Members[2].GuildCoin = 0);
        Check.Equal(escaped ? 300u : 0u, store.Read(7, GuildNow, row => row.Members[2].GuildCoin));
        return Task.CompletedTask;
    }

    private static Task NestedMutation(bool nested)
    {
        var store = new Client110GuildStateStore();
        void Credit() => store.Mutate(7, GuildNow, row =>
        {
            row.PublicFunds += 3;
            if (nested) store.Mutate(7, GuildNow, inner => inner.PublicFunds += 5);
            return 0;
        });
        if (nested) Check.Throws<InvalidOperationException>(Credit);
        else Credit();
        store.Mutate(7, GuildNow, row => row.PublicFunds += 5);
        Check.Equal(nested ? 5u : 8u, store.Read(7, GuildNow, row => row.PublicFunds));
        return Task.CompletedTask;
    }

    private static async Task RankWithNoDirectory(bool missing)
    {
        await using var player = new GuildClient();
        await player.Select();
        var ext = new Client110GuildStateStore(persistence: new DetachedDirectory(!missing));
        var routes = Client110GuildSocialExtModule.Routes(ext, null, () => GuildNow).ToDictionary(r => r.Key.Opcode, r => r.Value);
        await routes[1498].HandleAsync(LocalGuildGrowthHostTests.Packet(1498, 1, [0, 0]), player.Context, default);
        Check.Equal(1u, BinaryPrimitives.ReadUInt32LittleEndian(player.Frames.Single().Body.AsSpan(1)));
        await routes[1499].HandleAsync(LocalGuildGrowthHostTests.Packet(1499, 2, [0, 0, 1, 0]), player.Context, default);
        Check.Equal(7u, BinaryPrimitives.ReadUInt32LittleEndian(player.Frames.Last().Body.AsSpan(6)));
    }

    private static Task PreviewGuild(bool preview)
    {
        var store = new Client110GuildStateStore();
        store.Mutate(7, GuildNow, row => row.WeeklyContribution = 120);
        var later = GuildNow.AddDays(7);
        if (preview)
        {
            Check.Equal(0u, store.Read(7, later, row => row.WeeklyContribution));
            store.Read(8, later, row => row.PublicFunds = 100);
            store.ReadAll(later, rows => rows[7].PublicFunds = 90);
            store.Mutate(7, later, row => row.PublicFunds = 200, persist: false);
        }
        else store.Mutate(7, later, row => row.PublicFunds = 200);
        var saved = store.ReadAll(GuildNow, rows => rows);
        Check.Equal(1, saved.Count);
        Check.Equal(preview ? 120u : 0u, saved[7].WeeklyContribution);
        Check.Equal(preview ? 0u : 200u, saved[7].PublicFunds);
        return Task.CompletedTask;
    }

    private static Task SnapshotFacility(bool mismatch)
    {
        var snapshot = new Client110GuildPersistenceSnapshot();
        var row = Client110GuildStateStore.PrepareGuild(snapshot, 7, GuildNow);
        var npc = row.Npcs[400001060];
        npc.UpgradeEndsAt = GuildNow.AddDays(1).ToUnixTimeSeconds();
        if (mismatch) npc.NpcId = 400001061;
        byte[] bytes = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(snapshot);
        if (mismatch)
        {
            Check.Throws<InvalidDataException>(() => Client110GuildSnapshotDocument.Read(bytes));
            Check.Throws<InvalidDataException>(() => Client110GuildSnapshotDocument.Write(snapshot));
        }
        else Check.Equal(npc.UpgradeEndsAt, Client110GuildSnapshotDocument.Read(bytes).Guilds[7].Npcs[400001060].UpgradeEndsAt);
        return Task.CompletedTask;
    }

    private static Task SnapshotRows(bool missing)
    {
        string json = """{"Version":1,"Guilds":{"7":{"GuildId":7,"Hongbaos":[{"HongbaoId":5}]}}}""";
        if (missing) json = json.Replace("5}", "5,\"Takers\":[null]}");
        var bytes = Encoding.UTF8.GetBytes(json);
        if (missing) Check.Throws<InvalidDataException>(() => Client110GuildSnapshotDocument.Read(bytes));
        else Check.Equal(0, Client110GuildSnapshotDocument.Read(bytes).Guilds[7].Hongbaos.Single().Takers.Count);
        return Task.CompletedTask;
    }

    private static Task SnapshotSlots(bool shortArray)
    {
        string json = """{"Version":1,"Guilds":{"7":{"GuildId":7,"Members":{"2":{"CharacterId":2}}}}}""";
        if (shortArray) json = json.Replace("2}", "2,\"TrainerBuffStates\":\"Aw==\"}");
        var bytes = Encoding.UTF8.GetBytes(json);
        if (shortArray) Check.Throws<InvalidDataException>(() => Client110GuildSnapshotDocument.Read(bytes));
        else Check.Equal(16, Client110GuildSnapshotDocument.Read(bytes).Guilds[7].Members[2].TrainerBuffStates.Length);
        return Task.CompletedTask;
    }

    private static Task GuildCoreIdentity(bool mismatch)
    {
        var core = new LocalGuildSnapshot(7, "Alpha", 1, [new(2, "Cinema", 0, 0, 22, 1)])
        {
            Progress = LocalGuildProgressState.Empty(7) with { PublicFunds = 1234 }
        };
        var store = new Client110GuildStateStore();
        if (mismatch)
        {
            Check.Throws<InvalidDataException>(() => store.Mutate(8, GuildNow, row => row.PublicFunds, core));
            Check.Throws<InvalidDataException>(() => store.Mutate(7, GuildNow, row => row.PublicFunds,
                core with { Progress = LocalGuildProgressState.Empty(8) }));
        }
        else store.Mutate(7, GuildNow, row => row.PublicFunds, core);
        Check.Equal(mismatch ? 0u : 1234u, store.Read(7, GuildNow, row => row.PublicFunds));
        Check.Equal(0u, store.Read(8, GuildNow, row => row.PublicFunds));
        return Task.CompletedTask;
    }

    private static async Task CoreBalance(bool fromCore)
    {
        await using var player = new GuildClient();
        await player.Select();
        var core = player.Guild with { Progress = player.Guild.Progress with
        {
            PublicFunds = fromCore ? 30000u : 0u, GuildCrystal = fromCore ? 1u : 0u
        }};
        player.Store.Mutate(7, GuildNow, row =>
        {
            row.GuildCrystal = fromCore ? 0u : 1u;
            return row.PublicFunds = fromCore ? 0u : 30000u;
        });
        player.Context = player.Context with { NativeRequestPosition = 1, NativeRequestIsNew = true };
        Check.Equal("Client110GuildHallChanged", (await Hall(player, 3, 3001, GuildNow, core)).Outcome);
        player.Context = player.Context with { NativeRequestPosition = 2, NativeRequestIsNew = true };
        Check.Equal("Client110GuildHallRejected", (await Hall(player, 3, 4001, GuildNow, core)).Outcome);
        var spent = player.Store.Read(7, GuildNow, row => row, core);
        Check.Equal(0u, spent.PublicFunds);
        Check.Equal(-30000, spent.MileageHistory.Single().DeltaFunds);

        using var files = new GuildFiles();
        File.WriteAllText(files.FileName, """{"Version":1,"Guilds":{"7":{"GuildId":7,"PublicFunds":1250000}}}""");
        var store = new Client110GuildStateStore(files.FileName);
        var initial = store.Mutate(7, GuildNow, row =>
        {
            if (!fromCore) row.GuildCrystal = 1;
            var before = (row.PublicFunds, row.GuildCrystal);
            row.PublicFunds = 12;
            row.GuildCrystal--;
            return before;
        }, core);
        Check.Equal((1250000u, 1u), initial);
        var transferred = core with { Members = [new(3, "Next", 0, 0, 22, 1), core.Members[0] with { Grade = 4 }] };
        var reopened = new Client110GuildStateStore(files.FileName);
        var after = reopened.Read(7, GuildNow, row => row, transferred);
        Check.Equal("Next", after.CachedMasterName);
        Check.Equal(12u, after.PublicFunds);
        Check.Equal(0u, after.GuildCrystal);
        Check.Equal(1, Client110GuildSnapshotDocument.Read(File.ReadAllBytes(files.FileName)).Version);
        File.WriteAllText(files.FileName, """{"Version":1,"Guilds":{"7":{"GuildId":7,"CachedMasterName":"Former","PublicFunds":15}}}""");
        var old = new Client110GuildStateStore(files.FileName);
        Check.Equal(15u, old.Read(7, GuildNow, row => row.PublicFunds, core));
    }

    private static Task CrystalOverflow(bool excess)
    {
        var store = new Client110GuildStateStore();
        store.Mutate(7, GuildNow, row =>
        {
            row.CommonBenefits.Add(new() { BenefitId = 1004, ExpireAt = GuildNow.ToUnixTimeSeconds() + 10 });
            return row.GuildCrystal = excess ? uint.MaxValue : 4999;
        });
        var updated = store.Read(7, GuildNow.AddSeconds(10), row => row);
        Check.Equal(excess ? uint.MaxValue : 5000u, updated.GuildCrystal);
        Check.Equal(0, updated.CommonBenefits.Count);
        return Task.CompletedTask;
    }

    private static async Task HallDeadlines(bool late)
    {
        foreach (var (action, argument, npc, duration, price) in new[]
        {
            (2u, 1u, 400001064u, 86400, 3000u), (3u, 3001u, 0u, 10800, 30000u), (4u, 1004u, 0u, 86400, 10000u)
        })
        {
            await using var player = new GuildClient();
            await player.Select();
            var now = DateTimeOffset.FromUnixTimeSeconds((long)uint.MaxValue - duration + (late ? 1 : 0));
            player.Store.Mutate(7, now, row => row.PublicFunds = price);
            var result = await Hall(player, action, argument, now, npc: npc);
            Check.Equal(late ? "Client110GuildHallRejected" : "Client110GuildHallChanged", result.Outcome);
            var saved = player.Store.Read(7, now, row => row);
            Check.Equal(late ? price : 0u, saved.PublicFunds);
            Check.Equal(late ? 0 : 1, saved.MileageHistory.Count);
        }
    }

    private static async Task GradeUnicode(bool supplementary)
    {
        await using var player = new GuildClient();
        await player.Select();
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        string name = supplementary ? "守𠀀卫" : "守护卫";
        var encoded = Encoding.GetEncoding(54936).GetBytes(name);
        await Manage(player, player.Guild, 741, new PacketWriter().U8(3).Block(encoded).Bytes());
        Check.Equal(name, player.Store.Read(7, GuildNow, row => row.GradeNames[3]));
        Check.True(player.Frames.Single(f => f.Opcode == 70).Body.AsSpan().IndexOf(encoded) >= 0);
    }

    private static async Task GuildExperience(bool nearLimit)
    {
        foreach (int award in new[] { 100, 1000, 5000 })
        {
            await using var player = new GuildClient();
            await player.Select();
            int room = nearLimit ? 5 : award;
            player.Store.Mutate(7, GuildNow, row => row.Experience = ulong.MaxValue - (ulong)room);
            if (award == 100)
                await Client110GuildHallModule.AwardChatDonationAsync(player.Context, player.Store, 7, 1000, 1, default, GuildNow);
            else if (award == 1000)
                await Client110GuildManageModule.ProjectTownEntryAsync(player.Context, player.Guild, player.Store, 1, default, GuildNow);
            else
                CreditClear(player);
            var row = player.Store.Read(7, GuildNow, row => row);
            Check.Equal(ulong.MaxValue, row.Experience);
            Check.Equal(room, row.MileageHistory.Single().DeltaExperience);
        }
    }

    private static async Task WeeklyCredits(bool late)
    {
        await using var player = new GuildClient();
        await player.Select();
        var week = late ? GuildNow.AddDays(7) : GuildNow;
        player.Store.Mutate(7, week, row =>
        {
            row.WeeklyContribution = 50;
            return Client110GuildStateStore.EnsureMember(row, 2, "Cinema", week).WeeklyContribution = 50;
        });
        CreditClear(player);
        await Client110GuildHallModule.AwardChatDonationAsync(player.Context, player.Store, 7, 1000, 2, default, GuildNow);
        var saved = player.Store.Read(7, week, row => row);
        Check.Equal(late ? 50u : 5150u, saved.WeeklyContribution);
        Check.Equal(saved.WeeklyContribution, saved.Members[2].WeeklyContribution);
        Check.Equal(5100u, saved.Members[2].TotalContribution);
        Check.Equal(31u, saved.Members[2].GuildCoin);
    }

    private static async Task GuildPointHistory(bool limited)
    {
        await using var player = new GuildClient();
        await player.Select();
        uint available = limited ? 2u : 10u;
        player.Store.Mutate(7, GuildNow, row =>
        {
            row.GuildPoints = uint.MaxValue - available;
            row.PublicFunds = Client110GuildRules.GetPublicFundsCap(1) - (limited ? 5u : 500u);
            var actor = player.Account.Selected!;
            var member = Client110GuildStateStore.EnsureMember(row, actor.Id, actor.Name, GuildNow);
            return member.GuildCoin = Client110GuildRules.GetGuildCoinCap(1) - (limited ? 2u : 30u);
        });
        CreditClear(player);
        var saved = player.Store.Read(7, GuildNow, row => row);
        Check.Equal(Client110GuildRules.GetGuildCoinCap(1), saved.Members[player.Account.Selected!.Id].GuildCoin);
        Check.Equal(Client110GuildRules.GetPublicFundsCap(1), saved.PublicFunds);
        Check.Equal(limited ? 5 : 500, saved.MileageHistory.Single().DeltaFunds);
        Check.Equal(uint.MaxValue, saved.GuildPoints);
        Check.Equal((int)available, saved.MileageHistory.Single().DeltaPoints);
        await Manage(player, player.Guild, 739, []);
        var body = player.Frames.Single(f => f.Opcode == 739).Body;
        Check.Equal(available, BinaryPrimitives.ReadUInt32LittleEndian(body.AsSpan(45)));
    }

    private static async Task CoreGiftCap(bool core)
    {
        await using var player = new GuildClient();
        await player.Select();
        SeedHongbao(player);
        player.Store.Mutate(7, GuildNow, row =>
        {
            if (!core) row.Npcs[400001060].Level = 2;
            var gift = row.Hongbaos.Single();
            gift.RemainingShares = 1;
            for (ushort i = 10; i < 14; i++) gift.Takers.Add(new() { CharacterId = i, Amount = 50 });
            return Client110GuildStateStore.EnsureMember(row, 2, "Cinema", GuildNow).GuildCoin = 11950;
        });
        var guild = player.Guild with { Progress = player.Guild.Progress with { Guardian = new(core ? (byte)2 : (byte)1, 0) } };
        var result = await Client110GuildSocialExtModule.TryTakeLatestHongbaoAsync(
            player.Context, player.Store, 1, default, GuildNow, 15, new SelectedGuildStore(guild));
        Check.True(result.Success);
        Check.Equal(12000u, player.Store.Read(7, GuildNow, row => row.Members[2].GuildCoin));
        Check.Equal(0, (int)player.Store.Read(7, GuildNow, row => row.Hongbaos.Single().RemainingShares));
    }

    private static async Task GiftPriorDay(bool late)
    {
        await using var player = new GuildClient();
        await player.Select();
        SeedHongbao(player);
        var day = late ? GuildNow.AddDays(1) : GuildNow;
        player.Store.Mutate(7, day, row => Client110GuildStateStore.EnsureMember(row, 2, "Cinema", day));
        await Social(player, 1297, GiftRequest());
        var result = await Client110GuildSocialExtModule.TryTakeLatestHongbaoAsync(player.Context, player.Store, 2, default, GuildNow, 15);
        var saved = player.Store.Read(7, day, row => row);
        Check.Equal(!late, result.Success);
        Check.Equal(late ? 1 : 2, saved.Hongbaos.Count);
        Check.Equal(late ? 0 : 1, saved.Members[2].HongbaoTodayTakenCount);
        Check.Equal(late ? 0 : 1, saved.Members[2].HongbaoTodayGiveCount);
    }

    private static async Task GiftCreationTime(bool future)
    {
        await using var player = new GuildClient();
        await player.Select();
        SeedHongbao(player);
        player.Store.Mutate(7, GuildNow, row =>
            row.Hongbaos.Single().CreatedAt = GuildNow.ToUnixTimeSeconds() + (future ? 1 : 0));
        var result = await Client110GuildSocialExtModule.TryTakeLatestHongbaoAsync(player.Context, player.Store, 2, default, GuildNow);
        Check.Equal(!future, result.Success);
        Check.Equal(future ? 5 : 4, (int)player.Store.Read(7, GuildNow, row => row.Hongbaos.Single().RemainingShares));
        await Social(player, 1294, []);
        var body = player.Frames.Single(f => f.Opcode == 1294).Body;
        Check.Equal(future ? 0u : 1u, BinaryPrimitives.ReadUInt32LittleEndian(body.AsSpan(11)));
    }

    private static LocalGuildSnapshot PeerRoster(GuildClient player, bool missing)
        => missing ? player.Guild : player.Guild with { Members = player.Guild.Members.Add(new(3, "Peer", 0, 0, 22, 4)) };

    private static async Task BenefitRoster(bool missing)
    {
        await using var player = new GuildClient();
        await using var peer = new GuildClient();
        await player.Select();
        await SelectPeer(peer);
        player.Context = player.Context with { OnlinePeers = () => [peer.Context] };
        player.Store.Mutate(7, GuildNow, row => row.PublicFunds = 30000);
        await Hall(player, 3, 3001, GuildNow, PeerRoster(player, missing));
        Check.Equal(1, player.Frames.Count(f => f.Opcode == 1821));
        Check.Equal(missing ? 0 : 1, peer.Frames.Count(f => f.Opcode == 1821));
    }

    private static async Task ManagementAudience(bool missing)
    {
        await using var player = new GuildClient();
        await using var peer = new GuildClient();
        await player.Select();
        await SelectPeer(peer);
        player.Context = player.Context with { OnlinePeers = () => [peer.Context] };
        var guild = PeerRoster(player, missing);
        await Client110GuildManageModule.ProjectTownEntryAsync(player.Context, guild, player.Store, 1, default, GuildNow);
        await Manage(player, guild, 779, [7]);
        await Manage(player, guild, 179, new PacketWriter().U16(1).U8(0).Block("New"u8).Bytes());
        foreach (ushort opcode in new ushort[] {64, 60, 218})
            Check.Equal(missing ? 0 : 1, peer.Frames.Count(f => f.Opcode == opcode));
        Check.Equal(1, player.Frames.Count(f => f.Opcode == 218));
    }

    private static Task PublishGrade(GuildClient player, bool changed)
    {
        var actor = player.Account.Selected!;
        var membership = actor.Gameplay.Guild!;
        var next = changed ? actor with { Gameplay = actor.Gameplay with { Guild = membership with { Grade = 4 } } }
            : actor with { X = 42 };
        return player.Select(player.Account with { Selected = next, Characters = [next] });
    }

    private static async Task QueuedHallRole(bool changed)
    {
        await using var player = new GuildClient();
        await player.Select();
        var checks = new List<Func<bool>>();
        player.Context = player.Context with { TrySendProjection = (_, guard, _) => { checks.Add(guard); return true; } };
        await Client110GuildHallModule.ProjectTownHallAsync(player.Context, player.Guild, player.Store, 1, default, GuildNow);
        player.Store.Mutate(7, GuildNow, row => row.PublicFunds = 30000);
        await Hall(player, 3, 3001, GuildNow, player.Guild);
        Check.Equal(2, checks.Count);
        Check.True(checks.All(guard => guard()));
        await PublishGrade(player, changed);
        Check.True(checks.All(guard => guard() == !changed));
    }

    private static async Task RoleDuringLookup(bool changed)
    {
        foreach (bool hall in new[] { false, true })
        {
            await using var player = new GuildClient();
            await player.Select();
            player.Store.Mutate(7, GuildNow, row => row.PublicFunds = 30000);
            var roster = new SelectedGuildStore(player.Guild, () => PublishGrade(player, changed));
            if (hall)
            {
                var handler = Client110GuildHallModule.WrapHallAction(new InnerRoute(() => Task.CompletedTask, "unused"),
                    player.Store, roster, () => GuildNow);
                byte[] body = new byte[69];
                BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(13), 3);
                BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(21), 3001);
                await handler.HandleAsync(LocalGuildGrowthHostTests.Packet(1762, 2, body), player.Context, default);
                Check.Equal(changed ? 30000u : 0u, player.Store.Read(7, GuildNow, row => row.PublicFunds));
            }
            else
            {
                var route = Client110GuildManageModule.Routes(player.Store, roster, () => GuildNow).Single(r => r.Key.Opcode == 779);
                await route.Value.HandleAsync(LocalGuildGrowthHostTests.Packet(779, 1, [7]), player.Context, default);
                Check.Equal(changed ? 0u : 7u, player.Store.Read(7, GuildNow, row => row.Mark32));
            }
        }
    }
}
