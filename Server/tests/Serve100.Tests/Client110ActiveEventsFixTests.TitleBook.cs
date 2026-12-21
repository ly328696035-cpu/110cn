using System.Collections.Immutable;
using Serve100.Game;
using Serve100.Host;
using Serve100.Protocol;

namespace Serve100.Tests;

internal static partial class Client110ActiveEventsFixTests
{

    private static async Task TitleAppearance(bool worn)
    {
        var store = new Client110BakalRaidTests.InMemoryBakalMailStore();
        await using var session = new GameSession(8, new LocalTitleBookExecutor(store, new SeedStateExecutor()));
        var title = worn ? BookTitle() with { Location = 3, Slot = 13 } : BookTitle();
        var (account, assets) = MakeTownAccountAndAssets(session.Id, "cloud:9103", 103, "TitleHero", "TitleAdv", [title]);
        store.Seed(account, assets);
        await session.SubmitAsync(new SeedStateCommand(account, assets));
        var frames = new List<WirePacket>();
        var context = new RouteContext(session, (frame, _) =>
        {
            frames.Add(PacketCodec.Decode(frame, TransportKind.Game, PacketDirection.ServerToClient));
            return ValueTask.CompletedTask;
        }, (_, _) => ValueTask.CompletedTask) { Client110Bridge = true };
        var routes = new Client110TitleBookModule().Routes().ToDictionary(pair => pair.Key.Opcode, pair => pair.Value);
        foreach (ushort opcode in new ushort[] { 404, 405 })
        {
            frames.Clear();
            var body = new PacketWriter(20).U32(title.Location).U32(title.Slot).U32(490001).U32(0).U32(2).Bytes();
            await routes[opcode].HandleAsync(new(TransportKind.Game, PacketDirection.ClientToServer, 1, opcode, 3, false, body, []),
                context, default);
            Check.Equal(opcode, frames[0].Opcode);
            Check.Equal((byte)1, frames[0].Body[0]);
            Check.Equal(worn ? 2 : 1, frames.Count);
            if (worn)
            {
                Check.Equal((ushort)2, frames[1].Opcode);
                Check.Equal((byte)0, frames[1].Body[0]);
                Check.Equal(opcode == 405, store.Account.Selected!.Worn.Any(i => i.InstanceId == title.InstanceId));
            }
        }
    }

    private static Task TitleDeadline(bool suppressed)
    {
        var item = BookTitle();
        item = item with { Attributes = item.Attributes with { ExpiresAt = 1700000000 } };
        bool before = LocalFixedExpirationPolicy.DisableAllItemExpirations;
        try
        {
            LocalFixedExpirationPolicy.DisableAllItemExpirations = suppressed;
            var row = Client110TitleBookModule.ToWireItem(new(1, 4, item));
            Check.Equal(suppressed ? uint.MaxValue : 1700000000u, row.ExpireTime);
        }
        finally { LocalFixedExpirationPolicy.DisableAllItemExpirations = before; }
        return Task.CompletedTask;
    }

    private static async Task TitlePlacement(bool pending)
    {
        var (account, assets) = InBook(BookTitle());
        var store = new Client110BakalRaidTests.InMemoryBakalMailStore();
        store.Seed(account, assets);
        var executor = new LocalTitleBookExecutor(store, new FoundationExecutor());
        var channel = pending ? new LocalChannelState(LocalChannelKind.Oculus) { PendingPlacement = true }
            : new LocalChannelState(LocalChannelKind.Town, true);
        var context = new CommandContext(account.OwnerGuid, new(true, 0, null,
            new IModuleState[] { account, assets, channel }.ToImmutableDictionary(s => s.GetType())));
        var effect = await executor.ExecuteAsync(EquipTitle, context, default);
        using var prepared = effect.Prepared;
        if (pending)
        {
            Check.True(prepared is null);
            Check.True(effect.Outcome is LocalTitleBookOutcome { Result: LocalTitleBookStatus.Rejected });
        }
        else
            Check.True(prepared is not null && prepared.Commit() is null);
    }

    private static async Task LastCloneExpiry(bool expires)
    {
        long now = 1900000000;
        var (account, assets) = InBook(BookTitle());
        var copy = BookTitle();
        copy = copy with { Attributes = copy.Attributes with { ExpiresAt = now + (expires ? 1 : 2) } };
        var hero = account.Selected!;
        var book = new LocalTitleBookState(hero.Gameplay.TitleBook!.Entries.Add(new(1, 2, copy)));
        hero = hero with { Gameplay = hero.Gameplay with { TitleBook = book, CloneTitleId = 490001 } };
        account = account with { Selected = hero, Characters = [hero] };
        var store = new Client110BakalRaidTests.InMemoryBakalMailStore();
        store.Seed(account, assets);
        var executor = new LocalTitleBookExecutor(store, new FoundationExecutor(), () => DateTimeOffset.FromUnixTimeSeconds(now));
        var context = new CommandContext(account.OwnerGuid, new(true, 0, null,
            new IModuleState[] { account, assets }.ToImmutableDictionary(s => s.GetType())));
        var effect = await executor.ExecuteAsync(EquipTitle, context, default);
        using var prepared = effect.Prepared ?? throw new InvalidOperationException("Missing title write");
        ++now;
        Check.Equal(expires, prepared.Commit() is not null);
        Check.Equal(expires ? 2 : 1, store.Account.Selected!.Gameplay.TitleBook!.Entries.Length);
        Check.Equal(490001u, LocalTitleBookRules.Display(store.Account.Selected!, now));
    }
}
