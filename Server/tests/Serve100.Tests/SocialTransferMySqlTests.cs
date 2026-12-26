using System.Collections.Immutable;
using System.Text.Json;
using Serve100.Game;
using Serve100.Infrastructure.Storage;
using Serve100.Infrastructure.Resources;

namespace Serve100.Tests;

internal static partial class SocialTransferMySqlTests
{
    public static IEnumerable<(string, Func<Task>)> MySqlCases()
    {
        if(Environment.GetEnvironmentVariable("DNF110_PVF_PATH") is {Length:>0} path
            &&Environment.GetEnvironmentVariable("DNF110_PROFILE_PATH") is {Length:>0} profile)
        {
            yield return ("110CN wisdom product trade MySQL rollback and cold read preserve UID seal and five detail bytes",()=>WisdomTrade(path,profile,false));
            yield return ("110CN C05 special trade MySQL sealed remodel weapon rollback and cold read preserve all attributes",()=>WisdomTrade(path,profile,true));
        }
        yield return ("MySQL Weiyang player trade commits dedicated containers UID shared positions and once-account binding atomically",WeiyangTrade);
        yield return ("Cross account player mail atomically preserves full and split UID and rejects stale owners", Mail);
        yield return ("Cross account trade commits both wallets full keys split UID and receipts together", Trade);
        yield return ("Cross account trade rejects timed items after SQL lock waits and immediately before prepared commit", TimedTrade);
    }

