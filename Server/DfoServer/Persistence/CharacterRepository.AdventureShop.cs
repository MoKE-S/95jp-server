using System.Data.Common;
using System.Buffers.Binary;
using System.Globalization;
using System.Text.Json;
using DfoServer.Game.Accounts;
using DfoServer.Game.Adventure;
using DfoServer.GameWorld.Adventure;
using Microsoft.Data.Sqlite;

namespace DfoServer.Persistence;

internal sealed partial class CharacterRepository
{
    public AdventureShopCommit CommitAdventureShop(AccountOwners.Lease owner, AdventureShopPlan plan, AdventureCatalog catalog,
        DateTimeOffset now) => owner.Execute(() =>
    {
        plan.After.Validate(catalog);
        var allowed = plan.Before.State with { Points = plan.After.Points, Purchases = plan.After.Purchases };
        if (!plan.Inventory.Accepted || plan.Inventory.Plan is not { } inventory ||
            JsonSerializer.Serialize(allowed) != JsonSerializer.Serialize(plan.After)) throw new InvalidDataException("冒险团购买计划越界");
        using var db = database.Open(); using var write = database.BeginWrite(db, "CharacterRepository.CommitAdventureShop", deferred: true);
        using var tx = write.Transaction;

        var result = CommitAdventureShopInTransaction(db, tx, out bool commit, owner, plan, catalog, now);
        if (commit) tx.Commit();
        return result;
    });

    // 保留原入口的提交判据；拒绝/回放不会由外层盲目提交部分写入。
    internal AdventureShopCommit CommitAdventureShopInTransaction(DbConnection db, DbTransaction tx, out bool commit, AccountOwners.Lease owner, AdventureShopPlan plan, AdventureCatalog catalog, DateTimeOffset now)
    {
        commit = false;
        plan.After.Validate(catalog);
        var allowed = plan.Before.State with { Points = plan.After.Points, Purchases = plan.After.Purchases };
        if (!plan.Inventory.Accepted || plan.Inventory.Plan is not { } inventory ||
            JsonSerializer.Serialize(allowed) != JsonSerializer.Serialize(plan.After)) throw new InvalidDataException("冒险团购买计划越界");
        var current = ReadAdventure(db, tx, owner.Account, catalog, now);
        if (!current.Members.Any(member => member.Id == plan.Expected.Id) || !current.Members.SequenceEqual(plan.Before.Members) ||
            JsonSerializer.Serialize(current.State) != JsonSerializer.Serialize(plan.Before.State))
            throw new InvalidOperationException("购买后账号或角色名册已变化");
        var character = CommitInventoryInTransaction(db, tx, owner, plan.Expected, inventory);
        WriteAdventureBalances(db, tx, owner.Account, current.State, plan.After, catalog);
        using var audit = db.CreateCommand(); audit.Transaction = tx;
        audit.CommandText = (db is SqliteConnection ? "INSERT INTO account_adventure_receipts VALUES(@account,@event,@character,'shop_purchase',0,@before,@revision)" : "INSERT INTO account_adventure_receipts(account,event_id,character_id,action,amount,before_revision,revision) VALUES(@account,@event,@character,'shop_purchase',0,@before,@revision)");
        GuildBind(audit, "@account", owner.Account); GuildBind(audit, "@event", Guid.NewGuid().ToString("N"));
        GuildBind(audit, "@character", character.Id); GuildBind(audit, "@before", current.State.Revision);
        GuildBind(audit, "@revision", current.State.Revision + 1); audit.ExecuteNonQuery();
        var committed = ReadAdventure(db, tx, owner.Account, catalog, now);
        commit = true; return new AdventureShopCommit(committed, character);
    }

    static void WriteAdventureBalances(DbConnection db, DbTransaction tx, string account, AdventureState before,
        AdventureState after, AdventureCatalog catalog)
    {
        using var command = db.CreateCommand(); command.Transaction = tx;
        DirectoryBind(command, "@account", DirectoryText(db, account));
        command.CommandText = "SELECT month FROM account_adventures WHERE account=@account";
        int storedMonth = Convert.ToInt32(command.ExecuteScalar());
        byte[] points = new byte[20];
        for (int index = 0; index < 5; index++) BinaryPrimitives.WriteUInt32LittleEndian(points.AsSpan(index * 4), after.Points[index]);
        DirectoryBind(command, "@points", points); DirectoryBind(command, "@month", after.Month);
        DirectoryBind(command, "@capsule", checked((long)after.CapsuleExperience));
        DirectoryBind(command, "@week", after.CapsuleWeek);
        DirectoryBind(command, "@level", after.Level);
        DirectoryBind(command, "@experience", checked((long)after.Experience));
        DirectoryBind(command, "@remainder", after.Remainder.ToString(CultureInfo.InvariantCulture));
        DirectoryBind(command, "@brave", checked((long)after.BraveExperience));
        DirectoryBind(command, "@excluded", after.ExcludedExperience.ToString(CultureInfo.InvariantCulture));
        DirectoryBind(command, "@before", before.Revision);
        // 等级、经验、勇者经验与排除额随余额一并写入：冒险团经验来源与购买/胶囊/远征共用一次 revision 递增。
        command.CommandText = """
            UPDATE account_adventures SET revision=revision+1,level=@level,experience=@experience,remainder=@remainder,
              brave_experience=@brave,excluded_experience=@excluded,points=@points,month=@month,
              capsule_experience=@capsule,capsule_week=@week
            WHERE account=@account AND revision=@before
            """;
        if (command.ExecuteNonQuery() != 1) throw new InvalidOperationException("冒险团余额或周期版本失配");
        command.Parameters.Clear(); DirectoryBind(command, "@account", DirectoryText(db, account)); DirectoryBind(command, "@item", 0);
        // ReadAdventure已投影周期；必须比较数据库原月份，不能保存新月份却遗漏清空旧限购。
        if (storedMonth < after.Month)
            foreach (int id in catalog.Products.Values.Where(row => row.ResetType == 3).Select(row => row.ItemId).Distinct())
            {
                command.Parameters["@item"].Value = id;
                command.CommandText = "DELETE FROM account_adventure_purchases WHERE account=@account AND item_id=@item";
                command.ExecuteNonQuery();
            }
        foreach (var pair in after.Purchases.Where(pair => before.Purchases.GetValueOrDefault(pair.Key) != pair.Value))
        {
            command.Parameters["@item"].Value = pair.Key; DirectoryBind(command, "@count", pair.Value);
            command.CommandText = (db is SqliteConnection ? "INSERT INTO account_adventure_purchases VALUES(@account,@item,@count) ON CONFLICT(account,item_id) DO UPDATE SET count=@count" : "UPDATE account_adventure_purchases SET count=@count WHERE account=@account AND item_id=@item; INSERT INTO account_adventure_purchases(account,item_id,count) SELECT @account,@item,@count WHERE NOT EXISTS(SELECT 1 FROM account_adventure_purchases WHERE account=@account AND item_id=@item)");
            command.ExecuteNonQuery(); command.Parameters.RemoveAt("@count");
        }
    }
}
