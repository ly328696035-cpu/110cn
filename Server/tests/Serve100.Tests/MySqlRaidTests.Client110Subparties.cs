using System.Collections.Immutable;
using Serve100.Game;

namespace Serve100.Tests;

internal static partial class MySqlRaidTests
{
    // Use one synthetic threshold for both raids to isolate the effect of the counting scope.
    private sealed class SubpartyCatalog(StageProgram program) : ILocalRaidSourceRewardCatalog
    {
        private readonly RewardCatalog _inner = new(program);
        public LocalRaidRewardSource Get(byte type)
        {
            var source = _inner.Get(type);
            var phase = source.Phases[0] with
            {
                MinimumClears = 2,
                CountScope = type == 7 ? LocalRaidRewardCountScope.Cumulative : LocalRaidRewardCountScope.CurrentPhase
            };
            return source with { Phases = [phase, phase with { StageIndex = 1 }] };
        }
        public LocalGiftBoxDefinition GetBooster(uint id) => _inner.GetBooster(id);
    }

    private static async Task SubpartyRewards(bool ozma)
    {
        await using var f = await Fixture.Create(6, p => new SubpartyCatalog(p), twoStages: true, client110Raid: ozma ? (byte)7 : (byte)6);
        var runtime = await CommittedRewardRuntime(f);
        var members = f.Request.Members;
        Check.Equal(2, f.Request.Parties.Length);
        uint[] first = [2, 0, 1, 0, 2, 0];
        uint[] second = [2, 2, 1, 0, 0, 2];
        ImmutableDictionary<ushort, uint> Counts(uint[] clears) => members
            .Select((m, i) => (m.Identity.Uid, Count: clears[i])).ToImmutableDictionary(x => x.Uid, x => x.Count);
        var counters = runtime.Participation with { PhaseClears = runtime.Participation.PhaseClears.SetItem(0, Counts(first)) };
        var start = runtime.CompletedPhases[0] with { Participation = counters };
        runtime = runtime with { Participation = counters, CompletedPhases = runtime.CompletedPhases.SetItem(0, start) };
        using (var phase = await f.Store.PrepareSharedRaidCompletionAsync(new(runtime, 0), default)) phase.Commit();
        await ClaimPhase(f, members[0], runtime.RaidId, 0);

        var finalCounts = counters with { PhaseClears = counters.PhaseClears.Add(1, Counts(second)) };
        var final = start with
        {
            Participation = finalCounts,
            Stage = start.Stage with { Scope = start.Stage.Scope with { StageIndex = 1, PhaseGeneration = 2 } },
            CompletedAt = start.CompletedAt.AddMinutes(1)
        };
        runtime = runtime with { Participation = finalCounts, CompletedPhases = runtime.CompletedPhases.Add(1, final) };

        // A member in party two loses their old session after earning credit, before final settlement.
        var stale = (await Refresh(f, members[^1])).ExpectedAccount;
        LocalAccountSnapshot replacement;
        using (var login = await f.Store.PrepareLoginAsync(Guid.NewGuid(), stale.Account, default))
        { login.Commit(); replacement = login.Proposed; }
        using (var phase = await f.Store.PrepareSharedRaidCompletionAsync(new(runtime, 1), default)) phase.Commit();
        await Check.ThrowsAsync<LocalEntryLeaseException>(async () => { await f.Store.HasPendingRaidRewardAsync(stale, default); });
        using (var select = await f.Store.PrepareSaveAsync(replacement, replacement with
        {
            Phase = LocalEntryPhase.TownReady, Selected = replacement.Characters.Single(c => c.Id == members[^1].Identity.Uid)
        }, false, default)) { select.Commit(); replacement = select.Proposed; }

        for (int i = 0; i < members.Length; i++)
        {
            var account = i == members.Length - 1 ? replacement : (await Refresh(f, members[i])).ExpectedAccount;
            var expected = new List<byte>();
            if (i == 4) expected.Add(0); // Member zero already claimed phase zero.
            if (i is 0 or 1 or 5 || ozma && (i is 2 or 4)) expected.Add(1);
            var pending = await f.Store.ReadSharedRaidRewardsAsync(account, default);
            Check.Equal(expected.Count == 0 ? 0 : 1, pending.Length);
            if (expected.Count == 0) continue;
            Check.True(expected.SequenceEqual(LocalRaidRewardRules.PendingPhases(pending.Single())));
            var assets = await f.Store.ReadAssetsAsync(account, default);
            foreach (var stage in expected)
            {
                var entitlement = (await f.Store.ReadSharedRaidRewardsAsync(account, default)).Single();
                var claim = LocalRaidRewardRules.Claim(account, assets, entitlement, stage);
                using var write = await f.Store.PrepareSharedRaidRewardClaimAsync(claim, default);
                write.Commit();
                account = write.ProposedAccount;
                assets = write.ProposedAssets;
                Check.True(assets.Receipts[claim.ReceiptKey].Grants.Any(g => g.InstanceId != Guid.Empty));
            }
            Check.True(!await f.Store.HasPendingRaidRewardAsync(account, default));
        }
        using (var replay = await f.Store.PrepareSharedRaidCompletionAsync(new(runtime, 1), default))
        { Check.True(replay.Replay); replay.Commit(); }
        Check.Equal(0L, f.Scalar("SELECT COUNT(*) FROM local_raid_reward_entitlements WHERE pending=1"));
    }
}
