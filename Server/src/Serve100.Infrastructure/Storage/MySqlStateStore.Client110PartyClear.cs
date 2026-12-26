using Serve100.Game;

namespace Serve100.Infrastructure.Storage;

internal sealed partial class MySqlStateStore
{
    private Client110AttendanceEventCatalogData? _partyAttendance;
    private Client110GrowthSupportCatalogData? _partyGrowth;
    private Client110ChnWeeklyMissionCatalogData? _partyWeekly;

    internal void BindClient110PartyEvents(Client110AttendanceEventCatalogData? attendance,
        Client110GrowthSupportCatalogData? growth, Client110ChnWeeklyMissionCatalogData? weekly)
        => (_partyAttendance, _partyGrowth, _partyWeekly) = (attendance, growth, weekly);

    // The coordinator validated the same transition for the whole roster. Account
    // and character locks are already held in stable order by the outer write.
    private async Task<Client110PartyClearProgress?> PreparePartyClearAsync(MySqlWriteTransaction write,
        LocalGuildPartyDungeonMemberCommit? member, IPreparedLocalAssetsWrite prepared,
        DateTimeOffset now, CancellationToken token)
    {
        if (member is not { BeforeRun.DungeonCleared: false, NextRun.DungeonCleared: true }
            || member.BeforeRun.RunId == Guid.Empty || member.BeforeRun.RunId != member.NextRun.RunId
            || member.NextRun.Definition is not { Id: > 0 } dungeon
            || (_partyAttendance is null && _partyGrowth is null && _partyWeekly is null))
            return null;

        var account = prepared.ProposedAccount;
        var assets = prepared.ProposedAssets;
        var character = account.Selected ?? throw new LocalEntryLeaseException();
        if (character.Id != member.NextRun.CharacterId || character.Id != member.BeforeRun.CharacterId)
            throw new LocalEntryLeaseException();

        Client110AttendanceEventsState? attendance = null;
        if (_partyAttendance is { Weekly2208: { } cfg } attendanceCatalog && character.Level >= cfg.MinLevel)
        {
            string key = AttendanceEventsAccountKey(account.Account);
            var previous = await ReadAttendanceEventsValueAsync(write.Connection, write.Transaction, key, token);
            var plan = Client110AttendanceEventsRules.Plan(account, assets, previous,
                new(0, Client110AttendanceOperation.Weekly2208DungeonClear), attendanceCatalog, null, null, now);
            if (!Client110AttendanceEventsRules.SameState(plan.Previous, plan.Next))
            {
                attendance = plan.Next;
                await SaveAttendanceEventsValueAsync(write, key, attendance, token);
            }
        }

        Client110GrowthSupportState? growth = null;
        if (_partyGrowth is { SongOfBlade851: not null } growthCatalog
            && !Client110GrowthSupportRules.LegionAndRaidManagedDungeonIds.Contains(dungeon.Id))
        {
            string key = GrowthSupportAccountKey(account.Account);
            var previous = await ReadGrowthSupportValueAsync(write.Connection, write.Transaction, key, token);
            if (previous?.SongOfBlade851.FindCharacter(character.Id) is not null)
            {
                var clear = new Client110GrowthSupportCommand(0, Client110GrowthSupportOperation.SongOfBlade851GameplayProgress,
                    ProgressKind: Client110GrowthProgressKind.DungeonClear, ProgressTargetId: dungeon.Id, ProgressDelta: 1);
                var after = Client110GrowthSupportRules.Plan(account, assets, previous, clear, growthCatalog, null, now);
                var kills = clear with { ProgressKind = Client110GrowthProgressKind.MonsterKill, ProgressDelta = 15 };
                var next = Client110GrowthSupportRules.Plan(account, assets, after.Next, kills, growthCatalog, null, now);
                if (after.AssetsChanged || after.MailDelivered || next.AssetsChanged || next.MailDelivered)
                    throw new InvalidDataException("Party mission progress cannot grant assets");
                if (!Client110GrowthSupportRules.SameState(previous, next.Next))
                {
                    growth = next.Next;
                    await SaveGrowthSupportValueAsync(write, key, growth, token);
                }
            }
        }

        Client110ChnWeeklyMissionState? weekly = null;
        if (_partyWeekly is { IsEnabled: true } weeklyCatalog)
        {
            string key = ChnWeeklyMissionAccountKey(account.Account);
            var previous = await ReadChnWeeklyMissionValueAsync(write.Connection, write.Transaction, key, token);
            if (previous is not null && previous.WeeklyCycleId <= Client110ChnWeeklyMissionRules.ComputeWeeklyCycleId(now)
                && previous.FindCharacter(character.Id) is { IsRewarded: false })
            {
                var request = Client110ChnWeeklyMissionRules.DungeonClear(0, member.NextRun);
                var (plan, reason, _) = Client110ChnWeeklyMissionRules.Plan(request, account, assets, previous, weeklyCatalog, null, now);
                if (plan is null) throw new InvalidDataException(reason);
                if (!Client110ChnWeeklyMissionRules.SameState(previous, plan.Next))
                {
                    weekly = plan.Next;
                    await SaveChnWeeklyMissionValueAsync(write, key, weekly, token);
                }
            }
        }
        return new(attendance, growth, weekly);
    }
}
