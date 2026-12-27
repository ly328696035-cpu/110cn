using System.Collections.Immutable;
using Serve100.Game;
using Serve100.Protocol;

namespace Serve100.Host;

public static partial class Client110BakalRaidModule
{
    public sealed partial class Client110BakalRaidCoordinator
    {
        // Internal only. During issuance peers still see a running raid, but combat
        // cannot change the captured eligibility, cards, or clear conditions.
        private const byte RaidStateSettling = byte.MaxValue;
        private readonly Dictionary<uint, BakalSettlement> _settlements = [];

        private enum SettlementKind { Clear, Failure, AdmissionRollback }

        private sealed class BakalSettlement(BakalRaidInstance raid, BakalCardCompletion? completion,
            List<(ushort Opcode, byte[] Body)> notices, bool waitForMovie)
        {
            public BakalRaidInstance Raid { get; } = raid;
            public SettlementKind Kind { get; init; } = SettlementKind.Clear;
            public uint FailureSeconds { get; init; }
            public string? FailureReason { get; init; }
            public Dictionary<Guid, ushort> FailurePartyWires { get; set; } = [];
            public uint Epoch { get; } = raid.RunEpoch;
            public BakalCardCompletion? Completion { get; } = completion;
            public List<(ushort Opcode, byte[] Body)> Notices { get; } = notices;
            public bool WaitForMovie { get; } = waitForMovie;
            public List<(ushort Opcode, byte[] Body)>? Replay { get; set; }
            public List<(string Account, ushort Id, Client110LegionRewardGrant Grant)> Grants { get; } = [];
            public ImmutableArray<Client110PendingMail> Rows { get; set; }
            public bool Deferred { get; set; }
        }

        private static Client110LegionRewardGrant RefundTicket(string key, uint ticketId, bool rollback)
            => new(DeliveryKey: key, ContentCode: "bakal-retry-ticket", MailSender: "联合军司令伊列娜",
                MailTitle: rollback ? "巴卡尔攻坚战入场券退还" : "巴卡尔攻坚战重试入场券返还",
                MailBody: rollback ? "本次未能开启攻坚战，现已退还您的「不灭之火花意志」。"
                    : "本次巴卡尔攻坚战未能通关，现已返还您的入场道具「不灭之火花意志」。",
                Gold: 0, Items: [(ticketId, 1u)]);

        private BakalSettlement PlanFailureLocked(BakalRaidInstance raid, List<(ushort Opcode, byte[] Body)> outbound,
            long now, string? reason = null)
        {
            var plan = new BakalSettlement(raid, null, outbound, false)
            {
                Kind = SettlementKind.Failure,
                FailureSeconds = (uint)Math.Clamp(now - raid.StartedAtUnixSec, 1, _options.RaidDurationSeconds),
                FailureReason = reason
            };
            foreach (var (account, id, ticket) in raid.ChargedTicketMembers)
                if (ticket != 0)
                    plan.Grants.Add((account, id, RefundTicket(
                        $"bakal:retry-ticket:{raid.WireRaidId}:{raid.AdmissionId:N}:{id}", ticket, rollback: false)));
            _settlements.Add(raid.WireRaidId, plan);
            raid.StateRaw = RaidStateSettling;
            raid.StopWaveLoop();
            return plan;
        }

        private void CompleteFailureLocked(BakalSettlement plan)
        {
            var raid = plan.Raid;
            plan.FailurePartyWires = CaptureMemberPartyWireIdsLocked(raid);
            raid.StateRaw = RaidStateRecruiting;
            raid.DisconnectedSlots.Clear();
            raid.PalaceEnteredOnce = false;
            foreach (var m in raid.Members)
            {
                m.ClearedDungeonCount = 0;
                m.PalaceRetryAvailableUnixSec = 0;
            }
            foreach (var p in raid.Parties)
            {
                p.ActiveDungeonId = 0;
                p.ResetCreatedRoomsForRun(Guid.Empty, null, []);
                p.CurrentLocation = Client110BakalRaidPackets.MainBaseLocationId;
                p.PalaceEnteredUnixSec = 0;
            }
            if (raid.Members.Count == 0)
                return;

            var outbound = plan.Notices;
            outbound.Add((Client110BakalRaidPackets.ResultNoticeOpcode,
                Client110BakalRaidPackets.Result110(LocalRaidStagePackets.ResultFailure, phaseIndexRaw: 1, clearSeconds: plan.FailureSeconds)));
            outbound.Add((Client110BakalRaidPackets.StateNoticeOpcode,
                Client110BakalRaidPackets.State(RaidStateRecruiting, 0)));
            outbound.Add((Client110BakalRaidPackets.RaidChangedNoticeOpcode,
                Client110BakalRaidPackets.RaidChanged110Metadata(BuildMetadata110(raid))));
            outbound.Add((Client110BakalRaidPackets.RaidChangedNoticeOpcode,
                Client110BakalRaidPackets.RaidChanged110Members(raid.WireRaidId, BuildMembers110(raid))));
            if (plan.FailureReason is { } reason)
                outbound.Add((LocalServerNoticePackets.Opcode, LocalServerNoticePackets.Announcement(reason)));
        }

