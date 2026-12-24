using Serve100.Game;
using Serve100.Protocol;

namespace Serve100.Host;

// 110CN reads world tiles, labels and walkable road links from the same local
// completion table as quest acceptance. This exception applies only to the
// outgoing table. Never feed it back into gameplay, phase selection or rewards.
internal static class Client110WorldMapProjection
{
    // Positive story requirements from region/minimap, ordinary town areas and
    // connecting roads. Excludes town-phase switches, negative gates, special
    // channel keys, activity removals and storyline endings.
    private static readonly (ushort Id, byte Level, ushort ClosedBy)[] Locations =
    [
        (3155, 14, 0), (3156, 15, 12154), (3160, 15, 0), // 格兰之森出口、天空之城
        (3195, 22, 0),                                  // 西海岸、天帷巨兽
        (3223, 30, 0), (3226, 30, 0),                  // 赫顿玛尔南门、阿法利亚
        (3248, 36, 0), (3250, 37, 0),                  // 诺伊佩拉
        (3279, 42, 0), (3332, 42, 0), (3513, 50, 0),  // 亡者峡谷、诺斯玛尔、万年雪山
        (3329, 54, 0), (3514, 54, 0), (3516, 54, 0),  // 天界、安特贝鲁峡谷
        (3554, 61, 0), (3616, 67, 0), (3618, 68, 0),  // 海上列车、时空之门
        (3697, 75, 0), (3757, 76, 0), (3883, 80, 12950), // 能源中心、安徒恩、卢克的实验室
        (3944, 80, 0), (4870, 81, 0), (6038, 86, 0),  // 地轨中心、魔界集结地
        (6335, 88, 0), (6338, 88, 0), (13576, 92, 13595), // 东哈林、根特皇宫
        (12124, 95, 0), (12126, 95, 0),                // 德洛斯矿山
        (13116, 103, 0), (13117, 103, 0),              // 诺斯匹斯
        (13433, 108, 0), (13435, 108, 0), (13436, 108, 0), // 永恒之光研究所
        (21046, 110, 0),                               // 记忆之书
        (21192, 110, 0), (21194, 110, 0), (21199, 110, 0), (21224, 110, 0) // 神界普通区域
    ];

    internal static bool Enabled(RouteContext? context, LocalCharacter actor)
        => context is { Client110Bridge: true } && Enabled(context.Session.Snapshot, context.Session.Id, actor);

    internal static bool ResetRequired(RouteContext? context, LocalCharacter actor) =>
        !actor.Gameplay.Quests.Active.IsEmpty && context is { Client110Bridge: true }
        && (Enabled(context, actor) || BlackPurgatory(context.Session.Snapshot, context.Session.Id, actor));

    // etc/enterablespecialchannel.cos checks 12392 before the player can even
    // select channel 73. Recheck actual session evidence at C1851 and admission.
    private static bool BlackPurgatory(SessionSnapshot snapshot, Guid session, LocalCharacter actor) =>
        actor.Level >= 100 && snapshot.Get<LocalAccountSnapshot>() is { } account
        && LocalEntryRules.Owns(account, session)
        && snapshot.Get<LocalChannelState>() is { RelaxedClient110Admission: true } channel
        && (channel.Kind == LocalChannelKind.Town
            || channel is { Kind: LocalChannelKind.SpecialLobby, SpecialChannelId: 73, Ready: true })
        && Client110WorldAccess.Eligible(snapshot, actor);

    internal static void AppendBlackPurgatory(HashSet<uint> flags, LocalCharacter actor, ILocalQuestCatalog quests,
        LocalAccountSnapshot account, RouteContext context)
    {
        const ushort gate = 12392;
        if (context.Client110Bridge && BlackPurgatory(context.Session.Snapshot, context.Session.Id, actor)
            && !flags.Contains(gate) && !actor.Gameplay.Quests.Active.ContainsKey(gate)
            && quests.Get(gate) is { Client110Verified: true, Grade: "epic", MinimumLevel: 99 } quest
            && LocalQuestsRules.AcceptanceIssue(actor, quest, quests, LocalAccountQuestRules.CollectClearedIds(account, quests)) is not null)
            flags.Add(gate);
    }

    private static bool Enabled(SessionSnapshot snapshot, Guid session, LocalCharacter actor) =>
        snapshot.Get<LocalAccountSnapshot>() is { } account && LocalEntryRules.Owns(account, session)
        && snapshot.Get<LocalChannelState>() is { Kind: LocalChannelKind.Town }
        && Client110WorldAccess.Eligible(snapshot, actor);

