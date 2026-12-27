using System.Security.Cryptography;
using System.Text.Json;
using Serve100.Game;
using Serve100.Infrastructure.Storage;

namespace Serve100.Tests;

internal static class Client110BakalPendingMailTests
{
    public static IEnumerable<(string, Func<Task>)> Cases()
    {
        yield return ("110CN Bakal pending MySQL returns distinct admission tickets across rollback and cold replay", TicketRefunds);
        yield return ("110CN Bakal pending MySQL preserves v1 issue fingerprints and isolates auction and legion grants", Isolation);
        yield return ("110CN Bakal pending MySQL cold delivery commits quest loot expiry and empty flips exactly once", Settlement);
        yield return ("110CN pending issued replay confirms a deleted recipient without reissuing the party batch", DeletedRecipient);
    }

    private sealed class Templates : ILocalItemTemplates
    {
        public LocalItemTemplate? Get(uint id) => id == 10337790 ? LocalPlayerTradeTests.Stack with { TemplateId = id }
            : id == LocalPlayerTradeTests.Stack.TemplateId ? LocalPlayerTradeTests.Stack : null;
    }

    private static Client110PendingMail Flip(LocalAccountSnapshot account, DateTimeOffset at, uint raidId = 78)
    {
        var clear = new LocalBakalQuestClear(raidId, at.ToUnixTimeSeconds() - 120, at, account.Selected!.Id,
            LocalRaidMode.Hard, 4000, true, false, false, false);
        return new Client110PendingMail(account.Account, clear.CharacterId, clear.DeliveryKey,
            new("系统", "翻牌", "通关奖励", 0, [new(LocalPlayerTradeTests.Stack, 3, new(0, 0))]),
            PreferDirectBag: true) { BakalClear = clear };
    }

    private static async Task DeletedRecipient()
    {
        await using var f = await LocalGmGameTests.NewMySql();
        var entry = f.EntryStore;
        var store = (IClient110PendingMailStore)f.AssetsStore;
        var peer = MySqlLocalEntryTests.Commit(await entry.PrepareLoginAsync(Guid.NewGuid(), "cloud:882", default));
        peer = MySqlLocalEntryTests.Commit(await entry.PrepareSaveAsync(peer,
            peer with { Phase = LocalEntryPhase.CharacterList }, false, default));
        peer = MySqlLocalEntryTests.Commit(await entry.PrepareCreateAsync(peer, "LegionPeer",
            new LocalEntryTests.SyntheticTemplates().Get(0)!, 1, default));
        var run = Guid.NewGuid();
        var draft = new LocalSystemMailDraft("系统", "作战奖励", "通关奖励", 0,
            [new(LocalPlayerTradeTests.Stack, 3, new(0, 0))]);
        Client110PendingMail Grant(string account, ushort id, Guid instance)
            => new(account, id, $"ispins:1:0:{instance:N}:{account}:{id}", draft, PreferDirectBag: true);
        var actor = Grant(f.Account.Account, f.Account.Selected!.Id, run);
        var member = Grant(peer.Account, peer.Characters.Single().Id, run);
        await store.AppendPendingMailAsync([actor, member, actor], default);
        var saved = (await store.ReadPendingMailAsync(actor.Account, actor.CharacterId, default)).Single();
        var command = new LocalSystemMailCommand(saved.DeliveryKey, saved.Draft, 1800000000, PreferDirectBag: true)
        {
            ExpectedScope = new(actor.Account, f.Account.OwnerGuid, f.Account.Epoch, actor.CharacterId, 0),
            PendingMail = saved
        };
        var commerce = new LocalCommerceExecutor(f.AssetsStore, new Client110BakalRaidTests.DummyCommerceCatalog(),
            new Templates(), new FoundationExecutor());
        var result = (LocalCommerceOutcome)f.Apply(await commerce.ExecuteAsync(command, f.Context, default)).Outcome!;
        Check.Equal(LocalCommerceStatus.MailDelivered, result.Result);
        Check.True(f.Assets.Receipts.ContainsKey($"direct-reward:{actor.DeliveryKey}"));
        var roster = MySqlLocalEntryTests.Commit(await entry.PrepareSaveAsync(f.Account,
            f.Account with { Phase = LocalEntryPhase.CharacterList, Selected = null }, false, default));
        var deleted = MySqlLocalEntryTests.Commit(await entry.PrepareDeleteCharacterAsync(roster, roster.Characters.Single(), default));
        Check.True(deleted.Characters.IsEmpty);

        await f.Database!.Factory.ClearPoolAsync();
        var cold = new MySqlStateStore(f.Lease!);
        await cold.AppendPendingMailAsync([member, actor], default);
        var next = Grant(peer.Account, member.CharacterId, Guid.NewGuid());
        var changed = actor with { Draft = draft with { Gold = 1 } };
        await Check.ThrowsAsync<InvalidDataException>(() => cold.AppendPendingMailAsync([next, changed], default));
        await Check.ThrowsAsync<LocalEntryLeaseException>(() => cold.AppendPendingMailAsync(
            [next, Grant(actor.Account, actor.CharacterId, Guid.NewGuid())], default));
        Check.True((await cold.ReadPendingMailAsync(actor.Account, actor.CharacterId, default)).IsEmpty);
        Check.Equal(member.Fingerprint(), (await cold.ReadPendingMailAsync(peer.Account, member.CharacterId, default)).Single().Fingerprint());
        await cold.AppendPendingMailAsync([actor, next, next], default);
        var remaining = await cold.ReadPendingMailAsync(peer.Account, member.CharacterId, default);
        Check.Equal(2, remaining.Length);
        Check.Equal(next.Fingerprint(), remaining[1].Fingerprint());
        Check.True((await cold.ReadPendingMailAsync(actor.Account, actor.CharacterId, default)).IsEmpty);
    }

