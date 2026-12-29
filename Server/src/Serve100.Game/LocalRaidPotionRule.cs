using System.Collections.Immutable;

namespace Serve100.Game;

// Keep resource lists separate, including the holes between adjacent raid maps.
public sealed record LocalRaidPotionRule(ImmutableHashSet<uint> Dungeons,uint StackLimit,uint Group,
    bool Recovery,bool Cleanse,LocalPotionNativeSelfStatChanges? Stats)
{
    public const uint SirocoRecovery=10316274;
    public ImmutableHashSet<uint> DeclaredDungeons {get;private init;}=Dungeons;

    private static ImmutableHashSet<uint> Maps(params (int First,int Last)[] ranges)
        =>ranges.SelectMany(r=>Enumerable.Range(r.First,r.Last-r.First+1)).Select(x=>(uint)x).ToImmutableHashSet();

    private static readonly ImmutableHashSet<uint> FiendWar=Maps((5350,5358),(291100339,291100364));
    private static readonly ImmutableHashSet<uint> Prey=Maps((4988,4999),(5001,5003),(291100382,291100382),(291100384,291100397));
    private static readonly ImmutableHashSet<uint> Siroco=Maps((100000231,100000246),(100000261,100000275),
        (100000343,100000372),(100000374,100000374),(100000387,100000416),(100000447,100000476),(100000549,100000550));
    private static readonly ImmutableHashSet<uint> Ozma=Maps((100000592,100000612),(400001551,400001560));
    private static readonly ImmutableHashSet<uint> Bakal=Maps((100003149,100003165));
    private static readonly LocalPotionRecovery Heal=new(true,30,500);
    private static readonly LocalPotionNativeSelfStatChanges Resistance=new(10000,[new(LocalPotionNativeStat.AllActiveStatusResistance,1000)]);
    private static readonly LocalPotionNativeSelfStatChanges Mobility=new(30000,[new(LocalPotionNativeStat.MoveSpeed,300),new(LocalPotionNativeStat.JumpPower,20)]);
    private static readonly ImmutableDictionary<uint,LocalRaidPotionRule> ByTemplate=new Dictionary<uint,LocalRaidPotionRule>
    {
        [10312384]=new(FiendWar,15,18,true,false,null),
        [10312387]=new(FiendWar,10,1,false,true,Resistance),
        [10312388]=new(Prey,5,102,true,false,null),
        [10308799]=new(Prey,5,103,false,true,Resistance),
        [10312390]=new(Prey,5,103,false,true,Resistance),
        // The item lists 100000275, but this 110CN dungeon index has no such resource.
        [SirocoRecovery]=new(Siroco.Remove(100000275),5,102,true,false,null){DeclaredDungeons=Siroco},
        [490021208]=new(Ozma,5,102,true,true,null),
        [10336076]=new(Bakal,5,2,true,true,null),
        [10336075]=new(Bakal,5,10,false,false,Mobility)
    }.ToImmutableDictionary();

    public static LocalRaidPotionRule? Find(uint template)=>ByTemplate.GetValueOrDefault(template);

    public bool Matches(LocalPotionDefinition potion)
        =>potion is {MinimumLevel:1,MaximumLevel:255,UsableJobs:ushort.MaxValue,WeeklyDeletionDay:6,
            Client110DungeonOnly:true,Client110TownOnly:false,PreserveStack:false,Client110ClientEffect:false,
            NativeSelfStatusRecovery:null,NativeSelfStats:null,NativeApcSummon:null,AlchemistEffect:null,
            KeepCooldownOnDungeonReturn:false,KeepCooldownOnRevival:false,
            AcquisitionTemplate:{PvfGiftItem:true,WeeklyDeletionDay:6,DailyDeletion:false,RelativeLifetimeSeconds:0,
                ResourceExpiration:null,MinimumLevel:1,UsableJobs:ushort.MaxValue} item}
        &&item.TemplateId==potion.TemplateId&&item.ResourceHash==potion.ResourceHash&&item.StackLimit==StackLimit
        &&potion.Dungeons is not null&&Dungeons.SetEquals(potion.Dungeons)&&potion.ExcludedDungeons.IsEmpty
        &&potion.Hp==(Recovery?Heal:null)&&potion.Mp==(Recovery?Heal:null)
        &&potion.NativeAnyStatusRecoveryLevel==(Cleanse?999U:null)&&potion.NativeSelfStatChanges==Stats
        &&potion.CooldownGroup==Group&&potion.CooldownMilliseconds==(Stats==Mobility?60000U:10000U);
}
