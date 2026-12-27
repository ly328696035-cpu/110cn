using Serve100.Game;
using Serve100.Host;
using Serve100.Infrastructure.Resources;
using Serve100.Protocol;

namespace Serve100.Tests;

internal static class Client110TitleImprintHandlerTests
{
    public static IEnumerable<(string, Func<Task>)> FullCases()
    {
        if (Environment.GetEnvironmentVariable("DNF110_PVF_PATH") is { Length: > 0 } pvf
            && Environment.GetEnvironmentVariable("DNF110_PROFILE_PATH") is { Length: > 0 } profile)
        {
            yield return ("110CN C338 Host MySQL title imprint rejects stale input and replays the committed bag",
                () => Run(pvf, profile, 490714328, 400330549, 400330557, 3));
            yield return ("110CN C338 Host MySQL unsealed awakening upgrade charges ten fragments once",
                () => Run(pvf, profile, 490712339, 400330463, 400330464, 3));
            yield return ("110CN C338 Host MySQL adventure title conversion consumes only the voucher",
                () => Run(pvf, profile, 490707779, 400330320, 400330321, 13));
        }
    }

    private sealed class Bootstrap(LocalPetEvolutionCatalog catalog) : ICommandExecutor
    {
        public QuestCinematicTests.Fixture Fixture { get; set; } = null!;
        public ValueTask<CommandEffect> ExecuteAsync(SessionCommand command, CommandContext context, CancellationToken token)
            => command is ObserveFrameCommand { Name: "TitleImprintBootstrap" }
                ? ValueTask.FromResult(new CommandEffect("TitleImprintBootstrap",
                    new LocalSocialOutcome("Seeded", [Fixture.Account, Fixture.Assets, Fixture.Replay])))
                : new LocalPetEvolutionExecutor(Fixture.AssetsStore, catalog, Fixture.Executor()).ExecuteAsync(command, context, token);
    }

    private static async Task Run(string pvf, string profile, uint voucher, uint input, uint output, uint remaining)
    {
        bool previous = LocalFixedExpirationPolicy.DisableFixedExpirations;
        try
        {
            LocalFixedExpirationPolicy.DisableFixedExpirations = true;
            using var provider = new PvfResourceProvider(pvf, profile, budgetPolicy: ResourceBudgetPolicy.Client110);
            var catalog = new LocalPetEvolutionCatalog(provider);
            var bootstrap = new Bootstrap(catalog);
            await using var session = new GameSession(8, bootstrap);
            await using var f = await QuestCinematicTests.Fixture.CreateMySql(session.Id);
            if (voucher == 490707779) await f.Position(39, 0, 2000, 240);
            bootstrap.Fixture = f;
            var now = DateTimeOffset.UtcNow;
            var recipe = catalog.PrepareTitleImprint(voucher);
            var grant = LocalAssetsRules.PlanGrant(f.Account, f.Assets,
                LocalGiftBoxRules.Grant(recipe.Ticket, 1, now),
                LocalGiftBoxRules.Grant(recipe.Title, 1, now, 12345),
                LocalGiftBoxRules.Grant(catalog.GetEquipmentTemplate(3037)!, 13, now));
            using (var seed = await f.AssetsStore.PrepareGameplayChangeAsync(f.Account, f.Assets, f.Account.Selected!, grant, default))
            {
                seed.Commit();
                f.Account = seed.ProposedAccount;
                f.Assets = seed.ProposedAssets;
            }
            await session.SubmitAsync(new ObserveFrameCommand("TitleImprintBootstrap"));
            int preparations = 0;
            var handler = Client110AssetsSkillsModule.CommandRoutes(prepareTitleImprint: id =>
            {
                preparations++;
                return catalog.PrepareTitleImprint(id);
            }).Single(r => r.Key.Opcode == 338).Value;
            var replies = new List<WirePacket>();
            var context = new RouteContext(session,
                (bytes, _) =>
                {
                    replies.Add(PacketCodec.Decode(bytes, TransportKind.Game, PacketDirection.ServerToClient));
                    return ValueTask.CompletedTask;
                }, (_, _) => ValueTask.CompletedTask) { Client110Bridge = true };
            var title = f.Assets.Items.Single(x => x.Template.TemplateId == input);
            var ticket = f.Assets.Items.Single(x => x.Template.TemplateId == voucher);
            byte[] body = new PacketWriter(9).U16(title.Slot).U32(input).U16(ticket.Slot).U8(255).Bytes();
            async Task Dispatch(byte[] request, ushort seq, string status, bool fresh = true)
            {
                replies.Clear();
                var result = await handler.HandleAsync(new(TransportKind.Game, PacketDirection.ClientToServer,
                    1, 338, seq, false, request, []), context with { NativeRequestIsNew = fresh }, default);
                Check.Equal("Client110UseLimitCube" + status, result.Outcome);
                f.Sync(session);
                var ack = replies.Last();
                Check.True(ack.Opcode == 338 && ack.Class == 1 && ack.Sequence == seq);
                if (status == "Rejected")
                {
                    Check.Equal(1, replies.Count);
                    Check.Bytes([0, 22, 0], ack.Body);
                    return;
                }
                Check.Equal(2, replies.Count);
                Check.True(replies[0].Opcode == 13 && replies[0].Class == 0 && replies[0].Sequence == seq);
                Check.Bytes(Client110AssetsSkillsModule.OrdinaryBagPacket110(f.Assets), replies[0].Body);
                Check.Bytes(Client110ItemLockPackets.UseLimitCubeAccepted(output, title.Slot), ack.Body);
            }

            long revision = f.Assets.Revision;
            await Dispatch(body, 20, "Rejected", fresh: false);
            await Dispatch(body[..8], 21, "Rejected");
            await Dispatch([.. body[..8], 0], 22, "Rejected");
            await Dispatch(new PacketWriter(9).U16(title.Slot).U32(400330465).U16(ticket.Slot).U8(255).Bytes(), 23, "Rejected");
            Check.Equal(revision, f.Assets.Revision);
            Check.Equal(0, preparations);
            await Dispatch(body, 24, "Used");
            Check.True(f.Assets.Revision > revision);
            revision = f.Assets.Revision;
            await Dispatch(body, 24, "Replay", fresh: false);
            await Dispatch(body, 25, "Rejected");
            Check.Equal(1, preparations);
            Check.Equal(revision, f.Assets.Revision);
            var persisted = await f.AssetsStore.ReadAssetsAsync(f.Account, default);
            Check.True(!persisted.Items.Any(x => x.InstanceId == ticket.InstanceId));
            Check.Equal(output, persisted.Items.Single(x => x.InstanceId == title.InstanceId).Template.TemplateId);
            Check.Equal(remaining, persisted.Items.Single(x => x.Template.TemplateId == 3037).Count);
        }
        finally { LocalFixedExpirationPolicy.DisableFixedExpirations = previous; }
    }
}
