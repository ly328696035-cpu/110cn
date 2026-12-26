using Serve100.Game;

namespace Serve100.Host;

internal static class Client110PendingMailDelivery
{
    internal static async ValueTask FlushAsync(IClient110PendingMailStore store, RouteContext context, ushort sequence, CancellationToken token,
        Func<LocalBakalQuestClear, bool>? canDeliverFlip = null)
    {
        var session = context.Session;
        var snapshot = session.Snapshot;
        if (!Client110PendingMail.Ready(snapshot, session.Id) ||
            snapshot.Get<LocalAccountSnapshot>() is not { Selected: { } character } account)
            return;
        var owner = LocalMailSelection.Capture(snapshot);
        var scope = new LocalCommerceOwnerScope(account.Account, account.OwnerGuid, account.Epoch, character.Id,
            snapshot.Get<LocalChannelState>()?.SelectionGeneration ?? 0);
        bool Current() => session.Snapshot is { } current && Client110PendingMail.Ready(current, session.Id)
            && scope.Matches(current.Get<LocalAccountSnapshot>(), current.Get<LocalChannelState>());

        var rows = await store.ReadPendingMailAsync(account.Account, character.Id, token);
        foreach (var row in rows)
        {
            if (!Current()) return;
            // Legion shares the mailbox. Only the Bakal coordinator knows when its cards can be granted.
            if (row.BakalClear is not null && canDeliverFlip?.Invoke(row.BakalClear) != true) continue;
            var before = session.Snapshot.Get<LocalAssetsSnapshot>();
            uint created = checked((uint)DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            var result = await session.SubmitAsync(new LocalSystemMailCommand(row.DeliveryKey, row.Draft, created, row.PreferDirectBag)
                { ExpectedScope = scope, PendingMail = row, BakalClear = row.BakalClear }, token);
            if (result.Outcome is not LocalCommerceOutcome { Result: LocalCommerceStatus.MailDelivered } outcome)
            {
                await context.RecordResultAsync("Client110RewardPending", $"{row.DeliveryKey}: {result.Outcome?.Status}");
                continue;
            }
            if (outcome.Apply && Current())
            {
                var replies = Client110AssetsSkillsModule.MailReplies(context, owner, outcome.Assets);
                await Client110LegionPreBakalModule.ProjectDirectRewardDeliveryAsync(replies, sequence, before, outcome, token);
            }
        }
    }
}