    private static async Task Isolation()
    {
        await using var f = await LocalGmGameTests.NewMySql();
        var store = (IClient110PendingMailStore)f.AssetsStore;
        var flip = Flip(f.Account, DateTimeOffset.UtcNow);
        var clear = flip.BakalClear!;
        var id = flip.CharacterId;
        var legacy = (flip with { DeliveryKey = $"ispins:1:0:{Guid.NewGuid():N}:{flip.Account}:{id}", BakalClear = null }).Freeze();
        byte[] v1 = JsonSerializer.SerializeToUtf8Bytes(new
        {
            legacy.Account, legacy.CharacterId, legacy.DeliveryKey, legacy.Draft, legacy.PreferDirectBag
        });
        var old = JsonSerializer.Deserialize<Client110PendingMail>(v1)!;
        Check.Equal(Convert.ToHexString(SHA256.HashData(v1)), old.Fingerprint());
        Check.True(old.BakalClear is null);
        var empty = flip.Draft with { Attachments = [] };
        var auction = flip with
        {
            DeliveryKey = $"bakal-raid:{clear.RaidId}:{clear.StartedAtUnixSec}:auction:0:{id}",
            PreferDirectBag = false, BakalClear = null
        };
        var debit = new LocalGoldDebitCommand(auction.DeliveryKey, 100, "BakalRaidAuction") { AuctionMail = [auction] };
        _ = Client110AuctionMail.Manifest(debit, f.Account);
        Check.Throws<InvalidDataException>(() => Client110AuctionMail.Manifest(
            debit with { AuctionMail = [auction with { BakalClear = clear }] }, f.Account));

        async Task Reject(Client110PendingMail invalid)
            => await Check.ThrowsAsync<InvalidDataException>(() => store.AppendPendingMailAsync([invalid], default));
        await Reject(auction);
        await Reject(old with { Draft = empty });
        await Reject(old with { BakalClear = clear });
        await Reject(flip with { BakalClear = null });
        await Reject(flip with { CharacterId = (ushort)(id + 1) });
        await Reject(flip with { BakalClear = clear with { Mode = LocalRaidMode.Guide } });
        await Reject(flip with { PreferDirectBag = false });
        await Reject(flip with { Draft = flip.Draft with { Gold = 1 } });
        var peer = MySqlLocalEntryTests.Commit(await f.EntryStore.PrepareLoginAsync(Guid.NewGuid(), "cloud:882", default));
        peer = MySqlLocalEntryTests.Commit(await f.EntryStore.PrepareSaveAsync(peer,
            peer with { Phase = LocalEntryPhase.CharacterList }, false, default));
        peer = MySqlLocalEntryTests.Commit(await f.EntryStore.PrepareCreateAsync(peer, "FlipPeer",
            new LocalEntryTests.SyntheticTemplates().Get(0)!, 1, default));
        var member = clear with { CharacterId = peer.Characters.Single().Id, RaidLeader = false, UsedReviveCoin = true };
        Client110PendingMail Peer(LocalBakalQuestClear fact) => flip with
        {
            Account = peer.Account, CharacterId = fact.CharacterId, BakalClear = fact, DeliveryKey = fact.DeliveryKey
        };
        async Task RejectBatch(params Client110PendingMail[] rows)
            => await Check.ThrowsAsync<InvalidDataException>(() => store.AppendPendingMailAsync(rows, default));
        await RejectBatch(old, flip);
        await RejectBatch(flip, old);
        await RejectBatch(flip, auction);
        await RejectBatch(flip, flip);
        await RejectBatch(flip, Peer(member with { RaidId = 99 }));
        await RejectBatch(flip, Peer(member with { StartedAtUnixSec = member.StartedAtUnixSec - 1 }));
        await RejectBatch(flip, Peer(member with { CompletedAt = member.CompletedAt.AddSeconds(1) }));
        await RejectBatch(flip, Peer(member with { Mode = LocalRaidMode.Normal }));
        await RejectBatch(flip, Peer(member with { Anger = 6000 }));
        await RejectBatch(flip, Peer(member with { UsedCommanderBuff = true }));
        await RejectBatch(flip, Peer(member with { RaidLeader = true }));
        Check.True((await store.ReadPendingMailAsync(flip.Account, id, default)).IsEmpty);
        await store.AppendPendingMailAsync([old], default);
        await store.AppendPendingMailAsync([legacy], default);
        await store.AppendPendingMailAsync([Peer(member)], default);
        await RejectBatch(flip, Peer(member with { UsedReviveCoin = false }));
        Check.Equal(old.Fingerprint(), (await store.ReadPendingMailAsync(flip.Account, id, default)).Single().Fingerprint());
        await store.AppendPendingMailAsync([flip, Peer(member)], default);
        await store.AppendPendingMailAsync([flip, Peer(member)], default);
        await Reject(flip with { BakalClear = clear with { UsedCommanderBuff = true } });
        Check.Equal(Peer(member).Fingerprint(),
            (await store.ReadPendingMailAsync(peer.Account, member.CharacterId, default)).Single().Fingerprint());
        var saved = await store.ReadPendingMailAsync(flip.Account, id, default);
        Check.Equal(2, saved.Length);
        Check.Equal(old.Fingerprint(), saved[0].Fingerprint());
        Check.Equal(flip.Fingerprint(), saved[1].Fingerprint());
    }

