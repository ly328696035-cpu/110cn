using Serve100.Game;

namespace Serve100.Infrastructure.Storage;

internal sealed partial class MySqlStateStore
{
    private Client110AttendanceEventCatalogData? _partyAttendance;
    private Client110GrowthSupportCatalogData? _activeGrowth;
    private bool _client110PartyEnabled;

    internal void BindClient110PartyEvents(Client110AttendanceEventCatalogData? attendance,
        Client110GrowthSupportCatalogData? growth, Client110ChnWeeklyMissionCatalogData? weekly)
    {
        _client110PartyEnabled = true;
        (_partyAttendance, _activeGrowth, _client110WeeklyMissions) = (attendance, growth, weekly);
    }

    // The coordinator validated the same transition for the whole roster. Account
    // and character locks are already held in stable order by the outer write.
    private async Task<Client110PartyClearProgress?> PreparePartyClearAsync(MySqlWriteTransaction write,
        LocalGuildPartyDungeonMemberCommit? member, IPreparedLocalAssetsWrite prepared,
        DateTimeOffset now, CancellationToken token)
    {
        if (member is not { BeforeRun.DungeonCleared: false, NextRun.DungeonCleared: true }
            || member.BeforeRun.RunId == Guid.Empty || member.BeforeRun.RunId != member.NextRun.RunId
            || member.NextRun.Definition is not { Id: > 0 } dungeon
            || (_partyAttendance is null && _activeGrowth is null && _client110WeeklyMissions is null))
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

        var growth = await RecordBladeProgressAsync(write, account, assets, dungeon.Id,
            Client110GrowthProgressKind.DungeonClear, 1, now, token);

        var weekly = await RecordWeeklyClearAsync(write, account.Account, character.Id, character.Name,
            Client110ChnWeeklyMissionRules.DungeonClear(0, member.NextRun), now, token);
        return new(attendance, growth, weekly);
    }
}
