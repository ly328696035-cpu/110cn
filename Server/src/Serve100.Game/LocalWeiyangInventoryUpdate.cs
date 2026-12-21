namespace Serve100.Game;

public partial interface ILocalAssetsStore
{
    ValueTask<IPreparedLocalAssetsWrite> PrepareWeiyangInventoryUpdateAsync(LocalAccountSnapshot expected,
        LocalAssetsSnapshot before, LocalWeiyangInventoryUpdate plan, CancellationToken token)
        => throw new InvalidDataException("This store cannot verify Weiyang inventory updates");
}

// Keep ordinary gameplay writes closed to list 47/48. Replay the exact inventory operation
// against the locked source, including the complete asset and selected character snapshots.
public sealed record LocalWeiyangInventoryUpdate(SessionCommand Request, LocalCharacter Character,
    LocalAssetsSnapshot Assets, LocalChannelTownScene? Scene)
{
    public void Validate(LocalAccountSnapshot owner, LocalAssetsSnapshot before)
    {
        LocalAssetsRules.Validate(before, owner);
        Scene?.RequireTown(owner);
        var character = owner.Selected!;
        LocalAssetsSnapshot planned;
        switch (Request)
        {
            case LocalClient110PermutationSortCommand { List: 47 } sort:
                planned = LocalInventorySortRules.PlanClient110Permutation(owner, before, sort);
                break;
            case LocalClient110BagSortLockCommand { List: 47 or 48 } marker:
                planned = LocalInventorySortRules.PlanClient110BagSortLock(before, marker);
                break;
            case LocalClient110ItemLockCommand { List: 47 } security:
                planned = LocalItemLockRules.PlanOrdinary(owner, before, security).Next;
                break;
            case LocalClient110ItemLockExpireCommand expire:
                var expiry = LocalItemLockRules.PlanExpire(owner, before, expire.NowUnix);
                if (!expiry.Unlocked.Any(slot => slot.List == 47))
                    throw new InvalidDataException("No Weiyang item is due for unlock");
                character = expiry.Character;
                planned = expiry.Assets;
                break;
            default:
                throw new InvalidDataException("Unsupported Weiyang inventory update");
        }
        if (ReferenceEquals(planned, before) || !LocalItemRules.SameAssets(planned, Assets)
            || (planned.Owner, planned.Epoch, planned.CharacterId, planned.Revision, planned.LastMove)
                != (Assets.Owner, Assets.Epoch, Assets.CharacterId, Assets.Revision, Assets.LastMove)
            || !LocalAssetsRules.SameAccountFacts(owner with { Selected = character }, owner with { Selected = Character }))
            throw new InvalidDataException("Weiyang inventory update differs from the complete plan");
    }
}
