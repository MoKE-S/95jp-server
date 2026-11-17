using System.Collections.Immutable;
using System.Data.Common;
using System.Text.Json;
using DfoServer.Game.Accounts;
using DfoServer.Game.Adventure;
using DfoServer.Game.Auction;
using DfoServer.Game.Auth;
using DfoServer.Game.Characters;
using DfoServer.Game.Inventory.Models;
using DfoServer.Game.Pvp;
using DfoServer.Game.Session;
using DfoServer.Game.Social;
using DfoServer.GameWorld.Items;
using DfoServer.GameWorld.Towns;
using DfoServer.Persistence;
using DfoServer.Testing;
using Microsoft.Data.Sqlite;
using MySqlConnector;

namespace DfoServer;

internal static class SocialPvpStorageTests
{
    sealed record Fixture(string Purpose, string ConnectionString);
    delegate T Work<T>(DbConnection db, DbTransaction tx, out bool commit);

    internal static Task RunAsync(string? config)
    {
        int before = TestCheck.Count;
        string root = Path.Combine(Path.GetTempPath(), "social-pvp-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(root);
        try
        {
            string control = Path.Combine(root, "control.db"); AccountDatabase storage;
            if (config is null) storage = new SqliteAccountDatabase(control);
            else
            {
                var fixture = JsonSerializer.Deserialize<Fixture>(File.ReadAllText(config)) ?? throw new InvalidDataException("Social fixture required");
                if (fixture.Purpose != "isolated-r95-social-pvp-tests" || !new MySqlConnectionStringBuilder(fixture.ConnectionString).Database.StartsWith("r95_progress_", StringComparison.Ordinal))
                    throw new InvalidDataException("Explicit isolated social/PvP fixture required");
                storage = new MariaDbAccountDatabase(fixture.ConnectionString);
            }
            Contract(storage, new CharacterRepository(control));
            if (config is null)
            {
                SocialTests.RunCore(); PvpRatingSettlementTests.RunCore(); PvpTotalRatingSettlementTests.RunCore();
                PvpTotalTeamTests.RunCore(); PvpPrivateCharacterTests.Run(includeMigrations: false);
                PvpTrainingSkillsTests.Run(); PvpTrainingSessionTests.Run(); AuctionListingTests.Run();
            }
            else
            {
                using var db = new SqliteConnection("Data Source=" + control + ";Pooling=False"); db.Open(); using var query = db.CreateCommand(); query.CommandText = "SELECT count(*) FROM characters";
                TestCheck.That(Convert.ToInt64(query.ExecuteScalar()) == 0, "Maria社交/决斗及拍卖目录未暗写默认SQLite");
            }
        }
        finally { TestFiles.DeleteDirectory(root, true); }
        Console.WriteLine(JsonSerializer.Serialize(new { State = "social_pvp_storage_passed", Provider = config is null ? "SQLite" : "MariaDB", Assertions = TestCheck.Count - before, FullGameRuntime = false }));
        return Task.CompletedTask;
    }

    static void Contract(AccountDatabase storage, CharacterRepository repository)
    {
        string prefix = "s" + Guid.NewGuid().ToString("N")[..7]; var now = DateTimeOffset.UtcNow;
        var auth = new AuthenticationService(new AuthenticationRepository(storage), 100000); var owners = new AccountOwners();
        foreach (string suffix in new[] { "a", "b", "c" }) auth.Create(prefix + suffix, "social-fixture-password");
        using var a = owners.Acquire(prefix + "a", () => { }); using var b = owners.Acquire(prefix + "b", () => { }); using var c = owners.Acquire(prefix + "c", () => { });
        T Write<T>(AccountOwners.Lease owner, Work<T> work) => owner.Execute(() =>
        { using var db = storage.Open(); using var write = storage.BeginWrite(db, "SocialPvp.Contract"); var result = work(db, write.Transaction, out bool commit); if (commit) write.Transaction.Commit(); return result; });
        T Read<T>(Func<DbConnection, DbTransaction, T> read)
        { using var db = storage.Open(); using var tx = AccountDatabase.ReadSnapshot(db); return read(db, tx); }
        void Sql(string sql, params (string Name, object Value)[] values) => Write(a, (DbConnection db, DbTransaction tx, out bool commit) =>
        { using var query = db.CreateCommand(); query.Transaction = tx; query.CommandText = sql; foreach (var (name, value) in values) AccountDatabase.Bind(query, name, value is string text ? storage.AccountValue(text) : value); query.ExecuteNonQuery(); commit = true; return true; });
        var point = new Location(1, 0, 10, 10);
        Character[] Create(AccountOwners.Lease owner, string suffix) => Enumerable.Range(0, 3).Select(i => Write(owner, (DbConnection db, DbTransaction tx, out bool commit) =>
        { commit = true; return repository.CreateInTransaction(db, tx, owner, new(prefix + suffix + i, point, point) { Level = 95, Job = (byte)i, GrowType = 33,
            Inventory = i == 0 ? new([new(0, new(InventoryListType.Main, 121), new(PvpTotalTeamRename.CardId, ItemKind.Material, 3))]) : InventorySnapshot.Empty }); })).ToArray();
        var aa = Create(a, "A"); var bb = Create(b, "B"); var cc = Create(c, "C");
        Character Load(AccountOwners.Lease owner, ushort id) => Read((db, tx) => CharacterRepository.ReadProgress(db, CharacterRepository.ListDirectory(db, tx, owner.Account).Single(row => row.Id == id), tx));
        // 此段只测已捕获actor的SQL参与者；真实Session/epoch门禁另由既有SocialTests覆盖，不宣称Maria在线装配。
        var towns = new TownCatalog(new Dictionary<(byte, byte), TownArea>(), point, point, new TownDock(0, [], []), [], new Dictionary<uint, uint[]>());
        var actorA = new SocialActor(a, new GameSession(repository, towns, a), aa[0], 0);
        var actorB = new SocialActor(b, new GameSession(repository, towns, b), bb[0], 0);
        var actorC = new SocialActor(c, new GameSession(repository, towns, c), cc[0], 0);
        AccountFriendGroup[] groups = [new(0, "一组"), new(1, "二组"), new(2, "三组"), new(3, "四组")];
        Write(a, (DbConnection db, DbTransaction tx, out bool commit) => repository.SaveAccountGroupsInTransaction(db, tx, out commit, actorA, groups));
        TestCheck.That(Read((db, tx) => repository.AccountGroupsInTransaction(db, tx, actorA)).SequenceEqual(groups), "分组保留四槽中文与图标");
        Fault(storage, "account_social_groups", "INSERT", true);
        try { RejectDb(() => Write(a, (DbConnection db, DbTransaction tx, out bool commit) => repository.SaveAccountGroupsInTransaction(db, tx, out commit, actorA, groups.Select(row => row with { Icon = 7 }).ToArray())), "分组插入失败回滚前面的删除"); }
        finally { Fault(storage, "account_social_groups", "INSERT", false); }
        TestCheck.That(Read((db, tx) => repository.AccountGroupsInTransaction(db, tx, actorA)).SequenceEqual(groups), "分组晚失败保留完整旧配置");
        TestCheck.That(Read((db, tx) => repository.FindSocialPersonInTransaction(db, tx, bb[0].Name.ToUpperInvariant(), false))?.Id == bb[0].Id, "角色名查询维持完整ASCII NOCASE");
        Fault(storage, "characters", "UPDATE", true, b.Account);
        try { RejectDb(() => Write(a, (DbConnection db, DbTransaction tx, out bool commit) => repository.ChangeCharacterLinkInTransaction(db, tx, out commit, actorA, bb[0].Name, true, false, "备注", now)), "拉黑计数末段失败回滚新关系"); }
        finally { Fault(storage, "characters", "UPDATE", false); }
        TestCheck.That(!Read((db, tx) => repository.IsBlockedInTransaction(db, tx, aa[0].Id, bb[0].Id)) && Load(b, bb[0].Id).BlacklistCount == 0, "失败拉黑不留关系或计分");
        var blocked = Write(a, (DbConnection db, DbTransaction tx, out bool commit) => repository.ChangeCharacterLinkInTransaction(db, tx, out commit, actorA, bb[0].Name.ToUpperInvariant(), true, false, "备注", now));
        TestCheck.That(blocked.Accepted && Load(b, bb[0].Id).BlacklistCount == 1, "合法拉黑同时保存关系和被拉黑计分");
        TestCheck.That(Write(a, (DbConnection db, DbTransaction tx, out bool commit) => repository.UpdateSocialMemoInTransaction(db, tx, out commit, actorA, bb[0].Name.ToUpperInvariant(), "新备注", true, 0)).Accepted &&
            Read((db, tx) => repository.CharacterLinksInTransaction(db, tx, aa[0].Id, true)).Single().Memo == "新备注", "角色备注同样保留ASCII查找和完整文本");
        Write(a, (DbConnection db, DbTransaction tx, out bool commit) => repository.ChangeCharacterLinkInTransaction(db, tx, out commit, actorA, bb[0].Name, true, true, "", now));
        TestCheck.That(Load(b, bb[0].Id).BlacklistCount == 0, "解除黑名单恢复原计分，无永久拒绝");
        var adventure = AdventureCoreTests.SyntheticCatalog();
        foreach (var owner in new[] { a, b, c }) Write(owner, (DbConnection db, DbTransaction tx, out bool commit) => repository.InitializeAdventureInTransaction(db, tx, out commit, owner, adventure, now));
        string teamNameA = prefix + "甲", teamNameB = prefix + "乙";
        Sql("UPDATE account_adventures SET name=@name,name_initialized=1 WHERE account=@account", ("@name", teamNameA), ("@account", a.Account));
        Sql("UPDATE account_adventures SET name=@name,name_initialized=1 WHERE account=@account", ("@name", teamNameB), ("@account", b.Account));
        SocialResult Request(SocialActor actor) => Write(actor.Owner, (DbConnection db, DbTransaction tx, out bool commit) => repository.RequestAccountFriendInTransaction(db, tx, out commit, actor, teamNameB, "申请", 1, "发送方", now));
        TestCheck.That(Request(actorA).Accepted, "账号好友申请保存真实双方账号");
        Fault(storage, "account_social_requests", "DELETE", true);
        try { RejectDb(() => Write(b, (DbConnection db, DbTransaction tx, out bool commit) => repository.ResolveAccountFriendInTransaction(db, tx, out commit, actorB, teamNameA, true, false, false, "接收方", 2)), "接受申请末段失败回滚双向好友"); }
        finally { Fault(storage, "account_social_requests", "DELETE", false); }
        TestCheck.That(Read((db, tx) => repository.AccountFriendsInTransaction(db, tx, a.Account)).Length == 0 && Read((db, tx) => repository.AccountFriendsInTransaction(db, tx, b.Account)).Length == 0 &&
            Read((db, tx) => repository.AccountRequestsInTransaction(db, tx, b.Account)).Length == 1, "接受失败不留单向好友且保留原申请");
        TestCheck.That(Write(b, (DbConnection db, DbTransaction tx, out bool commit) => repository.ResolveAccountFriendInTransaction(db, tx, out commit, actorB, teamNameA, true, false, false, "接收方", 2)).Accepted &&
            Read((db, tx) => repository.AccountFriendsInTransaction(db, tx, a.Account)).Single().Memo == "发送方" && Read((db, tx) => repository.AccountFriendsInTransaction(db, tx, b.Account)).Single().Memo == "接收方", "双方完整备注/分组及删除申请原子提交");
        Write(a, (DbConnection db, DbTransaction tx, out bool commit) => repository.ObserveSocialAccountOnlineInTransaction(db, tx, out commit, a, 200));
        Write(a, (DbConnection db, DbTransaction tx, out bool commit) => repository.ObserveSocialAccountOnlineInTransaction(db, tx, out commit, a, 199));
        TestCheck.That(Read((db, tx) => repository.AccountLastSeenUnixInTransaction(db, tx, [a.Account]))[a.Account] == 200, "最近在线时刻单调且账号键不变");
        Write(a, (DbConnection db, DbTransaction tx, out bool commit) => repository.ResolveAccountFriendInTransaction(db, tx, out commit, actorA, teamNameB, false, true, false, "", 0));
        for (int i = 0; i < 99; i++)
        {
            string sender = prefix + "q" + i;
            Sql("INSERT INTO accounts(account_id,salt,password_hash,iterations) SELECT @seed,salt,password_hash,iterations FROM accounts WHERE account_id=@source", ("@seed", sender), ("@source", a.Account));
            Sql("INSERT INTO account_social_requests(source_account,target_account,message,created,memo,group_id) VALUES(@seed,@target,'fixture',1,'',0)", ("@seed", sender), ("@target", b.Account));
        }
        using (var barrier = new Barrier(2))
        {
            SocialResult Race(SocialActor actor) { if (!barrier.SignalAndWait(TimeSpan.FromSeconds(10))) throw new TimeoutException("Social race fixture did not start"); return Request(actor); }
            var first = Task.Run(() => Race(actorA)); var second = Task.Run(() => Race(actorC)); Task.WhenAll(first, second).GetAwaiter().GetResult();
            TestCheck.That(new[] { first.Result, second.Result }.Count(row => row.Accepted) == 1 && Read((db, tx) => repository.AccountRequestsInTransaction(db, tx, b.Account)).Length == 100,
                "两账号同时申请同一剩余名额只成功一个，不突破100上限");
            Sql("DELETE FROM account_social_requests WHERE target_account=@target", ("@target", b.Account));
            TestCheck.That(Request(first.Result.Accepted ? actorC : actorA).Accepted, "容量普通拒绝恢复后可再次申请");
        }

        var calculator = new PvpRatingCalculator(PvpRatingTests.Fixture());
        PvpArenaResultRecord Result() => new(Guid.NewGuid(), Guid.NewGuid(), 296, PvpArenaMode.Individual,
            [new(a.Account, aa[0].Id, 0, 0, PvpArenaOutcome.Win), new(b.Account, bb[0].Id, 1, 1, PvpArenaOutcome.Lose)], false, now.ToUnixTimeSeconds());
        var match = Result();
        PvpArenaResultRecord CommitMatch(PvpArenaResultRecord result) => Write(a, (DbConnection db, DbTransaction tx, out bool commit) => repository.CommitPvpArenaResultInTransaction(db, tx, out commit, a, result));
        PvpRatingSnapshot? Rating(AccountOwners.Lease owner, ushort id) => Read((db, tx) => repository.ReadPvpRatingInTransaction(db, tx, owner, id));
        PvpRatingClaim? Claim(AccountOwners.Lease owner, ushort id, Guid matchId) => Read((db, tx) => repository.ReadPvpRatingClaimInTransaction(db, tx, owner, id, matchId));
        Fault(storage, "character_pvp_rating_claims", "INSERT", true, b.Account);
        try { RejectDb(() => CommitMatch(match), "第二成员来源失败回滚整局和第一成员来源"); }
        finally { Fault(storage, "character_pvp_rating_claims", "INSERT", false); }
        TestCheck.That(Read((db, tx) => repository.ReadPvpArenaResultInTransaction(db, tx, a, match.MatchId)) is null && Claim(a, aa[0].Id, match.MatchId) is null, "决斗结果没有半份落库");
        CommitMatch(match); CommitMatch(match);
        Reject<InvalidOperationException>(() => CommitMatch(match with { FinishedAt = match.FinishedAt + 1 }), "同局冲突结果不覆盖已冻结事实");
        PvpRatingPlan Plan(AccountOwners.Lease owner, ushort id, Guid matchId)
        {
            var claim = Claim(owner, id, matchId)!; var before = Rating(owner, id) ?? new(0, calculator.Initial());
            return new(claim, before, calculator.Calculate(before.State, claim.Mode, claim.Outcome));
        }
        var plan = Plan(a, aa[0].Id, match.MatchId);
        PvpRatingReceipt Rate(AccountOwners.Lease owner, PvpRatingPlan selected) => Write(owner, (DbConnection db, DbTransaction tx, out bool commit) => repository.CommitPvpRatingInTransaction(db, tx, out commit, owner, selected));
        Fault(storage, "character_pvp_rating_claims", "UPDATE", true);
        try { RejectDb(() => Rate(a, plan), "个人评分末段回执失败回滚评分和版本"); }
        finally { Fault(storage, "character_pvp_rating_claims", "UPDATE", false); }
        TestCheck.That(Rating(a, aa[0].Id) is null && Claim(a, aa[0].Id, match.MatchId)!.Receipt is null, "失败个人结算不消费来源");
        var receipt = Rate(a, plan);
        TestCheck.That(receipt.Revision == 1 && receipt.Change.ExperienceDelta == 450 && Rating(b, bb[0].Id) is null && Rate(a, plan) == receipt, "本人450经验一次到账，回放原回执且不写对手");
        Reject<InvalidOperationException>(() => Rate(b, plan), "旧计划不能在另一账号下消费");
        var earlier = Result(); var later = Result(); CommitMatch(earlier); CommitMatch(later);
        var stale = Plan(a, aa[0].Id, later.MatchId);
        Reject<InvalidOperationException>(() => Rate(a, stale), "后局不能越过较早未消费来源");
        Rate(a, Plan(a, aa[0].Id, earlier.MatchId));
        Reject<InvalidOperationException>(() => Rate(a, stale), "较早来源到账后旧评分版本失效");
        Rate(a, Plan(a, aa[0].Id, later.MatchId));
        foreach (Guid id in new[] { match.MatchId, earlier.MatchId, later.MatchId }) Rate(b, Plan(b, bb[0].Id, id));
        TestCheck.That(Rating(a, aa[0].Id) is { Revision: 3, State.Experience: 1350 }, "按原顺序恢复全部未结局，不丢经验");

        ImmutableArray<CharacterRosterEntry> Roster(Character[] rows) => rows.Select(row => new CharacterRosterEntry(row.Id, row.Slot, row.Name, row.Job, row.GrowType, row.Level, [])).ToImmutableArray();
        PvpTotalTeam SaveTeam(AccountOwners.Lease owner, Character[] rows, string name) => Write(owner, (DbConnection db, DbTransaction tx, out bool commit) => repository.SavePvpTotalTeamInTransaction(db, tx, out commit, owner, null,
            new(Guid.NewGuid(), 0, name, rows.Select(row => (ushort?)row.Id).ToImmutableArray()), Roster(rows)))!;
        var teamA = SaveTeam(a, aa, prefix + "TA"); var teamB = SaveTeam(b, bb, prefix + "TB");
        var initial = new PvpRatingSnapshot(0, calculator.Initial());
        var total = new PvpArenaResultRecord(Guid.NewGuid(), Guid.NewGuid(), 296, PvpArenaMode.Individual,
            [new(a.Account, aa[0].Id, 0, 0, PvpArenaOutcome.Win) { TotalTeam = teamA, Rating = initial },
             new(b.Account, bb[0].Id, 1, 1, PvpArenaOutcome.Lose) { TotalTeam = teamB, Rating = initial }], false, now.ToUnixTimeSeconds()) { RatingMode = PvpRatingMode.Total };
        CommitMatch(total);
        var totalClaim = Read((db, tx) => repository.ReadPvpTotalRatingClaimInTransaction(db, tx, a, total.MatchId))!;
        var characterPlans = aa.Select(row => { var source = Claim(a, row.Id, total.MatchId)!; var before = Rating(a, row.Id) ?? new(0, calculator.Initial()); return new PvpRatingPlan(source, before, calculator.CalculateTotalCharacterExperience(before.State, source.Outcome)); }).ToImmutableArray();
        var totalPlan = new PvpTotalRatingPlan(totalClaim, calculator.Calculate(initial.State, PvpRatingMode.Total, totalClaim.Outcome, totalClaim.Opponent), characterPlans);
        PvpTotalRatingReceipt RateTeam() => Write(a, (DbConnection db, DbTransaction tx, out bool commit) => repository.CommitPvpTotalRatingInTransaction(db, tx, out commit, a, totalPlan));
        Fault(storage, "account_pvp_total_rating_claims", "UPDATE", true);
        try { RejectDb(() => RateTeam(), "总力末段回执失败回滚三角色经验和队伍分"); }
        finally { Fault(storage, "account_pvp_total_rating_claims", "UPDATE", false); }
        TestCheck.That(aa.Select((row, i) => Rating(a, row.Id)?.Revision ?? 0).SequenceEqual(new long[] { 3, 0, 0 }) && Claim(a, aa[0].Id, total.MatchId)!.Receipt is null, "总力失败保留完整原三角色状态");
        var totalReceipt = RateTeam();
        TestCheck.That(totalReceipt is { Revision: 1, Characters.Length: 3 } && JsonSerializer.Serialize(RateTeam()) == JsonSerializer.Serialize(totalReceipt) &&
            Read((db, tx) => repository.ReadPvpTotalRatingInTransaction(db, tx, b, teamB.Id)) is null, "总力三角色与队伍一次提交，回放不加分、不写对手");

        var actor = Load(a, aa[0].Id);
        var card = new ItemTemplate(PvpTotalTeamRename.CardId, ItemKind.Material, 0, 1, 0, 100, 0, 2, 1, "[trade]", ushort.MaxValue, 0, "更名券", "[material]");
        var rename = PvpTotalTeamRename.Prepare(actor, teamA, prefix + "TC", 121, card, TimeProvider.System)!;
        PvpTotalTeamRenameCommit? Rename() => Write(a, (DbConnection db, DbTransaction tx, out bool commit) => repository.RenamePvpTotalTeamInTransaction(db, tx, out commit, a, rename));
        Fault(storage, "account_pvp_total_teams", "UPDATE", true);
        try { RejectDb(() => Rename(), "总力改名末段失败回滚扣券和队伍版本"); }
        finally { Fault(storage, "account_pvp_total_teams", "UPDATE", false); }
        TestCheck.That(Load(a, actor.Id).Inventory.Find(new(InventoryListType.Main, 121))!.Core.Count == 3, "改名失败保留原券数量");
        var renamed = Rename()!; actor = renamed.Character;
        TestCheck.That(renamed.Team.Revision == 2 && actor.Inventory.Find(new(InventoryListType.Main, 121))!.Core.Count == 2, "合法总力改名只扣一张券并保留队伍身份");
        Reject<InvalidOperationException>(() => Rename(), "旧编队/库存计划不可再次扣券");
        var sameName = new PvpTotalTeamRenamePlan(actor, renamed.Team, renamed.Team.Name, null, null);
        TestCheck.That(Write(a, (DbConnection db, DbTransaction tx, out bool commit) => repository.RenamePvpTotalTeamInTransaction(db, tx, out commit, a, sameName))!.Team.SameLineup(renamed.Team), "同名回放参与既有事务且不另开reader/writer");

        var missionBefore = Read((db, tx) => repository.ReadPvpMissionStateInTransaction(db, tx, a, actor.Id, null));
        var afterInventory = actor.Inventory with { Items = actor.Inventory.Items.Add(new(0, new(InventoryListType.Main, 65), new(1500, ItemKind.Consumable, 1))) };
        var missionPlan = new PvpMissionPlan(actor, missionBefore, new(0, actor.Job, 4, Guid.NewGuid()), [499], new(true, 0, new(actor.Inventory, afterInventory, "pvp_mission_reward", new(actor))))
            { Rewards = ImmutableDictionary<ushort, ImmutableArray<DfoServer.GameWorld.Pvp.PvpMissionReward>>.Empty.Add(499, [new(1500, 1)]) };
        Character Mission() => Write(a, (DbConnection db, DbTransaction tx, out bool commit) => repository.CommitPvpMissionsInTransaction(db, tx, out commit, a, missionPlan));
        Fault(storage, "character_pvp_mission_rewards", "INSERT", true);
        try { RejectDb(() => Mission(), "决斗任务末段失败回滚完整物品和训练事实"); }
        finally { Fault(storage, "character_pvp_mission_rewards", "INSERT", false); }
        TestCheck.That(Load(a, actor.Id).Inventory.Items.Length == 1 && !Read((db, tx) => repository.ReadPvpMissionStateInTransaction(db, tx, a, actor.Id, null)).Progress.ComboKeys.Contains(4), "任务晚失败没有半份奖励或连招事实");
        var awarded = Mission();
        TestCheck.That(awarded.Inventory.Items.Length == 2 && Read((db, tx) => repository.ReadPvpMissionStateInTransaction(db, tx, a, actor.Id, null)).Claimed.Contains(499), "任务奖励UID、训练事实和领取记录同笔提交");
        Reject<InvalidOperationException>(() => Mission(), "旧任务状态不能重复领取");

        var listings = new AuctionListingRepository(storage); int template = 1_900_000_000 + Random.Shared.Next(100_000_000); long unix = now.ToUnixTimeSeconds();
        var listing = new AuctionListingDraft(aa[0].Id, prefix + "卖家", template, (byte)ItemKind.Material, 3, [0, 255, 0, 1], 10, 20, unix, unix + 3600);
        Reject<InvalidDataException>(() => listings.InsertListings([listing, listing with { ItemCount = 0 }]), "显式拍卖仓储整批非法项回滚前项");
        var filter = new AuctionSearchFilter(template, null);
        TestCheck.That(listings.Search(filter, unix, 0, 10).TotalCount == 0, "失败拍卖批次不留下挂牌");
        listings.InsertListings([listing, listing with { SellerCharacterId = null, SellerName = "机器人" }, listing with { PostedAtUnix = unix - 3600, ExpiresAtUnix = unix - 1 }]);
        var page = listings.Search(filter, unix, 0, 1);
        TestCheck.That(page.TotalCount == 2 && page.Listings.Single().SellerName == listing.SellerName && page.Listings.Single().ItemEntry.SequenceEqual(listing.ItemEntry) &&
            listings.Search(filter, unix, 1, 1).Listings.Single().ListingId > page.Listings.Single().ListingId, "拍卖中文、完整含零BLOB、在售筛选和稳定分页保持");
        TestCheck.That(listings.Search(new(template, aa[0].Id), unix, 0, 10).Listings is [{ SellerCharacterId: null }], "排除卖家仍保留机器人NULL卖家");
    }

    internal static void Fault(AccountDatabase storage, string table, string operation, bool create, string? account = null)
    {
        using var db = storage.Open(); using var query = db.CreateCommand(); string name = "r20_fault_" + table;
        // account仅为本夹具生成的ASCII前缀，绝不接受外部文本或玩家输入。
        string condition = account is null ? "1=1" : "NEW.account='" + account + "'";
        query.CommandText = create ? db is SqliteConnection ? $"CREATE TRIGGER {name} BEFORE {operation} ON {table} WHEN {condition} BEGIN SELECT RAISE(ABORT,'fixture failure'); END" :
            $"CREATE TRIGGER {name} BEFORE {operation} ON {table} FOR EACH ROW BEGIN IF {condition} THEN SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT='Fixture failure'; END IF; END" : "DROP TRIGGER " + name;
        query.ExecuteNonQuery();
    }
    internal static void RejectDb(Action action, string message)
    { try { action(); } catch (SqliteException e) when (e.SqliteErrorCode == 19) { TestCheck.That(true, message); return; } catch (MySqlException e) when (e.Number == 1644) { TestCheck.That(true, message); return; } throw new InvalidOperationException(message); }
    internal static void Reject<T>(Action action, string message) where T : Exception
    { try { action(); } catch (T) { TestCheck.That(true, message); return; } throw new InvalidOperationException(message); }
}