    internal static void Append(HashSet<uint> flags, LocalCharacter actor, ILocalQuestCatalog quests,
        LocalAccountSnapshot account, SessionSnapshot snapshot)
    {
        var shared = LocalAccountQuestRules.CollectClearedIds(account, quests);
        bool accelerated = Client110AccelerationRoster.Enabled(snapshot, account, actor.Id);
        // Only postwar Ghent has the West Herring dock and the road to the
        // Wahrheit. Choose this phase before evaluating the old palace road.
        if (accelerated && actor.Level is >= 103 and <= 109)
            Passage(13595, 94, 13594);
        // The level-acceleration override on town 156 does not unlock the
        // Wahrheit portal button. Its Ispins destination checks Q13748.
        if (accelerated && actor.Level is >= 105 and <= 108)
            Passage(13748, 110, 13764);
        foreach (var (id, level, closedBy) in Locations)
        {
            bool forced = id == 21046 && accelerated && actor.Level == 109;
            if ((!forced && actor.Level < level) || flags.Contains(id)
                || (closedBy != 0 && flags.Contains(closedBy))
                || actor.Gameplay.Quests.Active.ContainsKey(id)
                || quests.Get(id) is not { Client110Verified: true, Grade: "epic" } quest
                || quest.MinimumLevel != level
                || LocalQuestsRules.AcceptanceIssue(actor, quest, quests, shared) is null)
                continue;
            flags.Add(id);
        }

        if (!accelerated) return;

        // These roads also switch scenery. Keep them out of the general list
        // and cover the exit after a level-up, including a return from Seria.
        var town = actor is { Town: 38, Area: 1, RoomReturnPoint: { } exit } ? exit.Town : actor.Town;
        if ((actor.Level is >= 79 and <= 83 && !flags.Contains(12950))
            || actor.Level == 104 || (actor.Level == 105 && town == 22))
            Passage(3779, 78, 3778); // Slough airfield to both versions of Silent City

        if (actor.Level is >= 85 and <= 91 || (actor.Level == 92 && town is 31 or 35 or 54))
        {
            // The intermediate Metro Center maps have no road to Central Park.
            if (!flags.Contains(3975) && !flags.Contains(3989))
                Passage(4832, 82, 4831);
            if (flags.Contains(4832))
                Passage(5935, 84, 5933); // Black Market and the road from Harlem to 35/2
        }

        // The original street ends at Y=332, short of the 80/3 trigger at
        // Y=347. Only the destroyed street has a connecting walk rectangle.
        // Evaluate both requirements against real progress before adding either.
        bool darkOrder = actor.Level is 100 or 101;
        bool sanctuary = actor.Level == 102 || (actor.Level == 103 && town == 143);
        if ((darkOrder || sanctuary) && !flags.Contains(12384) && !flags.Contains(12394))
        {
            ProjectChestRoad(12384, 12385);
            ProjectChestRoad(12394, 12395);
        }

        // Only the destroyed town has the gate to Sanctuary. Keep the same
        // route for the departure after leveling up in either wing.
        if (sanctuary)
        {
            if (flags.Contains(12384) || flags.Contains(12394))
                Passage(12881, 100, 12880);
            if (flags.Contains(12881) && !flags.Contains(12885) && !flags.Contains(12912))
                Passage(12911, 101, 12909);
        }

        void ProjectChestRoad(ushort phase, ushort gate)
        {
            if (!ChestGate(phase, 12383)) return;
            if (darkOrder)
            {
                if (flags.Contains(12385) || flags.Contains(12395)
                    || actor.Gameplay.Quests.Active.ContainsKey(12385) || actor.Gameplay.Quests.Active.ContainsKey(12395)
                    || !ChestGate(gate, phase)) return;
                flags.Add(gate);
            }
            flags.Add(phase);
        }

        bool ChestGate(ushort id, ushort prerequisite) =>
            quests.Get(id) is { Targets.IsEmpty: false } quest
            && quest.Targets.Any(target => target.Matches(actor))
            && !quest.NonTargets.Any(target => target.Matches(actor))
            && CanProject(id, 98, prerequisite);

        void Passage(ushort id, byte level, ushort prerequisite)
        {
            if (CanProject(id, level, prerequisite)) flags.Add(id);
        }

        bool CanProject(ushort id, byte level, ushort prerequisite) =>
            !flags.Contains(id) && !flags.Contains(prerequisite) && !actor.Gameplay.Quests.Active.ContainsKey(id)
            && quests.Get(id) is { Client110Verified: true, Grade: "epic", Required: [[var required]] } quest
            && quest.MinimumLevel == level && required == prerequisite
            && LocalQuestsRules.AcceptanceIssue(actor, quest, quests, shared) is not null;
    }

    // The native completed table is additive. Reset it before replaying real
    // active quests when designation is gained/lost, including late roster sync.
    internal static async ValueTask RefreshChangeAsync(SessionSnapshot before, RouteContext context,
        ushort sequence, ILocalQuestCatalog quests, bool unlockChannels, CancellationToken token)
    {
        var after = context.Session.Snapshot;
        if (!context.Client110Bridge || after.Get<LocalAccountSnapshot>()?.Selected is not { } actor
            || before.Get<LocalAccountSnapshot>()?.Selected is not { } prior || prior.Id != actor.Id
            || (Enabled(before, context.Session.Id, prior) == Enabled(after, context.Session.Id, actor)
                && (!unlockChannels || BlackPurgatory(before, context.Session.Id, prior) == BlackPurgatory(after, context.Session.Id, actor))))
            return;
        await Client110QuestsCommerceModule.ProjectQuestsInternalAsync(context, sequence, actor, quests,
            after.Get<LocalAssetsSnapshot>(), token, unlockChannels, resetCompleted: true);
    }

    internal sealed class DesignationHandler(IFrameHandler inner, ILocalQuestCatalog quests,
        bool unlockChannels) : IFrameHandler
    {
        public async ValueTask<RouteResult> HandleAsync(WirePacket packet, RouteContext context, CancellationToken token)
        {
            var before = context.Session.Snapshot;
            var result = await inner.HandleAsync(packet, context, token);
            await RefreshChangeAsync(before, context, packet.Sequence, quests, unlockChannels, token);
            return result;
        }
    }
}
