using System.Collections.Immutable;
using System.Text.Json;
using Serve100.Game;

namespace Serve100.Tests;

internal static class Client110WorldAccessTests
{
    public static IEnumerable<(string, Func<Task>)> Cases()
    {
        yield return ("110CN world map requires a current designation even at level 110", Designation);
        yield return ("110CN world map recognizes committed target-level capsules across town saves", Capsules);
        yield return ("110CN world map rejects malformed, pending and unrelated progression receipts", InvalidReceipts);
    }

    private static LocalAccountSnapshot Account(byte level = 110)
    {
        var character = new LocalCharacter(7, 0, "Test", 0, level, 1, 12, new(ImmutableDictionary<string, long>.Empty),
            39, 0, 1263, 455, 5, 0, new string('A', 64))
        {
            Gameplay = LocalGameplayProfile.Empty with { Initialized = true }
        };
        return new(LocalAccountSnapshot.LocalAccount, Guid.NewGuid(), 2, LocalEntryPhase.TownReady, [character], character);
    }

    private static SessionSnapshot Snapshot(LocalAccountSnapshot account, params IModuleState[] additional) =>
        new(true, 1, null, additional.Prepend<IModuleState>(account).ToImmutableDictionary(state => state.GetType()));

    private static Task Designation()
    {
        foreach (byte level in new byte[] { 30, 100, 109, 110 })
        {
            var account = Account(level);
            var actor = account.Selected!;
            var roster = new Client110AccelerationRoster(account.Account, account.OwnerGuid, account.Epoch, [actor.Id]);
            var snapshot = Snapshot(account, roster);
            Check.True(Client110WorldAccess.Eligible(snapshot, actor));
            Check.Equal(level < 110, Client110AccelerationRoster.Enabled(snapshot, account, actor.Id));
            Check.True(!Client110WorldAccess.Eligible(Snapshot(account), actor with { Client110LevelAcceleration = true }));
            Check.True(!Client110WorldAccess.Eligible(snapshot with { Active = false }, actor));
            Check.True(!Client110WorldAccess.Eligible(snapshot, actor with { Id = 8 }));
            Check.True(!Client110WorldAccess.Eligible(snapshot, actor with { Revision = 11 }));
            foreach (var other in new[] { roster with { Account = "cloud:8" }, roster with { Owner = Guid.NewGuid() },
                roster with { Epoch = 1 }, roster with { CharacterIds = [8] }, roster with { CharacterIds = [] } })
                Check.True(!Client110WorldAccess.Eligible(Snapshot(account, other), actor));
            foreach (var other in new[] { account with { Selected = null }, account with { Phase = LocalEntryPhase.Exited },
                account with { Selected = actor with { Gameplay = LocalGameplayProfile.Empty } },
                account with { OwnerGuid = Guid.Empty }, account with { Account = "" } })
                Check.True(!Client110WorldAccess.Eligible(Snapshot(other, roster), actor));
        }
        return Task.CompletedTask;
    }

    // Match LocalLevel100CapsuleExecutor's durable JSON, independently of the reader.
    private static LocalRewardReceipt Capsule(byte target = 100, long revision = 4, ushort slot = 65)
    {
        Guid source = Guid.NewGuid();
        var use = new LocalLevel100CapsuleCommand(slot, 0, 0, 193, 1, 0, 27);
        return new($"level100-capsule:{source:N}:{revision}",
            JsonSerializer.Serialize(new { Request = use, Source = source, Template = 490016725u, Hash = new string('A', 64), Target = target }),
            JsonSerializer.Serialize(new { Version = 1, Level = target, Experience = 3849658345UL, Sp = 101, Tp = 23, Grow = 1 }),
            revision);
    }

    private static LocalAssetsSnapshot Assets(LocalAccountSnapshot account, LocalRewardReceipt receipt) =>
        new LocalAssetsSnapshot(account.OwnerGuid, account.Epoch, account.Selected!.Id, 12, [])
        { Receipts = ImmutableDictionary<string, LocalRewardReceipt>.Empty.Add(receipt.Key, receipt) };

    private static Task Capsules()
    {
        var account = Account();
        var actor = account.Selected!;
        foreach (var receipt in new[] { Capsule(), Capsule(110, 12, 3), Capsule(85, 9, 120) })
        {
            var assets = Assets(account, receipt);
            foreach (var phase in new[] { LocalEntryPhase.Selected, LocalEntryPhase.TownLoading, LocalEntryPhase.TownReady })
                Check.True(Client110WorldAccess.Eligible(Snapshot(account with { Phase = phase }, assets), actor));
            foreach (var other in new[] { assets with { CharacterId = 8 }, assets with { Epoch = 1 },
                assets with { Owner = Guid.NewGuid() }, assets with { Revision = 13 }, assets with { Revision = 3 } })
                Check.True(!Client110WorldAccess.Eligible(Snapshot(account, other), actor));
            var reconnected = account with { OwnerGuid = Guid.NewGuid(), Epoch = 3 };
            Check.True(!Client110WorldAccess.Eligible(Snapshot(reconnected, assets), actor));
            var loaded = assets with { Owner = reconnected.OwnerGuid, Epoch = 3, Revision = receipt.Revision };
            Check.True(Client110WorldAccess.Eligible(Snapshot(reconnected, loaded), actor));
        }
        return Task.CompletedTask;
    }

    private static Task InvalidReceipts()
    {
        var account = Account();
        var actor = account.Selected!;
        var good = Capsule();
        foreach (var invalid in new[]
        {
            good with { Key = "gm:" + Guid.NewGuid().ToString("N") }, good with { Key = "level-ticket:1" },
            good with { Key = $"level100-capsule:{Guid.NewGuid():N}:4" }, good with { Revision = 5 },
            Capsule(100, 0), Capsule(100, 13), Capsule(111), Capsule(100, 4, 9),
            good with { Input = "{" }, good with { Result = "{}" }, good with { Result = "null" },
            good with { Input = good.Input.Replace("\"Action\":193", "\"Action\":39", StringComparison.Ordinal) },
            good with { Input = good.Input.Replace("\"Target\":100", "\"Target\":110", StringComparison.Ordinal) },
            good with { Result = good.Result.Replace("\"Version\":1", "\"Version\":1,\"Version\":1", StringComparison.Ordinal) }
        })
            Check.True(!Client110WorldAccess.Eligible(Snapshot(account, Assets(account, invalid)), actor));
        var assets = Assets(account, good);
        var renamed = assets with { Receipts = assets.Receipts.SetItem(good.Key, good with { Key = "unrelated" }) };
        Check.True(!Client110WorldAccess.Eligible(Snapshot(account, renamed), actor));
        var broken = Capsule(85, 3) with { Input = "{" };
        var mixed = assets with { Receipts = assets.Receipts.Add(broken.Key, broken) };
        Check.True(Client110WorldAccess.Eligible(Snapshot(account, mixed), actor));
        return Task.CompletedTask;
    }
}
