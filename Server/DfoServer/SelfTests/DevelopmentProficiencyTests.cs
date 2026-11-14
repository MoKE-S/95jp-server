using System.Text.Json;
using DfoServer.Development;
using DfoServer.Game.Characters;
using DfoServer.Game.Session;
using DfoServer.GameWorld.Towns;
using DfoServer.Persistence;
using Microsoft.Data.Sqlite;
using static DfoServer.Testing.TestCheck;

namespace DfoServer;

internal static class DevelopmentProficiencyTests
{
    public static void RunCore()
    {
        int count = Count;
        using var f = new MailboxPersistenceTests.Fixture();
        var original = f.Repository.Create(f.OtherOwner, new("Honor", f.Other.Position, null)
        {
            DungeonState = new(777, 31, 12345, 17, 456),
            Inventory = new([])
        });
        string Command(int? level = null, int? id = null) => $"proficiency Honor {id ?? original.Id}" + (level is null ? "" : " " + level);
        string Answer(string line) => DevelopmentGm.Answer(line, "other", f.Repository, f.Owners, _ => null);
        // 测试命令层的离线路由时释放原租约；直接仓储检查使用随后取得的当前租约。
        f.OtherOwner.Dispose();
        Character Read()
        {
            using var lease = f.Owners.Acquire("other", () => { });
            return f.Repository.LoadCharacter(lease, original.Slot);
        }
        JsonElement Json(string value)
        {
            That(value.StartsWith("OK ", StringComparison.Ordinal), "荣誉命令成功：" + value);
            return JsonDocument.Parse(value[3..]).RootElement.Clone();
        }
        That(Json(Answer(Command())).GetProperty("experience").GetUInt64() == 456 && Read().Revision == original.Revision, "读取保留熟练度经验且不写入");
        foreach (string invalid in new[] { Command(-1), Command(290), Command(1, original.Id + 1), "proficiency Honor 0 1", "proficiency Honor 1 x", "proficiency Honor", "proficiency Honor 1 2 3" })
            That(Answer(invalid).StartsWith("ERR ", StringComparison.Ordinal), "荣誉参数或身份拒绝：" + invalid);
        That(Read().DungeonState == original.DungeonState && Read().Revision == original.Revision, "全部拒绝不改状态或版本");
        That(Json(Answer(Command(289))).GetProperty("level").GetInt32() == 289, "允许上限289");
        var after = Read();
        That(after.Revision == original.Revision + 1 && after.DungeonState == original.DungeonState! with { ProficiencyLevel = 289, ProficiencyExperience = 0 }, "只修改熟练度和角色revision，保留attempt、object key及胶囊");
        That(!Json(Answer(Command(289))).GetProperty("changed").GetBoolean() && Read().Revision == after.Revision, "同值不提交");
        _ = Json(Answer(Command(0)));
        That(Read().DungeonState!.ProficiencyLevel == 0, "允许下限0且拒绝后恢复正常请求");
        using (var lease = f.Owners.Acquire("other", () => { }))
        {
            var current = f.Repository.LoadCharacter(lease, original.Slot);
            Reject(() => f.Repository.SetProficiency(lease, original, 5), "旧revision拒绝");
            Reject(() => f.Repository.SetProficiency(lease, current with { Id = f.Receiver.Id }, 5), "同名的错误ID拒绝");
            Reject(() => f.Repository.SetProficiency(lease, current with { DungeonState = current.DungeonState! with { ProficiencyExperience = 1 } }, 5), "相同revision但熟练度前提变化拒绝");
            f.Execute("CREATE TRIGGER reject_honor_revision BEFORE UPDATE OF revision ON characters WHEN old.name='Honor' BEGIN SELECT RAISE(ABORT,'honor-late-failure'); END");
            Reject(() => f.Repository.SetProficiency(lease, current, 5), "后置SQL失败向上传播");
            That(f.Repository.LoadCharacter(lease, original.Slot).DungeonState == current.DungeonState && f.Repository.LoadCharacter(lease, original.Slot).Revision == current.Revision, "后置失败回滚先前熟练度更新");
            f.Execute("DROP TRIGGER reject_honor_revision");
            _ = f.Repository.SetProficiency(lease, current, 5);
            var persisted = new CharacterRepository(f.Path).LoadCharacter(lease, original.Slot);
            That(persisted.DungeonState!.ProficiencyLevel == 5 && persisted.Revision == current.Revision + 1, "SQL拒绝恢复后可提交，重开库保留结果");
            Reject(() => f.Repository.SetProficiency(lease, f.Other, 5), "未知副本状态不补造attempt或object key");
            using var replacement = f.Owners.Acquire("other", () => { });
            Reject(() => f.Repository.SetProficiency(lease, persisted, 6), "旧owner代次不能写入");
            That(f.Repository.SetProficiency(replacement, persisted, 6).DungeonState!.ProficiencyLevel == 6, "新owner可继续合法写入");
        }
        Console.WriteLine($"PASS DevelopmentProficiencyTests core ({Count - count} checks)");
    }

    public static void RunResources(TownCatalog towns)
    {
        int count = Count;
        using var f = new MailboxPersistenceTests.Fixture();
        var target = f.Repository.Create(f.OtherOwner, new("HonorLive", towns.Room, towns.InitialReturn)
        { DungeonState = CharacterDungeonState.NewOrdinary, Inventory = new([]) });
        var session = new GameSession(f.Repository, towns, f.OtherOwner);
        session.Select(target.Slot);
        session.MarkReady();
        string line = $"proficiency HonorLive {target.Id} 33";
        string Answer() => DevelopmentGm.Answer(line, "other", f.Repository, f.Owners, _ => session);
        That(Answer().StartsWith("ERR ", StringComparison.Ordinal) && session.Selected!.DungeonState!.ProficiencyLevel == 0, "当前已选角色拒绝且在线快照不变");
        session.ReturnToRoster();
        That(Answer().StartsWith("OK ", StringComparison.Ordinal), "回选角后同owner可正常写入");
        session.Select(target.Slot);
        That(session.Selected!.DungeonState!.ProficiencyLevel == 33, "重新选角读取已提交等级");
        Console.WriteLine($"PASS DevelopmentProficiencyTests resources ({Count - count} checks)");
    }

    static void Reject(Action action, string message)
    {
        bool refused = false;
        try { action(); }
        catch (Exception error) when (error is InvalidDataException or InvalidOperationException or SqliteException) { refused = true; }
        That(refused, message);
    }
}
