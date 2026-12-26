using Serve100.Game;
using Serve100.Protocol;

namespace Serve100.Host;

public static partial class Client110FestivalItemsModule
{
    private sealed class RemodelUpgrade1856Handler(Action<IEnumerable<uint>>? prepareCraft):IFrameHandler
    {
        public async ValueTask<RouteResult> HandleAsync(WirePacket packet,RouteContext context,CancellationToken token)
        {
            const ushort opcode=Client110RemodelUpgradePackets.Opcode;
            async ValueTask<RouteResult> Reject(string? reason,ushort error=19)
            {
                await SendAckAsync(context,opcode,packet.Sequence,Client110FestivalItemsPackets.Rejected3B(error),token);
                return new("Client110RemodelUpgradeRejected",reason);
            }
            (ushort Slot,uint Source,uint Output) request;
            try{request=Client110RemodelUpgradePackets.Read(packet.Body);}
            catch(ProtocolException ex){return await Reject(ex.Message);}
            if(prepareCraft is not null&&!TryPrepareCraftItems(context,prepareCraft,
                CollectOwnedCraftIds(context,0,request.Slot),token))
                return await Reject("Remodel upgrade resource preparation failed");
            var command=new LocalEquipmentCraftCommand(packet.Sequence,LocalEquipmentCraftMethod.RemodelUpgrade,
                0,request.Slot,request.Source,Selection:checked((int)request.Output))
            {
                NativeRequestPosition=context.NativeRequestPosition,
                NativeRequestIsNew=context.NativeRequestIsNew
            };
            var effect=await context.Session.SubmitAsync(command,token);
            var outcome=effect.Outcome as LocalEquipmentCraftOutcome
                ??throw new ProtocolException("Remodel upgrade owner omitted its result");
            if(outcome.LeaseLost)throw new ProtocolException("Remodel upgrade owner is retired");
            if(outcome.Result is not {Succeeded:true}||outcome.Assets is not {} assets)
                return await Reject(outcome.Reason,outcome.ErrorCode??19);
            // ACK1856 immediately looks up the replacement in the bag (0x1934186..0x19341ce).
            var product=LocalItemRules.All(assets).Single(row=>row.Location==0&&row.Slot==request.Slot);
            await SendOrdinaryBag188Async(context,packet.Sequence,assets,token);
            await SendAckAsync(context,opcode,packet.Sequence,outcome.Replayed?Client110FestivalItemsPackets.Rejected3B(0)
                :Client110RemodelUpgradePackets.Accepted(product.Slot,product.Template.TemplateId),token);
            return new("Client110RemodelUpgraded");
        }
    }
}
