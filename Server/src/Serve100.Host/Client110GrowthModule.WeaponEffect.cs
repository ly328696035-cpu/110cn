using Serve100.Game;
using Serve100.Protocol;

namespace Serve100.Host;

public static partial class Client110GrowthModule
{
    private sealed class BakalWeaponEffectHandler : IFrameHandler
    {
        public async ValueTask<RouteResult> HandleAsync(WirePacket packet, RouteContext context, CancellationToken token)
        {
            const ushort opcode = Client110GrowthPackets.BakalWeaponEffectOpcode;
            Client110BakalWeaponEffectRequest request;
            try { request = Client110GrowthPackets.ReadBakalWeaponEffect(packet.Body); }
            catch (ProtocolException ex)
            {
                await SendAckAsync(Client110GrowthPackets.Rejected3B(3));
                return new("Client110BakalWeaponEffectRejected", ex.Message);
            }

            var outcome = await SubmitGrowthAsync(context, new LocalClient110BakalWeaponEffectCommand(
                packet.Sequence, request.TargetList, request.TargetSlot, request.TicketSlot), token);
            if (outcome.StatusKind != LocalClient110GrowthStatus.Succeeded || outcome.Assets is not { } assets)
            {
                await SendAckAsync(Client110GrowthPackets.Rejected3B(3));
                return new("Client110BakalWeaponEffectRejected", outcome.Reason);
            }

            var target = LocalItemRules.All(assets).Single(row => row.Location == request.TargetList && row.Slot == request.TargetSlot);
            var body = Client110AssetsPackets.OrdinaryBagDelta(target.Location, [LocalAssetsModule.ItemView(target)]);
            await Client110FestivalItemsModule.SendAllAsync(context, packet.Sequence, [(0, 14, body), (1, opcode, [1])], token);
            return new("Client110BakalWeaponEffectSucceeded");

            ValueTask SendAckAsync(byte[] body)
                => Client110FestivalItemsModule.SendAckAsync(context, opcode, packet.Sequence, body, token);
        }
    }
}
