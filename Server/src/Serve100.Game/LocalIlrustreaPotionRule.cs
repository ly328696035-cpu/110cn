namespace Serve100.Game;

// The client's [ilrustrea] restriction is a channel, not the character's saved town number.
public static class LocalIlrustreaPotionRule
{
    private const ushort Channel=75;
    public static bool Applies(uint id)=>id is 490019749 or 490019750 or 490019768 or 490019769 or 490019772;

    public static bool Matches(LocalPotionDefinition potion)
    {
        if(potion is not {MinimumLevel:1,MaximumLevel:255,UsableJobs:ushort.MaxValue,CooldownMilliseconds:10000,
            Client110TownOnly:false,Client110DungeonOnly:false,Client110ClientEffect:false,PreserveStack:false,
            WeeklyDeletionDay:null,NativeSelfStatusRecovery:null,NativeSelfStats:null,NativeApcSummon:null,
            KeepCooldownOnRevival:false,KeepCooldownOnDungeonReturn:false,AlchemistEffect:null,
            AcquisitionTemplate:{} item}||item.TemplateId!=potion.TemplateId||item.ResourceHash!=potion.ResourceHash
            ||!potion.Dungeons.IsEmpty||!potion.ExcludedDungeons.IsEmpty)return false;
        return potion.TemplateId switch
        {
            490019749 or 490019750=>potion is {CooldownGroup:2,Mp:null,NativeAnyStatusRecoveryLevel:999,NativeSelfStatChanges:null}
                &&potion.Hp==new LocalPotionRecovery(true,potion.TemplateId==490019749?20:30,500),
            490019768=>potion is {CooldownGroup:1,Mp:null,NativeAnyStatusRecoveryLevel:null,NativeSelfStatChanges:null}
                &&potion.Hp==new LocalPotionRecovery(true,30,1000),
            490019772=>potion is {CooldownGroup:0,Hp:null,NativeAnyStatusRecoveryLevel:null,NativeSelfStatChanges:null}
                &&potion.Mp==new LocalPotionRecovery(true,30,500),
            490019769=>potion is {CooldownGroup:10,Hp:null,Mp:null,NativeAnyStatusRecoveryLevel:null,
                NativeSelfStatChanges:{DurationMilliseconds:60000,Changes:[
                    {Stat:LocalPotionNativeStat.MoveSpeed,Amount:100,Percent:false},
                    {Stat:LocalPotionNativeStat.CastSpeed,Amount:100,Percent:false},
                    {Stat:LocalPotionNativeStat.AttackSpeed,Amount:100,Percent:false}]}},
            _=>false
        };
    }

    internal static void RequireChannel(LocalAccountSnapshot account,LocalDungeonState? run,
        LocalChannelTownScene? scene,LocalChannelState? channel)
    {
        if(run is null or {Phase:LocalDungeonPhase.Idle})
        {
            if(scene is {Kind:LocalChannelKind.SpecialLobby,ChannelId:Channel})
            {
                scene.RequireTown(account);
                return;
            }
        }
        else if(channel is {Kind:LocalChannelKind.SpecialLobby,SpecialChannelId:Channel,PendingPlacement:false,
                SelectionGeneration:>=0,Position.Direction:<=7}
            &&LocalSpecialChannelRules.CanProjectAssets(account,channel)&&run.Client110SpecialLobbyEntry
            &&LocalRevivalRules.Active(account,run)&&run.Death is null&&!run.DungeonCleared
            &&run.Room is {} room&&run.InitializedRooms.Contains((room.X,room.Y)))return;
        throw new InvalidDataException("Potion requires the active Ilrustrea channel");
    }
}
