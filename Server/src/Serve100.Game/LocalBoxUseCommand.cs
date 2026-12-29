using System.Text.Json.Serialization;

namespace Serve100.Game;

// C27, C208 and C1122 use record equality for their last successful request.
// The same observed frame becomes a retransmission on its second arrival.
public abstract record LocalBoxUseCommand(ushort Sequence) : SessionCommand
{
    [JsonIgnore] public long? NativeRequestPosition { get; init; }
    [JsonIgnore] public bool? NativeRequestIsNew { get; init; }

    internal bool Matches(LocalBoxUseCommand prior) => prior == (this with { NativeRequestIsNew = prior.NativeRequestIsNew });

    internal void RequireNewRequest() => LocalRequestOrder.RequireNew(Sequence, NativeRequestPosition, NativeRequestIsNew);
}

internal static class LocalRequestOrder
{
    internal static void RequireNew(ushort sequence, long? frame, bool? isNew)
    {
        if (isNew == false || frame is { } position && (position < 0 || unchecked((ushort)position) != sequence))
            throw new InvalidDataException("Stale commerce request");
    }
}
