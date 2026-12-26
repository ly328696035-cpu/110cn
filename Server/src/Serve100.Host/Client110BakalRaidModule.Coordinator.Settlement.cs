using System.Collections.Immutable;
using Serve100.Game;

namespace Serve100.Host;

public static partial class Client110BakalRaidModule
{
    public sealed partial class Client110BakalRaidCoordinator
    {
        // Internal only. During issuance peers still see a running raid, but combat
        // cannot change the captured eligibility, cards, or clear conditions.
        private const byte RaidStateSettling = byte.MaxValue;
        private readonly Dictionary<uint, BakalSettlement> _settlements = [];

        private sealed class BakalSettlement(BakalRaidInstance raid, BakalCardCompletion? completion,
            List<(ushort Opcode, byte[] Body)> notices, bool waitForMovie)
        {
            public BakalRaidInstance Raid { get; } = raid;
            public uint Epoch { get; } = raid.RunEpoch;
            public BakalCardCompletion? Completion { get; } = completion;
            public List<(ushort Opcode, byte[] Body)> Notices { get; } = notices;
            public bool WaitForMovie { get; } = waitForMovie;
            public List<(ushort Opcode, byte[] Body)>? Replay { get; set; }
            public List<(string Account, ushort Id, Client110LegionRewardGrant Grant)> Grants { get; } = [];
            public ImmutableArray<Client110PendingMail> Rows { get; set; }
            public bool Deferred { get; set; }
        }

        // A completed kill belongs to the party. Losing the initiating session or
        // stopping the wave timer must not cancel the party's transaction.
        private async ValueTask<bool> IssueRaidClearAsync(uint id, RouteContext reference)
        {
            BakalSettlement plan;
            lock (_gate) plan = _settlements[id];
            var raid = plan.Raid;
            if (PendingMail is { } store && plan.Grants.Count != 0)
            {
                try
                {
                    if (plan.Rows.IsDefault)
                    {
                        var templates = _itemTemplates ?? throw new InvalidDataException("Missing Bakal flip templates");
                        var rows = ImmutableArray.CreateBuilder<Client110PendingMail>(plan.Grants.Count);
                        foreach (var (account, characterId, grant) in plan.Grants)
                        {
                            var draft = await PrepareRewardDraftAsync(reference, grant, templates)
                                ?? throw new InvalidDataException($"Incomplete Bakal flip {grant.DeliveryKey}");
                            rows.Add(new Client110PendingMail(account, characterId, grant.DeliveryKey, draft, PreferDirectBag: true)
                                { BakalClear = grant.BakalClear }.Freeze());
                        }
                        plan.Rows = rows.MoveToImmutable();
                    }
                    await store.AppendPendingMailAsync(plan.Rows, CancellationToken.None);
                }
                catch (Exception error)
                {
                    // Even if COMMIT succeeded, only the identical frozen batch may resolve it.
                    lock (_gate) plan.Deferred = true;
                    await RecordAuctionDiagnosticAsync(reference, "Client110BakalClearDeferred",
                        $"raid={id}; epoch={plan.Epoch}; error={error.GetType().Name}");
                    return false;
                }
            }

            lock (_gate)
            {
                _settlements.Remove(id);
                bool current = _raidsByWireId.GetValueOrDefault(id) == raid && raid.RunEpoch == plan.Epoch
                    && raid.StateRaw == RaidStateSettling;
                foreach (var (account, characterId, grant) in plan.Grants)
                {
                    if (current && plan.Completion is { } movie && !_enqueuedDeliveryKeys.Contains(grant.DeliveryKey))
                        _pendingFlipRewardPresentations.Add(grant.DeliveryKey, new(raid, movie, (account, characterId)));
                    if (PendingMail is null)
                        EnqueueRewardLocked(account, characterId, grant);
                }
                if (!current) return false;
                raid.ChargedTicketMembers.Clear();
                raid.StateRaw = RaidStateCleared;
                raid.CardCompletion = plan.Completion;
                raid.CachedClearResultReplayNotices = plan.Replay;
                if (plan.Completion is null)
                    AppendAuctionOpeningNoticesLocked(raid, plan.Notices, plan.WaitForMovie, _options.AuctionInitialGraceSeconds);
                return true;
            }
        }

        // Reconcile a failed/unknown issuance on a new final-clear event or owner
        // return. Never rerun kill accounting, reward draws or the combat clock.
        private async ValueTask<bool?> ResumeDeferredClearAsync(RouteContext peer, ushort sequence, CancellationToken token, bool forRecipient)
        {
            BakalSettlement? plan;
            lock (_gate)
            {
                if (_settlements.Count == 0) return null;
                if (forRecipient)
                {
                    if (!IsTownReadyForMail(peer) || peer.Session.Snapshot.Get<LocalAccountSnapshot>() is not { Selected: { } ch } account)
                        return null;
                    plan = _settlements.Values.FirstOrDefault(p => p.Deferred &&
                        p.Grants.Any(g => g.Account == account.Account && g.Id == ch.Id));
                }
                else
                    plan = TryFindSessionRaidLocked(peer.Session.Id, out var active)
                        ? _settlements.GetValueOrDefault(active.WireRaidId) : null;
                if (plan is null || !plan.Deferred) return null;
                plan.Deferred = false;
            }
            uint id = plan.Raid.WireRaidId;
            if (!await IssueRaidClearAsync(id, peer)) return false;
            List<Guid> sessions;
            lock (_gate) sessions = plan.Raid.Members.Select(member => member.SessionId).ToList();
            var anchor = sessions.Select(sid => ResolveOnlineMemberContext(peer, sid)).FirstOrDefault(p => p is not null);
            if (anchor is null) return true;
            return await FinishDungeonClearBroadcastAsync(anchor, anchor == peer ? sequence : (ushort)0, plan.Notices,
                sessions, true, id, null, true, token, teleportAllToCamp: _options.EndRaidOnPalaceClear);
        }

        private bool CanDeliverFlip(LocalBakalQuestClear clear)
        {
            lock (_gate)
                return (!_settlements.TryGetValue(clear.RaidId, out var plan)
                    || plan.Raid.StartedAtUnixSec != clear.StartedAtUnixSec) && CanDeliverFlipLocked(clear.DeliveryKey);
        }

        private bool CanDeliverFlipLocked(string key)
        {
            if (!_pendingFlipRewardPresentations.TryGetValue(key, out var pending)) return true;
            if (_raidsByWireId.GetValueOrDefault(pending.Raid.WireRaidId) == pending.Raid
                && pending.Raid.StateRaw == RaidStateCleared
                && (pending.Raid.CardCompletion is null || pending.Raid.CardCompletion == pending.Completion))
                return false;
            _pendingFlipRewardPresentations.Remove(key);
            return true;
        }
    }
}
