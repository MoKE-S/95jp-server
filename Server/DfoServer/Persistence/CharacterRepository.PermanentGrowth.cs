using System.Data.Common;
using DfoServer.Game.Accounts;
using DfoServer.Game.Characters;
using Microsoft.Data.Sqlite;

namespace DfoServer.Persistence;

internal sealed partial class CharacterRepository
{

    static void WritePermanentStats(DbConnection db, DbTransaction tx, string account, ushort id, PermanentStatBonuses value)
    {
        value.Validate();
        using var query = db.CreateCommand();
        query.Transaction = tx;
        query.CommandText = (db is SqliteConnection ? """
            INSERT INTO character_permanent_stats(character_id,account,max_hp,max_mp,strength,vitality,intelligence,spirit,move_speed,all_element_resistance)
            VALUES(@id,@account,@hp,@mp,@str,@vit,@int,@spi,@move,@res)
            ON CONFLICT(character_id) DO UPDATE SET max_hp=@hp,max_mp=@mp,strength=@str,vitality=@vit,
              intelligence=@int,spirit=@spi,move_speed=@move,all_element_resistance=@res WHERE account=@account
            """ : "UPDATE character_permanent_stats SET max_hp=@hp,max_mp=@mp,strength=@str,vitality=@vit, intelligence=@int,spirit=@spi,move_speed=@move,all_element_resistance=@res WHERE character_id=@id AND (account=@account); INSERT INTO character_permanent_stats(character_id,account,max_hp,max_mp,strength,vitality,intelligence,spirit,move_speed,all_element_resistance) SELECT @id,@account,@hp,@mp,@str,@vit,@int,@spi,@move,@res WHERE NOT EXISTS(SELECT 1 FROM character_permanent_stats WHERE character_id=@id)");
        GuildBind(query, "@id", id);
        GuildBind(query, "@account", account);
        GuildBind(query, "@hp", (long)value.MaxHp);
        GuildBind(query, "@mp", (long)value.MaxMp);
        GuildBind(query, "@str", value.Strength);
        GuildBind(query, "@vit", value.Vitality);
        GuildBind(query, "@int", value.Intelligence);
        GuildBind(query, "@spi", value.Spirit);
        GuildBind(query, "@move", (long)value.MoveSpeed);
        GuildBind(query, "@res", value.AllElementResistance);
        if (query.ExecuteNonQuery() != 1) throw new InvalidOperationException("永久属性来源不属于当前角色账号");
    }

    public Character CommitPermanentGrowth(AccountOwners.Lease owner, PermanentGrowthPlan plan, DateTimeOffset now) => owner.Execute(() =>
    {
        var expected = plan.Expected;
        var calculated = PermanentGrowthService.Apply(expected, plan.Definition);
        if (expected.Inventory.Find(plan.Source.Position) != plan.Source || plan.Source.Uid <= 0 ||
            plan.Source.Core.EquipmentLockId != 0 || plan.Source.IsExpired(now.ToUnixTimeSeconds()) ||
            plan.Definition.Item.Id != plan.Source.Core.ItemId || !plan.Definition.Item.AllowsUse(expected.Level, expected.Job) ||
            !ReferenceEquals(plan.Inventory.Before, expected.Inventory) || plan.Inventory.Reason != "use_permanent_growth" ||
            calculated.Bonuses != plan.Bonuses || !SameLearning(calculated.Learning, plan.Learning))
            throw new InvalidDataException("永久成长必须绑定原角色、源实例及一次消费计划");
        using var db = database.Open();
        using var write = database.BeginWrite(db, "CharacterRepository.CommitPermanentGrowth", deferred: true);
        using var tx = write.Transaction;

        var participantResult = CommitPermanentGrowthInTransaction(db, tx, out bool commit, owner, plan, now);
        if (commit) tx.Commit();
        return participantResult;
    });

    // 原owner/预检/提交判据保留，数据参与者借用调用方连接与事务。
    internal Character CommitPermanentGrowthInTransaction(System.Data.Common.DbConnection db, System.Data.Common.DbTransaction tx, out bool commit, AccountOwners.Lease owner, PermanentGrowthPlan plan, DateTimeOffset now)
    {
        commit = false;
        var expected = plan.Expected;
        var calculated = PermanentGrowthService.Apply(expected, plan.Definition);
        if (expected.Inventory.Find(plan.Source.Position) != plan.Source || plan.Source.Uid <= 0 ||
            plan.Source.Core.EquipmentLockId != 0 || plan.Source.IsExpired(now.ToUnixTimeSeconds()) ||
            plan.Definition.Item.Id != plan.Source.Core.ItemId || !plan.Definition.Item.AllowsUse(expected.Level, expected.Job) ||
            !ReferenceEquals(plan.Inventory.Before, expected.Inventory) || plan.Inventory.Reason != "use_permanent_growth" ||
            calculated.Bonuses != plan.Bonuses || !SameLearning(calculated.Learning, plan.Learning))
            throw new InvalidDataException("永久成长必须绑定原角色、源实例及一次消费计划");
        var current = Require(db, tx, owner.Account, expected.Name);
        if (current.Level != expected.Level || current.Job != expected.Job || current.GrowType != expected.GrowType ||
            current.PermanentStats != expected.PermanentStats || !SameLearning(current.Learning, expected.Learning))
            throw new InvalidOperationException("永久成长的角色或来源快照已变化");
        CommitInventoryInTransaction(db, tx, owner, expected, plan.Inventory);
        if (plan.Bonuses != expected.PermanentStats)
            WritePermanentStats(db, tx, owner.Account, expected.Id, plan.Bonuses);
        if (!SameLearning(plan.Learning, expected.Learning))
            WriteLearning(db, tx, expected.Id, plan.Learning);
        var committed = Require(db, tx, owner.Account, expected.Name);
        commit = true;
        return committed;
    }
}