        private async ValueTask<bool> FinishFailureAsync(BakalSettlement plan, RouteContext reference,
            ushort sequence, CancellationToken token, bool background = false)
        {
            if (!await IssueSettlementAsync(plan.Raid.WireRaidId, reference)) return false;
            var sessions = plan.FailurePartyWires.Keys.ToList();
            var anchor = sessions.Contains(reference.Session.Id) && reference.Session.Snapshot.Active ? reference
                : sessions.Select(sid => reference.OnlinePeer(sid)).FirstOrDefault(p => p?.Session.Snapshot.Active == true);
            if (anchor is null) return true;
            if (anchor != reference) sequence = 0;
            // Publish to the rest of the raid independently of the last voter.
            // A broken direct reply still propagates, but must not strand the other parties.
            BroadcastBatchToMembers(anchor, sessions, plan.Notices);
            sessions.Remove(anchor.Session.Id);
            try
            {
                if (background && anchor.TrySendBatch is not null)
                {
                    var frames = plan.Notices.Select(n => EncodeNotice(n.Opcode, 0, n.Body)).ToArray();
                    anchor.TrySendBatchChunked(frames, () => anchor.Session.Snapshot.Active);
                }
                else
                    foreach (var (opcode, body) in plan.Notices)
                        await SendNoticeAsync(anchor, opcode, sequence, body, token);
                sessions.Add(anchor.Session.Id);
            }
            finally
            {
                if (sessions.Count > 0)
                    await ReturnAllRaidMembersToCampAsync(anchor, sessions, Client110BakalRaidPackets.WaitingAreaId, sequence,
                        flushRewards: true, CancellationToken.None, teleportAllToCamp: true, sendForceCleanup: true,
                        removePartyWireIds: plan.FailurePartyWires, forceUsePeerBatch: background);
            }
            return true;
        }

        // Run and ticket outcomes belong to the whole group. The initiating session
        // and the wave clock can both stop while the frozen batch is being issued.
        private async ValueTask<bool> IssueSettlementAsync(uint id, RouteContext reference)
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
                        var templates = _itemTemplates ?? throw new InvalidDataException("Missing Bakal reward templates");
                        var rows = ImmutableArray.CreateBuilder<Client110PendingMail>(plan.Grants.Count);
                        foreach (var (account, characterId, grant) in plan.Grants)
                        {
                            var draft = await PrepareRewardDraftAsync(reference, grant, templates)
                                ?? throw new InvalidDataException($"Incomplete Bakal reward {grant.DeliveryKey}");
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
                    await RecordAuctionDiagnosticAsync(reference,
                        plan.Kind == SettlementKind.Clear ? "Client110BakalClearDeferred" : "Client110BakalRefundDeferred",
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
                if (plan.Kind == SettlementKind.AdmissionRollback)
                {
                    raid.PendingAdmissionId = Guid.Empty;
                    return true;
                }
                if (!current) return false;
                raid.ChargedTicketMembers.Clear();
                if (plan.Kind == SettlementKind.Failure)
                {
                    CompleteFailureLocked(plan);
                    return true;
                }
                raid.StateRaw = RaidStateCleared;
                raid.CardCompletion = plan.Completion;
                raid.CachedClearResultReplayNotices = plan.Replay;
                if (plan.Completion is null)
                    AppendAuctionOpeningNoticesLocked(raid, plan.Notices, plan.WaitForMovie, _options.AuctionInitialGraceSeconds);
                return true;
            }
        }

        // A repeat event can only finish its own kind of settlement. Town entry can
        // recover any outstanding grant for the selected recipient, even after leaving.
        private async ValueTask<bool?> ResumeDeferredSettlementAsync(RouteContext peer, ushort sequence,
            CancellationToken token, SettlementKind? kind = null)
        {
            BakalSettlement? plan;
            lock (_gate)
            {
                if (_settlements.Count == 0) return null;
                if (kind is null)
                {
                    if (!IsTownReadyForMail(peer) || peer.Session.Snapshot.Get<LocalAccountSnapshot>() is not { Selected: { } ch } account)
                        return null;
                    plan = _settlements.Values.FirstOrDefault(p => p.Deferred &&
                        p.Grants.Any(g => g.Account == account.Account && g.Id == ch.Id));
                }
                else
                    plan = TryFindSessionRaidLocked(peer.Session.Id, out var active)
                        ? _settlements.GetValueOrDefault(active.WireRaidId) : null;
                if (plan is null || !plan.Deferred || kind.HasValue && kind != plan.Kind) return null;
                plan.Deferred = false;
            }
            uint id = plan.Raid.WireRaidId;
            if (plan.Kind == SettlementKind.Failure)
                return await FinishFailureAsync(plan, peer, sequence, token);
            if (!await IssueSettlementAsync(id, peer)) return false;
            if (plan.Kind == SettlementKind.AdmissionRollback)
            {
                BakalMemberRecord[] members;
                lock (_gate) members = [.. plan.Raid.Members];
                var owners = plan.Grants.Select(g => (g.Account, g.Id)).ToHashSet();
                foreach (var target in ReadyRewardRecipients(peer, owners, members))
                {
                    // The town/owner caller already flushes its own mailbox on return.
                    if (kind is null && target.Session == peer.Session) continue;
                    await FlushPersistedMailAsync(target, target.Session == peer.Session ? sequence : (ushort)0,
                        CancellationToken.None, resumeSettlement: false);
                }
                return true;
            }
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
                return (!_settlements.TryGetValue(clear.RaidId, out var plan) || plan.Kind != SettlementKind.Clear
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
