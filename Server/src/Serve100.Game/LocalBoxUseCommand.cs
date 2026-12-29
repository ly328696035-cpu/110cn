using System.Text.Json.Serialization;

namespace Serve100.Game;

// The extended counter only identifies a frame on this connection.
// A retransmission has the same position but is no longer new.
public abstract record LocalOrderedItemCommand(ushort Sequence) : SessionCommand
{
    [JsonIgnore] public long? NativeRequestPosition { get; init; }
    [JsonIgnore] public bool? NativeRequestIsNew { get; init; }

    internal bool SamePosition(LocalOrderedItemCommand prior) =>
        Sequence == prior.Sequence && NativeRequestPosition == prior.NativeRequestPosition;

    internal void RequireNewRequest() => LocalRequestOrder.RequireNew(Sequence, NativeRequestPosition, NativeRequestIsNew);
}

public abstract record LocalBoxUseCommand(ushort Sequence) : LocalOrderedItemCommand(Sequence)
{
    internal bool Matches(LocalBoxUseCommand prior) => prior == (this with { NativeRequestIsNew = prior.NativeRequestIsNew });
}

internal static class LocalRequestOrder
{
    internal static void RequireNew(ushort sequence, long? frame, bool? isNew)
    {
        if (isNew == false || frame is { } position && (position < 0 || unchecked((ushort)position) != sequence))
            throw new InvalidDataException("Stale commerce request");
    }
}
