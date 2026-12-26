using System.Collections.Immutable;
using Serve100.Game;
using Serve100.Infrastructure.Resources;

namespace Serve100.Tests;

internal static partial class LocalTownResourceTests
{
    private static Task SaintLandStoryRoute(string pvf,string profile)
    {
        using var resources=new PvfResourceProvider(pvf,profile,budgetPolicy:ResourceBudgetPolicy.Client110);
        var routes=new LocalTownRoutes(resources){RelaxedClient110QuestGates=true};
        Check.True(routes.Prepare()>0);
        var cleared=ImmutableDictionary<ushort,byte>.Empty.Add(12384,1).Add(12411,1);
        var active=ImmutableDictionary<ushort,LocalActiveQuest>.Empty
            .Add(12412,new LocalActiveQuest(new string('A',64),[1],ImmutableHashSet<string>.Empty));
        var qs=LocalQuestState.Empty with {Active=active,Cleared=cleared};
        foreach(var (from,to) in new (LocalTownPoint,LocalTownPoint)[]
        {
            (new(80,0,1518,255,5),new(97,0,63,162,5)),
            (new(80,3,174,93,5),new(97,0,487,463,5))
        })
        {
            var actor=new LocalCharacter(1,0,"Fixture",0,105,0,1,null!,from.Town,from.Area,from.X,from.Y,5,0,"")
                with {Gameplay=LocalGameplayProfile.Empty with {Quests=qs}};
            foreach(byte level in new byte[]{98,99,100,101,105})
                Check.Equal(to,routes.ResolveTransition(actor with {Level=level},from,to));
            Check.True(routes.ResolveTransition(actor with {Level=97},from,to) is null);
            Check.True(routes.ResolveTransition(actor with {Gameplay=actor.Gameplay with
                {Quests=qs with {Cleared=cleared.Remove(12411)}}},from,to) is null);
            var closed=qs with {Cleared=cleared.Add(12422,1)};
            Check.True(routes.ResolveTransition(actor with {Level=100,Gameplay=actor.Gameplay with
                {Quests=closed with {Active=active.Clear()}}},from,to) is null);
            Check.Equal(to,routes.ResolveTransition(actor with {Level=100,Gameplay=actor.Gameplay with
                {Quests=closed}},from,to));
            Check.True(routes.ResolveTransition(actor,from,to with {Area=99}) is null);
        }
        return Task.CompletedTask;
    }
}
