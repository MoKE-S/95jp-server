using System.Text.Json;
using DfoServer.Development;
using DfoServer.Game.Characters;
using DfoServer.Game.Inventory.Models;
using DfoServer.Game.Session;
using DfoServer.GameWorld.Towns;
using Microsoft.Data.Sqlite;
using static DfoServer.Testing.TestCheck;

namespace DfoServer;

internal static class DevelopmentCapacityTests
{
    static readonly string[] Operations = ["vault", "account-cargo", "bag", "avatar", "gold-limit", "auction-limit"];

    public static void RunCore()
    {
        int count = Count;
        using var f = new MailboxPersistenceTests.Fixture();
        var target = f.Repository.Create(f.OtherOwner, new("Capacity", f.Other.Position, null)
        { Inventory = new([], Expansion: 0, Gold: 1234) { ReviveCoins = 8, WinPoints = 7 } });
        f.OtherOwner.Dispose();
        string Command(string? op = null, int? id = null) => $"capacity Capacity {id ?? target.Id}" + (op is null ? "" : " " + op);
        string Answer(string line) => DevelopmentGm.Answer(line, "other", f.Repository, f.Owners, _ => null);
        Character Load()
        {
            using var lease = f.Owners.Acquire("other", () => { });
            return f.Repository.LoadCharacter(lease, target.Slot);
        }
        JsonElement Json(string value)
        {
            That(value.StartsWith("OK ", StringComparison.Ordinal), "容量命令成功：" + value);
            return JsonDocument.Parse(value[3..]).RootElement.Clone();
        }
        var original = Load();
        That(Json(Answer(Command())).GetProperty("limits").GetProperty("vault").GetInt32() == 8 && Load().Revision == original.Revision, "只读容量不写入");
        foreach (string invalid in new[] { Command("unknown"), Command("vault", target.Id + 1), "capacity Capacity 0 vault", "capacity Capacity 1 vault extra" })
            That(Answer(invalid).StartsWith("ERR ", StringComparison.Ordinal), "容量参数或ID拒绝：" + invalid);
        That(JsonSerializer.Serialize(Load().Inventory) == JsonSerializer.Serialize(original.Inventory) && Load().Revision == original.Revision, "拒绝不改变资产与版本");

        foreach (string op in Operations)
        {
            var before = Load();
            var result = Json(Answer(Command(op)));
            var after = Load();
            That(after.Revision == before.Revision + 1 && result.GetProperty("id").GetInt32() == target.Id, "扩容成功并推进角色版本：" + op);
            _ = Json(Answer(Command(op)));
            That(Load().Revision == after.Revision, "相同扩容不重复提交：" + op);
            That(after.Inventory.Gold == 1234 && after.Inventory.ReviveCoins == 8 && after.Inventory.WinPoints == 7 &&
                after.Inventory.Items.SequenceEqual(original.Inventory.Items) && after.Inventory.AccountWallet.Same(original.Inventory.AccountWallet), "扩容保全物品和钱包：" + op);
        }
        var full = Load();
        That(full.Inventory is { CargoCapacity: 264, Expansion: 24, AvatarExpansion: 315, GoldCarryLimit: int.MaxValue, AuctionGoldLimit: int.MaxValue } &&
            full.Inventory.AccountCargo.Capacity == 240, "六项均达到原界面声明的上限");
        using (var lease = f.Owners.Acquire("other", () => { }))
        {
            var current = f.Repository.LoadCharacter(lease, target.Slot);
            var stalePlan = DevelopmentGm.CapacityPlan(original, "vault").Plan!;
            Reject(() => f.Repository.CommitInventory(lease, original, stalePlan), "旧角色版本不能覆盖现有容量");
            var wrongCargo = current with { Inventory = current.Inventory with { AccountCargo = current.Inventory.AccountCargo with { Revision = current.Inventory.AccountCargo.Revision + 1 } } };
            Reject(() => f.Repository.CommitInventory(lease, wrongCargo, DevelopmentGm.CapacityPlan(wrongCargo, "account-cargo").Plan!), "共享仓库版本不匹配拒绝");
        }

        // 另一个初始角色作为故障目标，保证本次确实会修改仓库容量。
        string other = $"capacity Other {f.Other.Id} vault";
        f.Execute("CREATE TRIGGER reject_capacity_audit BEFORE INSERT ON cargo_audit_log BEGIN SELECT RAISE(ABORT,'capacity-late-failure'); END");
        That(Answer(other).StartsWith("ERR ", StringComparison.Ordinal), "晚仓库审计SQL失败拒绝");
        using (var lease = f.Owners.Acquire("other", () => { }))
            That(f.Repository.LoadCharacter(lease, f.Other.Slot).Inventory.CargoCapacity == 8 && f.Repository.LoadCharacter(lease, f.Other.Slot).Revision == f.Other.Revision, "晚失败回滚角色和仓库容量");
        f.Execute("DROP TRIGGER reject_capacity_audit");
        That(Answer(other).StartsWith("OK ", StringComparison.Ordinal), "SQL失败恢复后同路径可重试");
        Console.WriteLine($"PASS DevelopmentCapacityTests core ({Count - count} checks)");
    }

    public static void RunResources(TownCatalog towns)
    {
        int count = Count;
        using var f = new MailboxPersistenceTests.Fixture();
        var selected = f.Repository.Create(f.OtherOwner, new("CapacityLive", towns.Room, towns.InitialReturn)
        { Inventory = new([], Expansion: 0) });
        var idle = f.Repository.Create(f.OtherOwner, new("CapacityIdle", towns.Room, towns.InitialReturn)
        { Inventory = new([], Expansion: 0) });
        var session = new GameSession(f.Repository, towns, f.OtherOwner);
        session.Select(selected.Slot);
        session.MarkReady();
        string Answer(Character role, string op) => DevelopmentGm.Answer($"capacity {role.Name} {role.Id} {op}", "other", f.Repository, f.Owners, _ => session);
        That(Answer(selected, "vault").StartsWith("ERR ", StringComparison.Ordinal), "目标在线拒绝修改角色容量");
        That(Answer(idle, "bag").StartsWith("OK ", StringComparison.Ordinal) && session.Selected!.Id == selected.Id && session.Selected.Inventory.Expansion == 0,
            "未选目标的个人容量可修改，不替换另一个Selected");
        That(Answer(idle, "account-cargo").Contains("再修改账号金库容量", StringComparison.Ordinal) && session.Selected!.Inventory.AccountCargo.Capacity == 0,
            "其他已选角色持有共享仓库时拒绝修改账号容量");
        session.ReturnToRoster();
        That(Answer(idle, "account-cargo").StartsWith("OK ", StringComparison.Ordinal), "整个账号回选角后可修改共享仓库");
        session.Select(selected.Slot);
        That(session.Selected!.Inventory.AccountCargo.Capacity == 240, "重选不同角色也读取已提交共享容量");
        Console.WriteLine($"PASS DevelopmentCapacityTests resources ({Count - count} checks)");
    }

    static void Reject(Action action, string message)
    {
        bool refused = false;
        try { action(); }
        catch (Exception error) when (error is InvalidDataException or InvalidOperationException or SqliteException) { refused = true; }
        That(refused, message);
    }
}
