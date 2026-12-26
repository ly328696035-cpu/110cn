using Serve100.Protocol;
using Serve100.Game;
using Serve100.Infrastructure.Resources;
using static Serve100.Protocol.Client110DungeonAndLifePackets;

namespace Serve100.Tests;

internal static class Client110FarmWireTests
{
    public static IEnumerable<(string, Func<Task>)> Cases()
    {
        yield return ("110CN C1924 farm actions keep both full-width IDs and trim only zero padding", Requests);
        yield return ("110CN ACK1924 and N2090 preserve crop timers, bonus and empty-field sentinels", Replies);
        if (Environment.GetEnvironmentVariable("DNF110_PVF_PATH") is { Length: > 0 } pvf &&
            Environment.GetEnvironmentVariable("DNF110_PROFILE_PATH") is { Length: > 0 } profile)
            yield return ("110CN farm seed bags consume one bag and grant three matching seeds", () => SeedBags(pvf,profile));
    }

    private static Task SeedBags(string pvf,string profile)
    {
        using var provider = new PvfResourceProvider(pvf,profile,budgetPolicy:ResourceBudgetPolicy.Client110);
        var catalog = new LocalPvfGiftBoxCatalog(provider);
        uint[] seeds = [10332626,10332627,10332628,10332635,10332629,10332636,
            10332630,10332631,10332632,10332637,10332633,10332634];
        var bags = Enumerable.Range(10333134,12).Select(id => (uint)id).ToArray();
        catalog.Prepare(bags);
        var (account,empty) = AvatarServiceTestSeed.Empty();
        var now = DateTimeOffset.UtcNow;
        for(int i=0;i<bags.Length;i++)
        {
            var definition = catalog.Get(bags[i]) ?? throw new InvalidDataException(
                $"Seed bag {bags[i]} unavailable: {catalog.UnavailableReasons.GetValueOrDefault(bags[i])}");
            Check.True(definition.Materials.IsEmpty && definition.Usage is { CooldownMilliseconds:1000 });
            var row = LocalAssetsRules.PlanGrant(account,empty,LocalGiftBoxRules.Grant(definition.Template,2,now))
                .Items.Single() with { InstanceId = Guid.NewGuid() };
            var before = empty with { Items = [row] };
            var after = LocalGiftBoxRules.Open(account,before,row.Slot,[],definition,now);
            Check.Equal(1u,after.Items.Single(x => x.InstanceId == row.InstanceId).Count);
            Check.Equal(3u,after.Items.Single(x => x.Template.TemplateId == seeds[i]).Count);
        }
        return Task.CompletedTask;
    }

    private static Task Requests()
    {
        Check.Equal((ushort)1924, FarmOpcode);
        var padded = Convert.FromHexString("0178563412EFCDAB8900000000000000");
        var body = Client110PacketCodec.TrimKnownC2SPadding(1, 1924, padded);
        Check.Bytes(Convert.FromHexString("0178563412EFCDAB89"), body);
        foreach (byte action in new byte[] { 1, 2, 3 })
        {
            body[0] = action;
            Check.Equal(new Client110FarmRequest(action, 0x12345678, 0x89ABCDEF), ReadFarm(body));
        }
        Check.Throws<ProtocolException>(() => ReadFarm(body[..8]));
        body[0] = 4;
        Check.Throws<ProtocolException>(() => ReadFarm(body));
        Check.Bytes(padded, Client110PacketCodec.TrimKnownC2SPadding(0, 1924, padded));
        padded[^1] = 1;
        Check.Throws<ProtocolException>(() => ReadFarm(Client110PacketCodec.TrimKnownC2SPadding(1, 1924, padded)));
        return Task.CompletedTask;
    }

    private static Task Replies()
    {
        Check.Equal((ushort)2090, FarmNoticeOpcode);
        Check.Bytes([1], FarmAccepted());
        Check.Bytes([0, 1, 0], FarmRejected());
        Check.Bytes([0, 0x34, 0x12], FarmRejected(0x1234));
        Check.Bytes([0], FarmNotice([]));
        var crop = new Client110FarmWireRow(0x12345678, 0x89ABCDEF, 0x71625344, 1);
        var empty = new Client110FarmWireRow(0x10203040, uint.MaxValue, uint.MaxValue, 0);
        Check.Bytes(Convert.FromHexString("02" + "78563412EFCDAB894453627101" + "40302010FFFFFFFFFFFFFFFF00"),
            FarmNotice([crop, empty]));
        Check.Equal(1 + 13 * 255, FarmNotice(Enumerable.Repeat(crop, 255).ToArray()).Length);
        Check.Throws<ArgumentOutOfRangeException>(() => FarmNotice(Enumerable.Repeat(crop, 256).ToArray()));
        return Task.CompletedTask;
    }
}