    private static async Task TicketRefunds()
    {
        await using var f = await LocalGmGameTests.NewMySql();
        var account = f.Account;
        var id = account.Selected!.Id;
        var templates = new Templates();
        var ticket = templates.Get(10337790)!;
        var draft = new LocalSystemMailDraft("系统", "入场券", "未通关退票", 0, [new(ticket, 1, new(0, 0))]);
        var first = new Client110PendingMail(account.Account, id, $"bakal:rollback-ticket:{Guid.NewGuid():N}:{id}", draft, true);
        var second = first with { DeliveryKey = $"bakal:retry-ticket:232:{Guid.NewGuid():N}:{id}" };
        await ((IClient110PendingMailStore)f.AssetsStore).AppendPendingMailAsync([first, second], default);
        await f.Database!.Factory.ClearPoolAsync();
        var cold = new MySqlStateStore(f.Lease!);
        var commerce = new LocalCommerceExecutor(cold, new Client110BakalRaidTests.DummyCommerceCatalog(),
            templates, new FoundationExecutor());
        var rows = await cold.ReadPendingMailAsync(account.Account, id, default);
        Check.Equal(2, rows.Length);
        var before = f.Assets;
        foreach (var row in rows)
        {
            var cmd = new LocalSystemMailCommand(row.DeliveryKey, row.Draft, 1800000000, true)
            {
                ExpectedScope = new(account.Account, account.OwnerGuid, account.Epoch, id, 0), PendingMail = row
            };
            if (row == rows[0])
            {
                var staged = await commerce.ExecuteAsync(cmd, f.Context, default);
                using (var rollback = staged.Prepared) Check.True(rollback is not null);
                await f.ColdUnchanged(before);
                Check.Equal(2, (await cold.ReadPendingMailAsync(account.Account, id, default)).Length);
            }
            var outcome = (LocalCommerceOutcome)f.Apply(await commerce.ExecuteAsync(cmd, f.Context, default)).Outcome!;
            Check.Equal(LocalCommerceStatus.MailDelivered, outcome.Result);
        }
        await cold.AppendPendingMailAsync([second, first], default);
        Check.True((await cold.ReadPendingMailAsync(account.Account, id, default)).IsEmpty);
        var assets = await f.ReadColdAssets(await LocalGmGameTests.ColdAccount(f));
        Check.Equal(2u, assets.Items.Single(i => i.Template.TemplateId == 10337790).Count);
        foreach (var row in rows)
            Check.True(assets.Receipts.ContainsKey($"direct-reward:{row.DeliveryKey}"));
    }

