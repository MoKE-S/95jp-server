using System.Data.Common;
using DfoServer.Game.Accounts;
using DfoServer.Game.Characters;
using DfoServer.Game.Dungeons;
using Microsoft.Data.Sqlite;

namespace DfoServer.Persistence;

internal sealed partial class CharacterRepository
{
    public GriefTowerProgress ReadGriefTower(AccountOwners.Lease owner, ushort characterId) => owner.Execute(() =>
    {
        using var db = database.Open();
        using var tx = AccountDatabase.ReadSnapshot(db);
        return ReadGriefTower(db, tx, owner.Account, characterId);
    });

    static GriefTowerProgress ReadGriefTower(DbConnection db, DbTransaction tx, string account, ushort characterId)
    {
        using var query = db.CreateCommand();
        query.Transaction = tx;
        query.CommandText = """
            SELECT COALESCE(a.game_day,0),COALESCE(a.used,0),COALESCE(g.game_day,0),COALESCE(g.cleared,0),
              COALESCE(g.layer,1),COALESCE(v.level,1),g.instance_id,COALESCE(g.task_attempt,0)
            FROM characters c LEFT JOIN account_grief_tower a ON a.account=c.account
            LEFT JOIN character_grief_tower g ON g.character_id=c.id AND g.account=c.account
            LEFT JOIN account_adventures v ON v.account=c.account WHERE c.id=@id AND c.account=@account
            """;
        DirectoryBind(query, "@id", characterId);
        DirectoryBind(query, "@account", DirectoryText(db, account));
        using var reader = query.ExecuteReader();
        if (!reader.Read()) throw new InvalidOperationException("悲叹状态不属于当前账号角色");
        return new(new(reader.GetInt32(0),reader.GetInt32(1),reader.GetInt32(2),reader.GetInt32(3)!=0,reader.GetInt32(4)),
            reader.GetInt32(5),reader.IsDBNull(6) ? Guid.Empty : Guid.ParseExact(DirectoryName(reader, 6),"N"),reader.GetInt64(7));
    }

    static void CommitGriefEntry(DbConnection db, DbTransaction tx, AccountOwners.Lease owner,
        Character expected, DungeonEntryCharge charge, long revision)
    {
        if (charge.Grief is not { } admission) return;
        if (charge.Fatigue != 0 || admission.Before != ReadGriefTower(db, tx, owner.Account, expected.Id) ||
            admission.DungeonId <= 0 || admission.Before.State.Layer is < 1 or > 100)
            throw new InvalidOperationException("悲叹准入的次数、楼层或冒险团状态已变化");
        var after = admission.After;
        if (admission.Decision.UsesInvitation != (charge.Items is not null))
            throw new InvalidDataException("悲叹重试门票规划缺失或基础入场重复收费");
        if (charge.Items is { } items)
        {
            long Count(Game.Inventory.Models.InventorySnapshot inventory) => inventory.Items
                .Where(item => item.Core.ItemId == GriefTowerEntryDecision.InvitationItem)
                .Sum(item => (long)item.Core.Count);
            if (Count(items.Before) - Count(items.After) != 1)
                throw new InvalidDataException("悲叹重试必须恰好消费一张邀请函");
        }
        using var command = db.CreateCommand();
        command.Transaction = tx;
        GuildBind(command, "@account", owner.Account);
        GuildBind(command, "@id", expected.Id);
        GuildBind(command, "@day", after.CharacterDay);
        GuildBind(command, "@used", after.AccountUsed);
        GuildBind(command, "@layer", after.Layer);
        GuildBind(command, "@instance", charge.Identity.InstanceId.ToString("N"));
        GuildBind(command, "@attempt", charge.Identity.TaskAttempt);
        GuildBind(command, "@dungeon", admission.DungeonId);
        GuildBind(command, "@ticket", admission.Decision.UsesInvitation ? 1 : 0);
        GuildBind(command, "@limit", admission.Decision.AccountLimit);
        GuildBind(command, "@revision", revision);
        command.CommandText = (db is SqliteConnection ? """
            INSERT INTO account_grief_tower(account,game_day,used) VALUES(@account,@day,@used)
            ON CONFLICT(account) DO UPDATE SET game_day=excluded.game_day,used=excluded.used;
            INSERT INTO character_grief_tower(character_id,account,game_day,cleared,layer,instance_id,task_attempt)
            VALUES(@id,@account,@day,0,@layer,@instance,@attempt)
            ON CONFLICT(character_id) DO UPDATE SET game_day=excluded.game_day,cleared=0,layer=excluded.layer,
              instance_id=excluded.instance_id,task_attempt=excluded.task_attempt;
            INSERT INTO character_grief_tower_entries(character_id,account,instance_id,task_attempt,game_day,layer,
              dungeon_id,invitation,account_used,account_limit,revision)
            VALUES(@id,@account,@instance,@attempt,@day,@layer,@dungeon,@ticket,@used,@limit,@revision);
            """ : "UPDATE account_grief_tower SET game_day=@day,used=@used WHERE account=@account; INSERT INTO account_grief_tower(account,game_day,used) SELECT @account,@day,@used WHERE NOT EXISTS(SELECT 1 FROM account_grief_tower WHERE account=@account); UPDATE character_grief_tower SET game_day=@day,cleared=0,layer=@layer, instance_id=@instance,task_attempt=@attempt WHERE character_id=@id; INSERT INTO character_grief_tower(character_id,account,game_day,cleared,layer,instance_id,task_attempt) SELECT @id,@account,@day,0,@layer,@instance,@attempt WHERE NOT EXISTS(SELECT 1 FROM character_grief_tower WHERE character_id=@id); INSERT INTO character_grief_tower_entries(character_id,account,instance_id,task_attempt,game_day,layer, dungeon_id,invitation,account_used,account_limit,revision) VALUES(@id,@account,@instance,@attempt,@day,@layer,@dungeon,@ticket,@used,@limit,@revision)");
        command.ExecuteNonQuery();
    }
}
