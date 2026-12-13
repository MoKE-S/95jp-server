using DfoServer.Game.Accounts;
using DfoServer.Game.Characters;
using DfoServer.Game.Quests;
using DfoServer.Game.Skills;
using DfoServer.Game.Session;
using System.Data.Common;
using DfoServer.Persistence;
using static DfoServer.Testing.TcpPeer;
using static DfoServer.Testing.TestCheck;

namespace DfoServer.Testing;

internal static class QuestEligibilityMailTcpTests
{
    sealed class CountReads(AccountDatabase inner) : AccountDatabase
    {
        public int Opens { get; private set; }
        internal override DbConnection Open() { Opens++; return inner.Open(); }
        internal override object AccountValue(string account) => inner.AccountValue(account);
        internal override AccountWriteLease BeginWrite(DbConnection connection, string action) => inner.BeginWrite(connection, action);
    }

    static void CheckSession(TcpTestResources resources, string root)
    {
        var database = new CountReads(new SqliteAccountDatabase(Path.Combine(root, "mail-session.db")));
        var store = new CharacterRepository(database, resources.Quests);
        using var owner = new AccountOwners().Acquire("mail-session", () => { });
        var role = SkillRepositoryTests.Fixture("MailCache", resources.Towns, resources.Characters, resources.Learning);
        var created = store.Create(owner, role with { Level = 50, AcceptedStoryLevel = 50,
            InitialLearning = SkillPointLedger.Synchronize(0, 0, 50, role.InitialLearning with
                { Experience = resources.Growth.GetLevelStartExperience(50) }, resources.Learning) });
        var session = new GameSession(store, resources.Towns, owner, questCatalog: resources.Quests);
        void Sql(string sql)
        {
            using var db = database.Open();
            using var cmd = db.CreateCommand();
            cmd.CommandText = sql;
            cmd.ExecuteNonQuery();
        }
        session.Select(created.Slot);
        session.MarkReady();
        Sql("CREATE TRIGGER fail_mail AFTER INSERT ON quest_eligibility_mail_dispatches BEGIN SELECT RAISE(ABORT,'rollback'); END");
        Reject<Microsoft.Data.Sqlite.SqliteException>(() => session.EnsureQuestEligibilityMail(), "回滚不安装投递事实");
        Sql("DROP TRIGGER fail_mail");
        That(session.EnsureQuestEligibilityMail() is not null, "同一代次同一版本可重试并投递");
        void MoveAndCheck()
        {
            var before = session.Selected!;
            var pos = before.Position;
            That(session.Move(new((ushort)(pos.X + 1), pos.Y, 5, 0, 0, 0)) && session.Selected!.Revision > before.Revision,
                "真实城镇移动推进角色版本");
            int opens = database.Opens;
            That(session.EnsureQuestEligibilityMail() is null && opens == database.Opens, "已确认投递后移动不再开库");
        }
        MoveAndCheck();
        session.ReturnToRoster();
        session.Select(created.Slot);
        session.MarkReady();
        int beforeReload = database.Opens;
        That(session.EnsureQuestEligibilityMail() is null && database.Opens > beforeReload, "重选须重新查账，已有投递不重发");
        MoveAndCheck();
        session.End();
    }

    public static async Task RunAsync(ServerOptions source,string root,TcpTestResources resources)
    {
        QuestEligibilityMailTests.Run();
        CheckSession(resources, root);
        await using var f=new TcpTestFixture(source,Path.Combine(root,"quest-eligibility-mail"),resources:resources);
        const string account="quest-invitation-tcp";
        var owners=new AccountOwners();var repo=new CharacterRepository(f.Database,resources.Quests);
        Character created;
        using(var owner=owners.Acquire(account,()=>{}))
        {
            var candidate=CharacterCreation.Prepare("InviteTCP",resources.Characters.Get(0),resources.Towns.Room,
                resources.Towns.InitialReturn,resources.Learning.Get);
            var growth=SelfTestCatalogs.Growth(resources.Archive,resources.Learning);
            created=repo.Create(owner,candidate with {Level=50,AcceptedStoryLevel=50,
                InitialLearning=SkillPointLedger.Synchronize(0,0,50,candidate.InitialLearning with
                    {Experience=growth.GetLevelStartExperience(50)},resources.Learning)});
        }
        var declaration=QuestMailPlan.Read(resources.Quests.Get(2670));
        That(declaration.Time==0 && declaration.Title=="爱莎的问候" && declaration.Enclosures.IsEmpty,
            "真实2670时机0邀请不包含附件或伪造训练完成");
        await f.StartAsync();
        uint mailId=0;
        for(int attempt=0;attempt<2;attempt++)
        {
            using var peer=Open(f,account);peer.Select();
            using(var owner=owners.Acquire(account,()=>{}))
            {
                var page=repo.LoadMailbox(owner,created.Id,DateTimeOffset.UtcNow.ToUnixTimeSeconds());
                That(page.Entries is [var letter] && letter.System && letter.SenderName=="系统任务" &&
                    letter.Text==declaration.Body && letter.Expires is null && letter.Gold==0 && letter.Attachments.IsEmpty,
                    "登录实际NOTI97对应原标题正文的永久系统邀请");
                if(attempt==0) mailId=page.Entries.Single().Id;
                That(page.Entries.Single().Id==mailId,"重连回放同一邮件ID，不重新投递");
                MailboxProtocolTests.CheckList(peer.Mailbox,page.Entries,page.NotLoaded,DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            }
            That(f.Query("SELECT quest_id,scope_character_id,mail_id FROM quest_eligibility_mail_dispatches WHERE account=$p0",account)
                is [[2670L,long scope,long stored]] && scope==created.Id && stored==mailId,
                "真实首次资格事务只建立2670的当前角色账本");
            That(f.Query("SELECT quest_id FROM character_active_main_quests WHERE character_id=$p0 AND quest_id BETWEEN 2670 AND 2679",created.Id).Length==0 &&
                f.Query("SELECT quest_id FROM character_completed_quests WHERE character_id=$p0 AND quest_id BETWEEN 2670 AND 2679",created.Id).Length==0,
                "邀请不自动接取或完成PVP链，不伪造训练结果");
            peer.Barrier();peer.Send(3,[0]);peer.Expect(1,3,[1]);peer.Closed();
        }
        await f.StopAsync();
    }
}
