namespace Serve100.Game;

// Called by the existing shared Host pump. This coordinator owns no VM, player, clock or asset snapshot.
// MySQL is awaited outside the central GameSession, then an opaque confirmed fact returns to that owner.
public sealed class LocalRaidSharedRewardCoordinator(LocalRaidRecruiting recruiting,ILocalRaidRewardStore store,
    ILocalRaidSourceRewardCatalog catalog,LocalRaidBiddingCoordinator? bidding=null)
{
    // A null stage is the independent failed-attempt close, never a second
    // transaction implied by the reward for an earlier stage.
    public readonly record struct PendingCommit(Guid RaidId,long Generation,byte? StageIndex)
    {
        public bool Confirmed(LocalRaidSharedRuntime runtime)=>runtime.RaidId==RaidId&&runtime.Generation==Generation
            &&(StageIndex is {} stage?runtime.SettledRewardPhases.ContainsKey(stage):runtime.AttemptCloseManifest is not null);
    }
    public Task<LocalRaidSharedRuntime?> SettleAsync(Guid raidId,CancellationToken token=default,
        Action<PendingCommit?>? committing=null)=>ProcessAsync(raidId,false,null,committing,token);
    // A missing durable fact is still pending. Only read the actual in-flight
    // transaction when the clock supplies its commit boundary.
    public Task<LocalRaidSharedRuntime?> ResolveAsync(Guid raidId,CancellationToken token=default,PendingCommit? target=null)
        =>ProcessAsync(raidId,true,target,null,token);
    private async Task<LocalRaidSharedRuntime?> ProcessAsync(Guid raidId,bool readOnly,PendingCommit? target,
        Action<PendingCommit?>? committing,CancellationToken token)
    {
        if(!recruiting.Snapshot.Runtimes.TryGetValue(raidId,out var runtime)||runtime.Admission is null)return null;
        if(target is {} pending&&(pending.RaidId!=raidId||pending.Generation!=runtime.Generation))
            throw new InvalidDataException("Settlement recovery belongs to a different raid attempt");
        foreach(byte phase in runtime.CompletedPhases.Keys.Order())
        {
            if(runtime.SettledRewardPhases.ContainsKey(phase)||target is {} active&&active.StageIndex!=phase)continue;
            var request=new LocalRaidRewardCompletionRequest(runtime,phase);
            var proof=readOnly
                ?await LocalRaidSharedCommittedReward.ResolveAsync(request,catalog,store,token)
                :CommitPrepared(await store.PrepareSharedRaidCompletionAsync(request,token),
                    prepared=>LocalRaidSharedCommittedReward.Commit(request,catalog,prepared,
                        ()=>committing?.Invoke(new PendingCommit(raidId,runtime.Generation,phase))));
            if(proof is null)return runtime;
            if(bidding is not null)await bidding.ObserveCommittedCompletionAsync(raidId,token);
            var result=await recruiting.ConfirmRuntimeRewardAsync(raidId,proof,token);
            if(result.Result is not (LocalRaidSharedRuntimeStatus.RewardSettled or LocalRaidSharedRuntimeStatus.RewardReplay))
                throw new InvalidDataException(result.Reason??"Confirmed reward was not accepted by its central owner");
            runtime=result.Runtime!;
            committing?.Invoke(null);
        }
        if(target?.StageIndex is null&&runtime.Phase==LocalRaidSharedRuntimePhase.Ended&&runtime.AttemptCloseManifest is null)
        {
            var proof=readOnly
                ?await LocalRaidSharedClosedAttempt.ResolveAsync(runtime,store,token)
                :CommitPrepared(await store.PrepareSharedRaidFailureAsync(runtime,token),
                    prepared=>LocalRaidSharedClosedAttempt.Commit(runtime,prepared,
                        ()=>committing?.Invoke(new PendingCommit(raidId,runtime.Generation,null))));
            if(proof is null)return runtime;
            var result=await recruiting.ConfirmRuntimeAttemptCloseAsync(raidId,proof,token);
            if(result.Result is not (LocalRaidSharedRuntimeStatus.AttemptClosed or LocalRaidSharedRuntimeStatus.AttemptCloseReplay))
                throw new InvalidDataException(result.Reason??"Confirmed retry close was not accepted by its central owner");
            runtime=result.Runtime!;
            committing?.Invoke(null);
        }
        return runtime;
    }
    private static TProof CommitPrepared<TWrite,TProof>(TWrite write,Func<TWrite,TProof> commit) where TWrite:IDisposable
    {
        TProof proof;
        try{proof=commit(write);}
        catch(Exception error)
        {
            try{write.Dispose();}
            catch(Exception cleanup){error.Data["RaidSettlementCleanup"]=cleanup.GetType().FullName;}
            throw;
        }
        write.Dispose();
        return proof;
    }
}