    private static async Task Settlement()
    {
        await using var f = await LocalGmGameTests.NewMySql();
        var hero = f.Account.Selected!;
        var completed = DateTimeOffset.UtcNow.AddDays(-8);
        var objective = new LocalQuestDefinition(21390, LocalQuestKind.RaidPhaseClear, 0, [0, 8, 1, 1],
            new string('C', 64), 1, 110, -1, -1, -1, "110lv growth guide", 0, [], [], [], [], [], [], [], [], null)
            { Client110Verified = true };
        var active = LocalQuestsRules.InitialActive(objective, completed.AddMinutes(-1));
        var quests = hero.Gameplay.Quests with { Active = hero.Gameplay.Quests.Active.Add(objective.Id, active) };
        await f.Save(hero with { Gameplay = hero.Gameplay with { Quests = quests } }, f.Assets);
        var timed = LocalPlayerTradeTests.Stack with
        {
            TemplateId = 10332475, PvfGiftItem = true, WeeklyDeletionDay = (byte)DayOfWeek.Thursday
        };
        var expired = LocalGiftBoxRules.Grant(timed, 1, completed);
        var flip = Flip(f.Account, completed);
        flip = flip with { Draft = flip.Draft with { Attachments = flip.Draft.Attachments.Add(expired) } };
        var empty = Flip(f.Account, completed.AddMinutes(2), 79) with { Draft = flip.Draft with { Attachments = [] } };
        var store = (IClient110PendingMailStore)f.AssetsStore;
        await store.AppendPendingMailAsync([flip], default);
        await store.AppendPendingMailAsync([empty], default);
        await f.Database!.Factory.ClearPoolAsync();
        var cold = new MySqlStateStore(f.Lease!);
        var commerce = new LocalCommerceExecutor(cold, new Client110BakalRaidTests.DummyCommerceCatalog(), new Templates(),
            new FoundationExecutor());
        var rows = await cold.ReadPendingMailAsync(f.Account.Account, hero.Id, default);
        Check.Equal(2, rows.Length);
        Check.Equal(flip.BakalClear, rows[0].BakalClear);
        LocalSystemMailCommand Command(Client110PendingMail row)
            => new(row.DeliveryKey, row.Draft, checked((uint)DateTimeOffset.UtcNow.ToUnixTimeSeconds()), true)
            {
                PendingMail = row, BakalClear = row.BakalClear,
                ExpectedScope = new(f.Account.Account, f.Account.OwnerGuid, f.Account.Epoch, hero.Id, 0)
            };
        async Task Deliver(LocalSystemMailCommand delivery, LocalCommerceStatus expected, bool write = false)
        {
            var effect = await commerce.ExecuteAsync(delivery, f.Context, default);
            Check.Equal(write, effect.Prepared is not null);
            Check.Equal(expected, ((LocalCommerceOutcome)f.Apply(effect).Outcome!).Result);
        }
        async Task Reload()
        {
            f.Account = await LocalGmGameTests.ColdAccount(f);
            f.Assets = await f.ReadColdAssets(f.Account);
        }

        var command = Command(rows[0]);
        var altered = rows[0] with { BakalClear = rows[0].BakalClear! with { Anger = 5001 } };
        await Deliver(command with { BakalClear = null }, LocalCommerceStatus.LeaseLost);
        await Deliver(command with { PendingMail = rows[0] with { Account = "other" } }, LocalCommerceStatus.LeaseLost);
        await Deliver(Command(altered), LocalCommerceStatus.Rejected);
        string key = $"direct-reward:{flip.DeliveryKey}";
        var wrong = LocalReceiptChanges.Add(f.Assets, new(key, command.DirectRewardInput(), JsonSerializer.Serialize(altered.BakalClear)));
        await Check.ThrowsAsync<InvalidDataException>(() => cold.PreparePendingMailAsync(f.Account, f.Assets,
            f.Account.Selected!, wrong, command, null, default).AsTask());

        var before = f.Assets;
        var staged = await commerce.ExecuteAsync(command, f.Context, default);
        using (var rollback = staged.Prepared) Check.True(rollback is not null);
        await Reload();
        await f.ColdUnchanged(before);
        Check.Equal(1u, f.Account.Selected!.Gameplay.Quests.Active[objective.Id].Remaining.Single());
        Check.Equal(2, (await cold.ReadPendingMailAsync(f.Account.Account, hero.Id, default)).Length);
        await Deliver(command, LocalCommerceStatus.MailDelivered, write: true);
        await Reload();
        LocalBakalQuestRules.RequireCompleted(f.Account.Selected!, f.Assets, objective);
        var proof = f.Assets.Receipts[key];
        Check.Equal(flip.BakalClear, JsonSerializer.Deserialize<LocalBakalQuestClear>(proof.Result));
        using var result = JsonDocument.Parse(proof.Result);
        var item = result.RootElement.GetProperty("Expired").EnumerateArray().Single();
        Check.Equal(timed.TemplateId, item.GetProperty("TemplateId").GetUInt32());
        Check.Equal(expired.Attributes.ExpiresAt!.Value, item.GetProperty("Deadline").GetInt64());
        Check.True(f.Assets.Items.All(i => i.Template.TemplateId != timed.TemplateId));
        Check.Equal(3u, f.Assets.Items.Single(i => i.Template.TemplateId == LocalPlayerTradeTests.Stack.TemplateId).Count);
        Check.Equal(empty.DeliveryKey, (await cold.ReadPendingMailAsync(f.Account.Account, hero.Id, default)).Single().DeliveryKey);
        await Deliver(Command(rows[1]), LocalCommerceStatus.MailDelivered, write: true);
        await Reload();
        Check.Equal(key, f.Account.Selected!.Gameplay.Quests.Active[objective.Id].Receipts.Single());
        Check.Equal(empty.BakalClear, JsonSerializer.Deserialize<LocalBakalQuestClear>(f.Assets.Receipts[$"direct-reward:{empty.DeliveryKey}"].Result));
        var delivered = f.Assets;
        await cold.AppendPendingMailAsync([flip], default);
        await cold.AppendPendingMailAsync([empty], default);
        Check.True((await cold.ReadPendingMailAsync(f.Account.Account, hero.Id, default)).IsEmpty);
        await Deliver(command, LocalCommerceStatus.MailDelivered);
        await Deliver(Command(altered), LocalCommerceStatus.Rejected);
        await Deliver(Command(rows[1]), LocalCommerceStatus.MailDelivered);
        await f.ColdUnchanged(delivered);
    }
}