    private static async Task Mail()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = deadline.Token;
        await using var database = await MySqlTestDatabase.CreateAsync(token);
        await using var lease = await MySqlLocalEntryTests.Activate(database);
        var store = new MySqlStateStore(lease);
        var policy = new PlayerMailTests.Policy();
        store.BindAssetCarryPolicy(policy);
        var sender = await Create("cloud:1", "SocialSender");
        var recipient = await Create("cloud:2", "SocialReceiver");
        var assets = await store.ReadAssetsAsync(sender, token);
        var template = new LocalItemTemplate(110, LocalItemKind.Stackable, 121, 176, ushort.MaxValue, 10, 0, 1, ushort.MaxValue, new string('A', 64));
        using (var seed = await store.PrepareGameplayChangeAsync(sender, assets, sender.Selected! with { Level = 5 },
            LocalAssetsRules.PlanChange(sender, assets, [], [new(template, 10, new(0, 0))], new(Gold: 100000)), token))
        { seed.Commit(); sender = seed.ProposedAccount; assets = seed.ProposedAssets; }
        var recipientAssets = await store.ReadAssetsAsync(recipient, token);
        var found = await store.FindSocialCharacterAsync("SocialReceiver", token);
        Check.Equal("cloud:2", found!.Account.Account);
        var senderParticipant = new LocalSocialParticipant(sender, assets);
        var recipientParticipant = new LocalSocialParticipant(recipient, recipientAssets);
        var split = Plan(4);
        string original = await Facts();
        using (var abandoned = await store.PrepareSocialTransferAsync(split, token)) { }
        Check.Equal(original, await Facts());
        await Sql("CREATE TRIGGER fail_social_recipient BEFORE UPDATE ON local_entry_characters FOR EACH ROW BEGIN IF OLD.account='cloud:2' THEN SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT='social rollback'; END IF; END");
        try
        {
            await Check.ThrowsAsync<LocalEntryPersistenceException>(async () => { using var failed = await store.PrepareSocialTransferAsync(split, token); });
            Check.Equal(original, await Facts());
        }
        finally { await Sql("DROP TRIGGER fail_social_recipient"); }
        using (var write = await store.PrepareSocialTransferAsync(split, token))
        {
            write.Commit(); senderParticipant = write.ProposedSender; recipientParticipant = write.ProposedRecipient;
            var attachment = write.ProposedRecipientCharacter.Gameplay.Mailbox.Mails.Single().Attachments.Single().Asset;
            Check.True(attachment.InstanceId != Guid.Empty && attachment.InstanceId != assets.Items.Single().InstanceId);
            Check.Equal(4U, attachment.Count);
        }
        Check.Equal(6U, senderParticipant.Assets!.Items.Single().Count);
        Check.Equal(assets.Items.Single().InstanceId, senderParticipant.Assets.Items.Single().InstanceId);
        Check.Equal(assets.Gold - 1000, senderParticipant.Assets.Gold);
        await Check.ThrowsAsync<LocalEntryLeaseException>(async () => { using var stale = await store.PrepareSocialTransferAsync(split, token); });
        var full = Plan(6);
        using (var write = await store.PrepareSocialTransferAsync(full, token))
        { write.Commit(); senderParticipant = write.ProposedSender; recipientParticipant = write.ProposedRecipient; }
        Check.True(senderParticipant.Assets!.Items.IsEmpty);
        var cold = new MySqlStateStore(lease); cold.BindAssetCarryPolicy(policy);
        var loaded = await cold.ReadLocalEntryAsync(recipient.OwnerGuid, recipient.Epoch, token);
        Check.Equal(2, loaded.Selected!.Gameplay.Mailbox.Mails.Length);
        Check.True(loaded.Selected.Gameplay.Mailbox.Mails.SelectMany(m => m.Attachments).Any(a => a.Asset.InstanceId == assets.Items.Single().InstanceId));
        var selecting=recipientParticipant.Account;
        using(var list=await store.PrepareSaveAsync(selecting,selecting with {Phase=LocalEntryPhase.CharacterList,Selected=null},false,token))
        {list.Commit();selecting=list.Proposed;}
        using(var create=await store.PrepareCreateAsync(selecting,"SocialOther",new(0,new(ImmutableDictionary<string,long>.Empty.Add("inventory_limit",10000)),new string('A',64)),1,token))
        {create.Commit();selecting=create.Proposed;}
        using(var select=await store.PrepareSaveAsync(selecting,selecting with {Phase=LocalEntryPhase.TownReady,Selected=selecting.Characters.Last()},false,token))
        {select.Commit();selecting=select.Proposed;}
        recipientParticipant=await store.ReadSocialParticipantAsync(selecting,token);
        var otherAssets=recipientParticipant.Assets!;
        using(var write=await store.PrepareSocialTransferAsync(Plan(0),token))
        {
            write.Commit();senderParticipant=write.ProposedSender;recipientParticipant=write.ProposedRecipient;
            Check.Equal(otherAssets.Revision,write.ProposedRecipient.Assets!.Revision);
            Check.Equal(selecting.Selected!.Id,write.ProposedRecipient.Account.Selected!.Id);
            Check.Equal(3,write.ProposedRecipientCharacter.Gameplay.Mailbox.Mails.Length);
        }
        original=await Facts();
        using(var canceled=new CancellationTokenSource())
        using(var write=await store.PrepareSocialTransferAsync(Plan(0),canceled.Token))
        {
            canceled.Cancel();Check.Throws<OperationCanceledException>(()=>write.Commit());
        }
        Check.Equal(original,await Facts());
        await store.ReleaseOwnerAsync(recipientParticipant.Account.OwnerGuid,token);
        var offline=await store.FindSocialCharacterAsync("SocialReceiver",token);
        recipientParticipant=await store.ReadSocialParticipantAsync(offline!.Account,token);
        Check.True(recipientParticipant.Assets is null&&recipientParticipant.Account.OwnerGuid==Guid.Empty);
        var offlinePlan=Plan(0);
        using(var write=await store.PrepareSocialTransferAsync(offlinePlan,token))
        {write.Commit();senderParticipant=write.ProposedSender;recipientParticipant=write.ProposedRecipient;}
        using(var takeover=await store.PrepareLoginAsync(Guid.NewGuid(),"cloud:2",token))
        {
            takeover.Commit();Check.Equal(4,takeover.Proposed.Characters.Single(c=>c.Id==recipient.Selected!.Id).Gameplay.Mailbox.Mails.Length);
        }
        await Check.ThrowsAsync<LocalEntryLeaseException>(async()=>{using var stale=await store.PrepareSocialTransferAsync(Plan(0),token);});
        policy.Rule = LocalMailAttachmentRule.Account;
        Check.Throws<LocalPlayerMailRejectedException>(() => LocalPlayerMailRules.PlanToRecipient(sender, assets, recipient, recipient.Selected!.Id,
            new(3, recipient.Selected.Name, 0, [new(0, 121, 110, 1)], "bound"), policy, 1770000000, Guid.NewGuid()));

