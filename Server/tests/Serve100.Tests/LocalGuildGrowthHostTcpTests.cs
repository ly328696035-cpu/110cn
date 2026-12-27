using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.Logging.Abstractions;
using Serve100.Game;
using Serve100.Host;
using Serve100.Infrastructure.Resources;
using Serve100.Infrastructure.Storage;
using Serve100.Protocol;

namespace Serve100.Tests;

internal static class LocalGuildGrowthHostTcpTests
{
    public static IEnumerable<(string,Func<Task>)> MySqlCases()
    {
        yield return("110CN guild transaction rolls back chat gold, fund and receipt when the extension cannot be saved",()=>ChatDonation110(true));
        yield return("110CN guild transaction commits the donation before a failed reply and never credits a replay or native donation",()=>ChatDonation110(false));
        yield return("110CN guild transaction preserves the viewed cargo UID across donation, replay and member growth",CargoViewing110);
        yield return("Guild hall over TCP loads all eight facilities, charges one promotion and restores its timer on reopen",Guardian);
        yield return("Guild donation and member expansion real TCP chat commit exact gold and points once replay complete frames and preserve ordinary chat",Donation);}
    private sealed record Seed(LocalSocialParticipant Participant):SessionCommand;
    private sealed record Viewed(LocalGuildCargoViewing Cargo):SessionCommand;
    private sealed record Catalog(LocalGuildGrowthDefinition Definition):ILocalGuildGrowthCatalog;
    private sealed class Templates:ILocalItemTemplates {public LocalItemTemplate? Get(uint id)=>null;}
    private sealed class Executor:ICommandExecutor
    {
        public ICommandExecutor? Growth;
        public ValueTask<CommandEffect> ExecuteAsync(SessionCommand command,CommandContext context,CancellationToken token)
        {
            if(command is Viewed seen)return ValueTask.FromResult(new CommandEffect("GuildGrowthView",new LocalSocialOutcome("Viewed",[seen.Cargo])));
            if(command is Seed seed)return ValueTask.FromResult(new CommandEffect("GuildGrowthTcpSeed",new LocalSocialOutcome("Seeded",
                [seed.Participant.Account,seed.Participant.Assets!,new LocalChannelState(LocalChannelKind.Town,true)])));
            return Growth!.ExecuteAsync(command,context,token);
        }
    }
    private sealed record GuildCatalog(LocalGuildDefinition Definition):ILocalGuildCatalog;

    private static async Task<Dictionary<ushort,IFrameHandler>> GrowthRoutes110(
        LocalGuildGrowthMySqlTests.Fixture f, Executor executor, GameSession session, Client110GuildStateStore ext,
        CancellationToken token)
    {
        var definition=LocalGuildGrowthCatalog.Parse(LocalGuildGrowthTests.GuildText,LocalGuildGrowthTests.GuardianReformText);
        executor.Growth=new LocalGuildGrowthExecutor(f.Store,f.Store,new Catalog(definition),new FoundationExecutor());
        await session.SubmitAsync(new Seed(f.Participant),token);
        var builder=new RouteTableBuilder();
        builder.AddUnique(RouteTableBuilder.GameKey(17),Client110SocialModule.CommandRoutes().Single(r=>r.Key.Opcode==17).Value,"Chat");
        builder.ApplyAdapter(inner=>LocalGuildGrowthModule.Routes(inner,ext),"Growth");
        Client110GuildRuntimeBridge.Apply(builder,ext,f.Store);
        return builder.Build().Where(r=>r.Key.Opcode is 17 or 346 or 753).ToDictionary(r=>r.Key.Opcode,r=>r.Value);
    }

