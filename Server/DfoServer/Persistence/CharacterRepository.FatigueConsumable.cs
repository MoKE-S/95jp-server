using System.Data.Common;
using DfoServer.Game.Accounts;
using DfoServer.Game.Characters;

namespace DfoServer.Persistence;

internal sealed partial class CharacterRepository
{
    public Character CommitFatigueConsumable(AccountOwners.Lease owner, FatigueConsumablePlan plan, DateTimeOffset now) => owner.Execute(() =>
    {
        var expected = plan.Expected;
        if (expected.Inventory.Find(plan.Source.Position) != plan.Source || plan.Source.Uid <= 0 ||
            plan.Source.Core.EquipmentLockId != 0 || plan.Source.IsExpired(now.ToUnixTimeSeconds()) ||
            plan.Definition.Item.Id != plan.Source.Core.ItemId || !plan.Definition.Item.AllowsUse(expected.Level, expected.Job) ||
            !ReferenceEquals(plan.Inventory.Before, expected.Inventory) || plan.Inventory.Reason != "use_fatigue_consumable" ||
            plan.Fatigue != FatigueConsumableService.Recover(expected.Fatigue, plan.Definition.Amount))
            throw new InvalidDataException("疲劳恢复必须绑定原角色、源实例及完整增量");
        using var db = database.Open();
        using var write = database.BeginWrite(db, "CharacterRepository.CommitFatigueConsumable", deferred: true);
        using var tx = write.Transaction;

        var participantResult = CommitFatigueConsumableInTransaction(db, tx, out bool commit, owner, plan, now);
        if (commit) tx.Commit();
        return participantResult;
    });

    // 保留原入口的提交判据；拒绝/回放不会由外层盲目提交部分写入。
    internal Character CommitFatigueConsumableInTransaction(System.Data.Common.DbConnection db, System.Data.Common.DbTransaction tx, out bool commit, AccountOwners.Lease owner, FatigueConsumablePlan plan, DateTimeOffset now)
    {
        commit = false;
        var expected = plan.Expected;
        if (expected.Inventory.Find(plan.Source.Position) != plan.Source || plan.Source.Uid <= 0 ||
            plan.Source.Core.EquipmentLockId != 0 || plan.Source.IsExpired(now.ToUnixTimeSeconds()) ||
            plan.Definition.Item.Id != plan.Source.Core.ItemId || !plan.Definition.Item.AllowsUse(expected.Level, expected.Job) ||
            !ReferenceEquals(plan.Inventory.Before, expected.Inventory) || plan.Inventory.Reason != "use_fatigue_consumable" ||
            plan.Fatigue != FatigueConsumableService.Recover(expected.Fatigue, plan.Definition.Amount))
            throw new InvalidDataException("疲劳恢复必须绑定原角色、源实例及完整增量");
        var current = Require(db, tx, owner.Account, expected.Name);
        if (current.Fatigue != expected.Fatigue || current.Level != expected.Level || current.Job != expected.Job)
            throw new InvalidOperationException("疲劳药剂的角色或余额快照已变化");
        CommitInventoryInTransaction(db, tx, owner, expected, plan.Inventory);
        using var command = db.CreateCommand();
        command.Transaction = tx;
        command.CommandText = "UPDATE character_fatigue SET used=@used,remaining=@remaining WHERE character_id=@id AND account=@account";
        GuildBind(command, "@id", expected.Id);
        GuildBind(command, "@account", owner.Account);
        GuildBind(command, "@used", plan.Fatigue.Used);
        GuildBind(command, "@remaining", plan.Fatigue.Remaining);
        if (command.ExecuteNonQuery() != 1) throw new InvalidOperationException("疲劳恢复owner已变化");
        var committed = Require(db, tx, owner.Account, expected.Name);
        commit = true;
        return committed;
    }
}