        LocalSocialTransferPlan Plan(uint count)
        {
            var mail = LocalPlayerMailRules.PlanToRecipient(senderParticipant.Account, senderParticipant.Assets!, recipientParticipant.Account,
                recipient.Selected!.Id, new(1, recipient.Selected.Name, 0, count==0?[]:[new(0, 121, 110, count)], "cross account"), policy, 1770000000, Guid.NewGuid());
            return new(senderParticipant, recipientParticipant, new(mail.Sender, mail.Assets),
                new(mail.Recipient, recipientParticipant.Assets), new LocalSocialPlayerMailProof(mail));
        }
        async Task<LocalAccountSnapshot> Create(string identity, string name)
        {
            LocalAccountSnapshot account;
            using (var login = await store.PrepareLoginAsync(Guid.NewGuid(), identity, token)) { login.Commit(); account = login.Proposed; }
            using (var list = await store.PrepareSaveAsync(account, account with { Phase = LocalEntryPhase.CharacterList }, false, token)) { list.Commit(); account = list.Proposed; }
            using (var create = await store.PrepareCreateAsync(account, name, new(0, new(ImmutableDictionary<string, long>.Empty.Add("inventory_limit", 10000)), new string('A', 64)), 1, token)) { create.Commit(); account = create.Proposed; }
            using var select = await store.PrepareSaveAsync(account, account with { Phase = LocalEntryPhase.TownReady, Selected = account.Characters.Single() }, false, token);
            select.Commit(); return select.Proposed;
        }
        async Task<string> Facts()
        {
            var first = await store.ReadSocialParticipantAsync(senderParticipant.Account, token);
            var second = await store.ReadSocialParticipantAsync(recipientParticipant.Account, token);
            return JsonSerializer.Serialize(new { first, second });
        }
        async Task Sql(string sql)
        {
            await using var db = await database.Factory.OpenAsync(token); using var command = db.CreateCommand();
            command.CommandText = sql; await command.ExecuteNonQueryAsync(token);
        }
    }

    private static async Task WisdomTrade(string path,string profile,bool weapon)
    {
        using var resources=new PvfResourceProvider(path,profile,budgetPolicy:ResourceBudgetPolicy.Client110);
        uint id=weapon?LocalPlayerTradeTests.WisdomSword:LocalPlayerTradeTests.WisdomBelt;
        var templates=new LocalPvfItemTemplates(resources);templates.Prepare([id]);
        var policy=new LocalPlayerMailPolicy(resources,templates);policy.Prepare([id]);
        using var deadline=new CancellationTokenSource(TimeSpan.FromSeconds(60));var token=deadline.Token;
        await using var database=await MySqlTestDatabase.CreateAsync(token);
        await using var lease=await MySqlLocalEntryTests.Activate(database);
        var store=new MySqlStateStore(lease);store.BindAssetCarryPolicy(policy);
        var grant=new LocalAssetGrant(templates.Get(id)!,1,new(321,8));
        var a=await CreateParticipant(store,"cloud:41","WizSender",10000,grant,token);
        var b=await CreateParticipant(store,"cloud:42","WizBuyer",20000,grant,token);
        // Seed a pre-existing remodelled item in this isolated fixture only.
        var uid=LocalItemRules.All(a.Assets!).Single().InstanceId;
        var row=weapon?LocalPlayerTradeTests.SpecialWeapon(grant.Template,uid):LocalPlayerTradeTests.SealedWisdom(grant.Template,uid);
        await using(var db=await database.Factory.OpenAsync(token))
        {
            using var seed=db.CreateCommand();
            var attributes=JsonSerializer.SerializeToNode(row.Attributes)!.AsObject();
            if(weapon&&LocalItemRules.ToWeapon(row).FrozenTemplate is {} frozen)
                attributes["FrozenWeaponTemplate"]=JsonSerializer.SerializeToNode(frozen);
            seed.CommandText=weapon
                ?"UPDATE local_weapon_assets SET attributes_json=@attr,raw119=@raw,detail=@detail WHERE instance_id=@uid"
                :"UPDATE local_item_assets SET attributes_json=@attr,raw119=@raw,detail=@detail WHERE instance_id=@uid";
            seed.Parameters.AddWithValue("@uid",row.InstanceId.ToString("N"));
            seed.Parameters.AddWithValue("@attr",JsonSerializer.SerializeToUtf8Bytes(attributes));
            seed.Parameters.AddWithValue("@raw",row.Raw119.ToArray());
            seed.Parameters.AddWithValue("@detail",row.Detail.ToArray());
            Check.Equal(1,await seed.ExecuteNonQueryAsync(token));
        }
        a=await store.ReadSocialParticipantAsync(a.Account,token);
        b=await store.ReadSocialParticipantAsync(b.Account,token);
        var proof=new LocalPlayerTradeProof(Guid.NewGuid(),[new(3,row,1)],[],0,5000,1770000000);
        var plan=LocalPlayerTradeRules.Plan(a,b,proof,policy);
        using(var abandoned=await store.PrepareSocialTransferAsync(plan,token)){}
        Check.Equal(JsonSerializer.Serialize(a),JsonSerializer.Serialize(await store.ReadSocialParticipantAsync(a.Account,token)));
        Check.Equal(JsonSerializer.Serialize(b),JsonSerializer.Serialize(await store.ReadSocialParticipantAsync(b.Account,token)));
        await Sql("CREATE TRIGGER fail_special_trade BEFORE UPDATE ON local_entry_characters FOR EACH ROW BEGIN IF OLD.account='cloud:42' THEN SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT='special trade rollback'; END IF; END");
        try
        {
            await Check.ThrowsAsync<LocalEntryPersistenceException>(async()=>{using var failed=await store.PrepareSocialTransferAsync(plan,token);});
        }
        finally{await Sql("DROP TRIGGER fail_special_trade");}
        Check.Equal(JsonSerializer.Serialize(a),JsonSerializer.Serialize(await store.ReadSocialParticipantAsync(a.Account,token)));
        Check.Equal(JsonSerializer.Serialize(b),JsonSerializer.Serialize(await store.ReadSocialParticipantAsync(b.Account,token)));
        using(var write=await store.PrepareSocialTransferAsync(plan,token))
        {
            write.Commit();a=write.ProposedSender;b=write.ProposedRecipient;
        }
        var cold=new MySqlStateStore(lease);cold.BindAssetCarryPolicy(policy);
        var sender=await cold.ReadSocialParticipantAsync(a.Account,token);
        var buyer=await cold.ReadSocialParticipantAsync(b.Account,token);
        Check.Equal(15000L,sender.Assets!.Gold);
        Check.Equal(15000L,buyer.Assets!.Gold);
        Check.True(LocalItemRules.All(sender.Assets).IsEmpty);
        var items=LocalItemRules.All(buyer.Assets);
        Check.Equal(2,items.Length);
        Check.True(LocalItemRules.Same(row with {Slot=10,Raw119=row.Raw119.SetItem(0x60,0)},items.Single(r=>r.InstanceId==row.InstanceId)));
        Check.True(LocalItemRules.Same(row,sender.Account.Selected!.Gameplay.PlayerTradeReceipts[proof.TradeId].Given.Single().Source));
        Check.True(sender.Account.Selected!.Gameplay.PlayerTradeReceipts.ContainsKey(proof.TradeId));
        Check.True(buyer.Account.Selected!.Gameplay.PlayerTradeReceipts.ContainsKey(proof.TradeId));
        Check.Throws<InvalidDataException>(()=>LocalPlayerTradeRules.Plan(sender,buyer,proof,policy));
        async Task Sql(string sql)
        {
            await using var db=await database.Factory.OpenAsync(token);using var command=db.CreateCommand();command.CommandText=sql;await command.ExecuteNonQueryAsync(token);
        }
    }

    private static async Task Trade()
    {
        using var deadline=new CancellationTokenSource(TimeSpan.FromSeconds(60));var token=deadline.Token;
        await using var database=await MySqlTestDatabase.CreateAsync(token);
        await using var lease=await MySqlLocalEntryTests.Activate(database);
        var store=new MySqlStateStore(lease);var policy=new PlayerMailTests.Policy();store.BindAssetCarryPolicy(policy);
        var template=new LocalItemTemplate(110,LocalItemKind.Stackable,121,176,ushort.MaxValue,10,0,1,ushort.MaxValue,new string('A',64));
        var grant=new LocalAssetGrant(template,10,new(0,0));
        var first=await CreateParticipant(store,"cloud:11","TradeFirst",100000,grant,token);
        // A different tradable template keeps the full UID transfer distinct from stack merging.
        var second=await CreateParticipant(store,"cloud:12","TradeSecond",50000,grant with {Template=template with {TemplateId=130}},token);
        Guid firstUid=first.Assets!.Items.Single().InstanceId,secondUid=second.Assets!.Items.Single().InstanceId;
        string originalKey=secondUid.ToString("N").ToUpperInvariant();
        await Sql($"UPDATE local_item_assets SET instance_id='{originalKey}' WHERE account='cloud:12' AND instance_id='{secondUid:N}'");
        var proof=new LocalPlayerTradeProof(Guid.NewGuid(),[new(3,first.Assets.Items.Single(),4)],[new(3,second.Assets.Items.Single(),10)],1000,700,1770000000);
        var plan=LocalPlayerTradeRules.Plan(first,second,proof,policy);
        await Check.ThrowsAsync<InvalidDataException>(async()=>{using var invalid=await store.PrepareSocialTransferAsync(plan with {Proof=new UnregisteredProof()},token);});
        string original=await Facts();
        await Sql("CREATE TRIGGER fail_trade_recipient BEFORE UPDATE ON local_entry_characters FOR EACH ROW BEGIN IF OLD.account='cloud:12' THEN SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT='trade rollback'; END IF; END");
        try
        {
            await Check.ThrowsAsync<LocalEntryPersistenceException>(async()=>{using var failed=await store.PrepareSocialTransferAsync(plan,token);});
            Check.Equal(original,await Facts());
        }
        finally{await Sql("DROP TRIGGER fail_trade_recipient");}
        // A full transfer changes the original row's owner; it must not delete
        // and reconstruct the existing instance while transferring ownership.
        await Sql("CREATE TRIGGER reject_trade_delete BEFORE DELETE ON local_item_assets FOR EACH ROW SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT='full UID must move by update'");
        try
        {
            using var write=await store.PrepareSocialTransferAsync(plan,token);write.Commit();first=write.ProposedSender;second=write.ProposedRecipient;
        }
        finally{await Sql("DROP TRIGGER reject_trade_delete");}
        Check.Equal(99700L,first.Assets!.Gold);Check.Equal(50300L,second.Assets!.Gold);
        Check.Equal(0L,first.Account.Selected!.Gameplay.PlayerTradeReceipts[proof.TradeId].Fee);
        Check.Equal(0L,second.Account.Selected!.Gameplay.PlayerTradeReceipts[proof.TradeId].Fee);
        Check.Equal(6U,first.Assets.Items.Single(a=>a.InstanceId==firstUid).Count);
        Check.Equal(10U,first.Assets.Items.Single(a=>a.InstanceId==secondUid).Count);
        var received=second.Assets.Items.Single();Check.Equal(4U,received.Count);
        Check.True(received.InstanceId!=Guid.Empty&&received.InstanceId!=firstUid&&received.InstanceId!=secondUid);
        Check.Equal(plan.Sender.Account.AssetRevision,first.Account.AssetRevision);
        Check.Equal(plan.Recipient.Account.AssetRevision,second.Account.AssetRevision);
        Check.Equal(plan.Sender.Assets!.Cera,first.Assets.Cera);Check.Equal(plan.Recipient.Assets!.Cera,second.Assets.Cera);
        Check.True(first.Account.Selected!.Gameplay.PlayerTradeReceipts.ContainsKey(proof.TradeId));
        Check.True(second.Account.Selected!.Gameplay.PlayerTradeReceipts.ContainsKey(proof.TradeId));
        await using(var db=await database.Factory.OpenAsync(token))
        {
            using var query=db.CreateCommand();query.CommandText="SELECT instance_id FROM local_item_assets WHERE account='cloud:11' AND instance_id=@uid";
            query.Parameters.AddWithValue("@uid",System.Text.Encoding.UTF8.GetBytes(originalKey));
            Check.Equal(originalKey,System.Text.Encoding.UTF8.GetString((byte[])(await query.ExecuteScalarAsync(token))!));
        }
        await Check.ThrowsAsync<LocalEntryLeaseException>(async()=>{using var stale=await store.PrepareSocialTransferAsync(plan,token);});
        var cold=new MySqlStateStore(lease);cold.BindAssetCarryPolicy(policy);
        var coldFirst=await cold.ReadSocialParticipantAsync(first.Account,token);
        var coldSecond=await cold.ReadSocialParticipantAsync(second.Account,token);
        Check.Equal(JsonSerializer.Serialize(first),JsonSerializer.Serialize(coldFirst));
        Check.Equal(JsonSerializer.Serialize(second),JsonSerializer.Serialize(coldSecond));

        async Task<string> Facts()=>JsonSerializer.Serialize(new {first=await store.ReadSocialParticipantAsync(first.Account,token),second=await store.ReadSocialParticipantAsync(second.Account,token)});
        async Task Sql(string sql)
        {
            await using var db=await database.Factory.OpenAsync(token);using var command=db.CreateCommand();command.CommandText=sql;await command.ExecuteNonQueryAsync(token);
        }
    }

    private sealed class Clock(long initial) : TimeProvider
    {
        public long Seconds=initial;
        public override DateTimeOffset GetUtcNow()=>DateTimeOffset.FromUnixTimeSeconds(Interlocked.Read(ref Seconds));
    }
    private static async Task TimedTrade()
    {
        using var deadline=new CancellationTokenSource(TimeSpan.FromSeconds(60));var token=deadline.Token;
        await using var database=await MySqlTestDatabase.CreateAsync(token);
        await using var lease=await MySqlLocalEntryTests.Activate(database);
        var policy=new PlayerTradeHostTests.Policy();var template=policy.TradeTemplate(490707980)!;
        long end=template.ResourceExpiration!.Value,start=end-1;
        var clock=new Clock(start);var store=new MySqlStateStore(lease,clock);store.BindAssetCarryPolicy(policy);
        var grant=LocalGiftBoxRules.Grant(template,1,clock.GetUtcNow());
        var a=await CreateParticipant(store,"cloud:21","ExpiryFirst",10000,grant,token);
        var b=await CreateParticipant(store,"cloud:22","ExpirySecond",10000,grant,token);
        var proof=new LocalPlayerTradeProof(Guid.NewGuid(),[],[new(3,b.Assets!.Items.Single(),1)],1000,0,start);
        var plan=LocalPlayerTradeRules.Plan(a,b,proof,policy);
        var original=await Facts();
        await using(var blocker=await database.Factory.OpenAsync(token))
        await using(var tx=await blocker.BeginTransactionAsync(token))
        {
            using var command=blocker.CreateCommand();command.Transaction=tx;
            command.CommandText="SELECT id FROM local_entry_characters WHERE id=@id FOR UPDATE";
            command.Parameters.AddWithValue("@id",a.Account.Selected!.Id);await command.ExecuteScalarAsync(token);
            var pending=store.PrepareSocialTransferAsync(plan,token).AsTask();
            command.CommandText="SELECT COUNT(*) FROM information_schema.processlist WHERE db=DATABASE() AND id<>CONNECTION_ID() AND info LIKE 'SELECT id FROM local_entry_characters%FOR UPDATE%'";
            while(Convert.ToInt64(await command.ExecuteScalarAsync(token))==0)
            {
                if(pending.IsCompleted){using var unexpected=await pending;throw new InvalidOperationException("Trade prepare bypassed the held participant lock");}
                await Task.Delay(15,token);
            }
            Interlocked.Exchange(ref clock.Seconds,end);
            await tx.RollbackAsync(token);
            await Check.ThrowsAsync<LocalPlayerTradeItemExpiredException>(async()=>{using var rejected=await pending;});
        }
        Check.Equal(original,await Facts());
        Interlocked.Exchange(ref clock.Seconds,start);
        using(var prepared=await store.PrepareSocialTransferAsync(plan,token))
        {
            Interlocked.Exchange(ref clock.Seconds,end);
            Check.Throws<LocalPlayerTradeItemExpiredException>(prepared.Commit);
        }
        Check.Equal(original,await Facts());
        async Task<string> Facts()=>JsonSerializer.Serialize(new {a=await store.ReadSocialParticipantAsync(a.Account,token),b=await store.ReadSocialParticipantAsync(b.Account,token)});
    }
    private static async Task<LocalSocialParticipant> CreateParticipant(MySqlStateStore store,string identity,string name,long gold,LocalAssetGrant grant,CancellationToken token)
    {
        LocalAccountSnapshot account;
        using(var login=await store.PrepareLoginAsync(Guid.NewGuid(),identity,token)){login.Commit();account=login.Proposed;}
        using(var list=await store.PrepareSaveAsync(account,account with {Phase=LocalEntryPhase.CharacterList},false,token)){list.Commit();account=list.Proposed;}
        using(var create=await store.PrepareCreateAsync(account,name,new(0,new(ImmutableDictionary<string,long>.Empty.Add("inventory_limit",10000)),new string('A',64)),1,token)){create.Commit();account=create.Proposed;}
        using(var select=await store.PrepareSaveAsync(account,account with {Phase=LocalEntryPhase.TownReady,Selected=account.Characters.Single()},false,token)){select.Commit();account=select.Proposed;}
        var assets=await store.ReadAssetsAsync(account,token);
        using var seed=await store.PrepareGameplayChangeAsync(account,assets,account.Selected! with {Level=5},
            LocalAssetsRules.PlanChange(account,assets,[],[grant],new(Gold:gold)),token);
        seed.Commit();return new(seed.ProposedAccount,seed.ProposedAssets);
    }
    private sealed record UnregisteredProof : LocalSocialTransferProof
    {
        public override void Validate(LocalSocialTransferPlan plan,ILocalPlayerMailPolicy policy) { }
        public override void ValidateMaterialized(LocalSocialTransferPlan plan,IPreparedLocalSocialTransferWrite prepared) { }
    }
}