    private static async Task ChatDonation110(bool failSave)
    {
        using var deadline=new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token=deadline.Token;
        var executor=new Executor();
        await using var session=new GameSession(16,executor);
        await using var f=await LocalGuildGrowthMySqlTests.Fixture.Create(token,owner:session.Id);
        var ext=new Client110GuildStateStore(persistence:f.Store);
        var routes=await GrowthRoutes110(f,executor,session,ext,token);
        var frames=new List<WirePacket>();
        var context=LocalGuildGrowthHostTests.Context(session,frames) with{Client110Bridge=true,NativeRequestPosition=17,NativeRequestIsNew=true};
        var packet=LocalGuildGrowthHostTests.Packet(17,17,LocalGuildGrowthHostTests.ChatBody(
            failSave?"/公会捐献 １０００":"/公会捐献 1000",failSave?(byte)6:(byte)3));
        var before=await f.Read();
        var actor=f.Account.Selected!;
        long gold=f.Assets.Gold;
        void Sync()=>f.Participant=new(session.Snapshot.Get<LocalAccountSnapshot>()!,session.Snapshot.Get<LocalAssetsSnapshot>()!);
        Client110GuildRecord Load()=>new Client110GuildStateStore(persistence:new MySqlStateStore(f.Lease))
            .Read(before.Guild.Id,DateTimeOffset.UtcNow,row=>row);
        if(failSave)
        {
            string facts=await f.Facts();
            await f.Sql("""
                CREATE TRIGGER guild_donation_fail BEFORE UPDATE ON foundation_state FOR EACH ROW BEGIN
                    IF OLD.`key`='client110:guild:extension:v1' THEN
                        SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT='synthetic guild donation failure';
                    END IF;
                END
                """);
            try
            {
                var failure=await routes[17].HandleAsync(packet,context,token);
                Check.Equal("LocalGuildGrowthRejected",failure.Outcome);
            }
            finally{await f.Sql("DROP TRIGGER guild_donation_fail");}
            Sync();
            Check.Equal(facts,await f.Facts());
            Check.Equal(gold,f.Assets.Gold);
            Check.Equal(0,Load().MileageHistory.Count);
            frames.Clear();
            context=context with{NativeRequestPosition=18};
            packet=LocalGuildGrowthHostTests.Packet(17,18,packet.Body);
            Check.Equal("LocalGuildGrowthChanged",(await routes[17].HandleAsync(packet,context,token)).Outcome);
            Check.True(frames.Select(p=>p.Opcode).SequenceEqual(new ushort[]{17,70,13,488}));
        }
        else
        {
            var interrupted=context with{SendAsync=(_,_)=>throw new IOException("synthetic lost reply")};
            await Check.ThrowsAsync<IOException>(async()=>{await routes[17].HandleAsync(packet,interrupted,token);});
        }
        Sync();
        Check.True(session.Snapshot.Get<LocalGuildCargoViewing>() is null);
        Check.Equal(gold-1000,f.Assets.Gold);
        Check.Equal(1000u,(await f.Read()).Progress.LegacyGoldFund);
        Check.Equal(1L,await f.Count("SELECT COUNT(*) FROM local_guild_progress_receipts"));
        var earned=Load();
        Check.Equal(before.Progress.PublicFunds+10,earned.PublicFunds);
        Check.Equal(before.Progress.Experience+100,earned.Experience);
        Check.Equal(1000u,earned.LegacyGoldFund);
        Check.Equal(100u,earned.Members[actor.Id].TotalContribution);
        Check.Equal(1u,earned.Members[actor.Id].GuildCoin);
        var history=earned.MileageHistory.Single();
        Check.Equal((byte)2,history.ReasonType);
        Check.Equal(actor.Name,history.CharacterName);
        Check.Equal(10,history.DeltaFunds);
        Check.Equal(100,history.DeltaExperience);
        string committed=await f.Facts();
        frames.Clear();
        var replay=await routes[17].HandleAsync(packet,context with{NativeRequestIsNew=false},token);
        Check.Equal("LocalGuildGrowthReplayed",replay.Outcome);
        Check.True(session.Snapshot.Get<LocalGuildCargoViewing>() is null);
        var expected=Client110GuildHallModule.BuildGuildInfo110(LocalGuildModule.InfoView((await f.Read()).Guild),
            actor.Gameplay.Guild!.Grade,earned);
        Check.Bytes(expected,frames.Single(p=>p.Opcode==70).Body);
        Sync();
        Check.Equal(committed,await f.Facts());
        Check.Equal(1,Load().MileageHistory.Count);
        var native=LocalGuildGrowthHostTests.Packet(346,19,new PacketWriter().I32(1000).Bytes());
        Check.Equal("LocalGuildGrowthChanged",(await routes[346].HandleAsync(native,context with{NativeRequestPosition=19},token)).Outcome);
        Sync();
        Check.Equal(gold-2000,f.Assets.Gold);
        Check.Equal(2000u,(await f.Read()).Progress.LegacyGoldFund);
        var after=Load();
        Check.Equal(1,after.MileageHistory.Count);
        Check.Equal(earned.Experience,after.Experience);
        Check.Equal(earned.PublicFunds,after.PublicFunds);
        Check.Equal(1u,after.Members[actor.Id].GuildCoin);
    }

    private static async Task CargoViewing110()
    {
        using var deadline=new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token=deadline.Token;
        var executor=new Executor();
        await using var session=new GameSession(16,executor);
        await using var f=await LocalGuildGrowthMySqlTests.Fixture.Create(token,owner:session.Id);
        var routes=await GrowthRoutes110(f,executor,session,new Client110GuildStateStore(persistence:f.Store),token);
        var frames=new List<WirePacket>();
        var context=LocalGuildGrowthHostTests.Context(session,frames) with{Client110Bridge=true,NativeRequestPosition=20,NativeRequestIsNew=true};
        var current=(await f.Read()).Cargo;
        var stale=current with{Revision=current.Revision-1,Items=[current.Items.Single() with{InstanceId=Guid.NewGuid()}]};
        var seen=new LocalGuildCargoViewing(f.Account.OwnerGuid,f.Account.Epoch,f.Account.Selected!.Id,stale);
        await session.SubmitAsync(new Viewed(seen),token);
        var donation=LocalGuildGrowthHostTests.Packet(17,20,LocalGuildGrowthHostTests.ChatBody("/公会捐献 1000"));
        foreach(bool fresh in new[]{true,false})
        {
            var result=await routes[17].HandleAsync(donation,context with{NativeRequestIsNew=fresh},token);
            Check.Equal(fresh?"LocalGuildGrowthChanged":"LocalGuildGrowthReplayed",result.Outcome);
            Check.False(frames.Any(p=>p.Opcode==237));
            Check.Equal(seen,session.Snapshot.Get<LocalGuildCargoViewing>());
        }
        var members=LocalGuildGrowthHostTests.Packet(753,21,new PacketWriter().U32(16).Bytes());
        Check.Equal("LocalGuildGrowthChanged",(await routes[753].HandleAsync(members,context with{NativeRequestPosition=21},token)).Outcome);
        Check.False(frames.Any(p=>p.Opcode==237));
        Check.Equal(seen,session.Snapshot.Get<LocalGuildCargoViewing>());
        var expansion=LocalGuildGrowthHostTests.Packet(753,22,new PacketWriter().U32(11).Bytes());
        Check.Equal("LocalGuildGrowthChanged",(await routes[753].HandleAsync(expansion,context with{NativeRequestPosition=22},token)).Outcome);
        Check.Equal(1,frames.Count(p=>p.Opcode==237));
        var refreshed=session.Snapshot.Get<LocalGuildCargoViewing>()!.Cargo;
        Check.Equal((ushort)24,refreshed.Capacity);
        Check.True(LocalItemRules.Same(current.Items.Single(),refreshed.Items.Single()));
    }

    private static async Task Guardian()
    {
        using var deadline=new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var token=deadline.Token;
        var executor=new Executor();
        await using var session=new GameSession(16,executor);
        await using var f=await LocalGuildGrowthMySqlTests.Fixture.Create(token,owner:session.Id);
        var definition=LocalGuildGrowthCatalog.Parse(LocalGuildGrowthTests.GuildText,LocalGuildGrowthTests.GuardianReformText);
        executor.Growth=new LocalGuildExecutor(f.Store,f.Store,new GuildCatalog(LocalGuildMembershipMySqlTests.Definition),
            new LocalGuildGrowthExecutor(f.Store,f.Store,new Catalog(definition),new FoundationExecutor()));
        await session.SubmitAsync(new Seed(f.Participant),token);
        await using var server=new TcpServer(new(){ChannelPort=0,GamePort=0,MaximumConnections=1,ReceiveQueueCapacity=16,SendQueueCapacity=16,SessionQueueCapacity=16},
            new RouteRegistry(LocalGuildModule.Routes().Concat(LocalGuildGrowthModule.Routes())),new MemorySink(),NullLogger.Instance,()=>session,socialTownPresence:false);
        await server.StartAsync(token);
        using var socket=new Socket(AddressFamily.InterNetwork,SocketType.Stream,ProtocolType.Tcp){NoDelay=true};
        using var cancel=token.Register(socket.Dispose);
        await socket.ConnectAsync(IPAddress.Loopback,server.GamePort,token);
        await Check.Eventually(()=>server.ActiveConnections==1);
        await Query(339,20,0);
        var request=new byte[69];
        Array.Fill(request,(byte)0xAD,0,13);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(request.AsSpan(13),1);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(request.AsSpan(17),400001060);
        await LocalEntryTests.Send(socket,1762,request,21);
        var denied=await LocalEntryTests.ReadExpected(socket,1,1762,21);
        Check.Equal(9,denied.Body.Length);
        Check.True(BitConverter.ToUInt32(denied.Body,5)!=0);
        await LocalEntryTests.ReadExpected(socket,0,488,21);
        Check.Equal(0L,await f.Count("SELECT COUNT(*) FROM local_guild_progress_receipts"));
        await f.Sql("UPDATE local_guild_progress SET state_json=JSON_SET(CONVERT(state_json USING utf8mb4),'$.PublicFunds',100000,'$.GuildCrystal',1,'$.Experience',1350000)");
        long earliest=DateTimeOffset.UtcNow.AddDays(5).ToUnixTimeSeconds();
        await LocalEntryTests.Send(socket,1762,request,22);
        Check.Bytes([1,1,0,0,0,0,0,0,0],(await LocalEntryTests.ReadExpected(socket,1,1762,22)).Body);
        await LocalEntryTests.ReadExpected(socket,0,70,22);
        var table=await LocalEntryTests.ReadExpected(socket,0,1819,22);
        int until=BitConverter.ToInt32(table.Body,8);
        Check.True(until>=earliest&&until<=DateTimeOffset.UtcNow.AddDays(5).ToUnixTimeSeconds());
        await Query(1761,23,until);
        Check.Equal(1L,await f.Count("SELECT COUNT(*) FROM local_guild_progress_receipts"));
        var state=await f.Read();
        Check.Equal(0U,state.Progress.PublicFunds);
        Check.Equal(0U,state.Progress.GuildCrystal);
        Check.True(session.Snapshot.Active);
        await server.StopAsync();

        async Task Query(ushort opcode,ushort sequence,int expectedDeadline)
        {
            await LocalEntryTests.Send(socket,opcode,[],sequence);
            await LocalEntryTests.ReadExpected(socket,0,70,sequence);
            Check.Bytes([1],(await LocalEntryTests.ReadExpected(socket,0,127,sequence)).Body);
            var table=(await LocalEntryTests.ReadExpected(socket,0,1819,sequence)).Body;
            Check.Equal(128,table.Length);
            for(int i=0;i<8;i++)
            {
                Check.Equal(400001060U+(uint)i,BitConverter.ToUInt32(table,16*i));
                Check.Equal(1,BitConverter.ToInt32(table,16*i+4));
                Check.Equal(i==0?expectedDeadline:0,BitConverter.ToInt32(table,16*i+8));
                Check.Equal(0,BitConverter.ToInt32(table,16*i+12));
            }
        }
    }
    private static async Task Donation()
    {
        using var deadline=new CancellationTokenSource(TimeSpan.FromSeconds(60));var token=deadline.Token;
        var executor=new Executor();await using var session=new GameSession(16,executor);
        await using var f=await LocalGuildGrowthMySqlTests.Fixture.Create(token,owner:session.Id);
        var definition=LocalGuildGrowthCatalog.Parse(LocalGuildGrowthTests.GuildText,LocalGuildGrowthTests.GuardianReformText);
        executor.Growth=new LocalGuildGrowthExecutor(f.Store,f.Store,new Catalog(definition),
            new LocalChatExecutor(f.Store,f.Store,new Templates(),new FoundationExecutor()));
        await session.SubmitAsync(new Seed(f.Participant),token);long gold=f.Assets.Gold;var before=await f.Read();
        await using var world=new LocalPartyWorld();var sink=new MemorySink();
        await using var server=new TcpServer(new(){ChannelPort=0,GamePort=0,MaximumConnections=1,ReceiveQueueCapacity=16,SendQueueCapacity=16,SessionQueueCapacity=16},
            new RouteRegistry(LocalGuildGrowthModule.Routes(new LocalChatModule(world,f.Store).Routes())),sink,NullLogger.Instance,()=>session,socialTownPresence:false);
        await server.StartAsync(token);
        using var socket=new Socket(AddressFamily.InterNetwork,SocketType.Stream,ProtocolType.Tcp){NoDelay=true};
        using var cancel=token.Register(socket.Dispose);await socket.ConnectAsync(IPAddress.Loopback,server.GamePort,token);
        await Check.Eventually(()=>server.ActiveConnections==1);
        byte[] body=LocalGuildGrowthHostTests.ChatBody("/公会捐献 1000");
        await LocalEntryTests.Send(socket,17,body,17);await Success(17);
        Sync();var first=await f.Read();Check.Equal(gold-1000,f.Assets.Gold);Check.Equal(before.Progress.LegacyGoldFund+1000,first.Progress.LegacyGoldFund);
        Check.Equal(before.Progress.PublicFunds,first.Progress.PublicFunds);Check.Equal(before.Progress.GuildPoints,first.Progress.GuildPoints);
        Check.Equal(1L,await f.Count("SELECT COUNT(*) FROM local_guild_progress_receipts"));string committed=await f.Facts();
        await LocalEntryTests.Send(socket,17,body,17);await Success(17);Sync();Check.Equal(committed,await f.Facts());
        await LocalEntryTests.Send(socket,17,LocalGuildGrowthHostTests.ChatBody("/公会捐献 2000"),17);
        Check.Bytes([0,0,0],(await LocalEntryTests.ReadExpected(socket,1,17,17)).Body);
        await LocalEntryTests.ReadExpected(socket,0,488,17);Sync();Check.Equal(committed,await f.Facts());
        await LocalEntryTests.Send(socket,17,LocalGuildGrowthHostTests.ChatBody("Hello"),18);
        Check.Bytes([1],(await LocalEntryTests.ReadExpected(socket,1,17,18)).Body);
        await LocalEntryTests.ReadExpected(socket,0,12,0);Sync();Check.Equal(committed,await f.Facts());
        var personal=f.Assets;var account=f.Account;uint points=(await f.Read()).Progress.GuildPoints;
        byte[] expansion=LocalGuildGrowthHostTests.ChatBody("/公会扩容 500",6);
        await LocalEntryTests.Send(socket,17,expansion,19);await Expanded(19);Sync();
        var expanded=await f.Read();Check.Equal((ushort)500,expanded.Progress.MemberCapacity);
        Check.Equal(points-definition.Contents[16].Price,expanded.Progress.GuildPoints);
        Check.True(LocalItemRules.SameAssets(personal,f.Assets));Check.Equal(personal.Revision,f.Assets.Revision);
        Check.True(LocalAssetsRules.SameAccountFacts(account,f.Account));
        Check.Equal(2L,await f.Count("SELECT COUNT(*) FROM local_guild_progress_receipts"));committed=await f.Facts();
        await LocalEntryTests.Send(socket,17,expansion,19);await Expanded(19);Sync();Check.Equal(committed,await f.Facts());
        await LocalEntryTests.Send(socket,17,LocalGuildGrowthHostTests.ChatBody("/公会扩容 700",6),19);
        Check.Bytes([0,0,0],(await LocalEntryTests.ReadExpected(socket,1,17,19)).Body);
        await LocalEntryTests.ReadExpected(socket,0,488,19);Sync();Check.Equal(committed,await f.Facts());
        Check.True(session.Snapshot.Active);await server.StopAsync();
        async Task Expanded(ushort sequence)
        {
            Check.Bytes([1],(await LocalEntryTests.ReadExpected(socket,1,17,sequence)).Body);
            await LocalEntryTests.ReadExpected(socket,0,70,sequence);
            var notice=await LocalEntryTests.ReadExpected(socket,0,488,sequence);var reader=new PacketReader(notice.Body);
            Check.Equal((byte)0,reader.U8());string text=System.Text.Encoding.GetEncoding(936).GetString(reader.Block(4096));
            Check.True(text.Contains("当前会员容量：500人",StringComparison.Ordinal));
            Check.True(text.Contains("公会点余额："+(points-definition.Contents[16].Price),StringComparison.Ordinal));
        }
        async Task Success(ushort sequence)
        {
            Check.Bytes([1],(await LocalEntryTests.ReadExpected(socket,1,17,sequence)).Body);
            await LocalEntryTests.ReadExpected(socket,0,70,sequence);
            await LocalEntryTests.ReadExpected(socket,0,13,sequence);
            await LocalEntryTests.ReadExpected(socket,0,488,sequence);
        }
        void Sync()=>f.Participant=new(session.Snapshot.Get<LocalAccountSnapshot>()!,session.Snapshot.Get<LocalAssetsSnapshot>()!);
    }
}
