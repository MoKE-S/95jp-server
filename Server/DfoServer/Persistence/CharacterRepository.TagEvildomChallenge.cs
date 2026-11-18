using System.Data.Common;
using DfoServer.Game.Accounts;
using DfoServer.Game.Characters;
using DfoServer.Game.Inventory.Models;
using DfoServer.Game.TagEvildom;
using DfoServer.GameWorld.Towns;
using Microsoft.Data.Sqlite;

namespace DfoServer.Persistence;

internal sealed partial class CharacterRepository
{
    public int? ReadTagEvildomRoute(AccountOwners.Lease owner, int day, int teamIndex) => owner.Execute(() =>
    {
        using var db = database.Open();

        var participantResult = ReadTagEvildomRouteInTransaction(db, null, owner, day, teamIndex);
        return participantResult;
    });

    // 保留原入口的提交判据；拒绝/回放不会由外层盲目提交部分写入。
    internal int? ReadTagEvildomRouteInTransaction(System.Data.Common.DbConnection db, System.Data.Common.DbTransaction? tx, AccountOwners.Lease owner, int day, int teamIndex)
    {
        return ReadTagEvildomRoute(db, tx, owner.Account, day, teamIndex);
    }

    static int? ReadTagEvildomRoute(DbConnection db, DbTransaction? tx, string account, int day, int teamIndex)
    {
        using var command = db.CreateCommand();
        command.Transaction = tx;
        command.CommandText = "SELECT maze_ordinal FROM account_tag_evildom_challenges WHERE account=@account AND day=@day AND team_index=@team";
        GuildBind(command, "@account", account);
        GuildBind(command, "@day", day);
        GuildBind(command, "@team", teamIndex);
        return command.ExecuteScalar() is long ordinal ? checked((int)ordinal) : null;
    }

    static void CommitTagEvildomChallenge(DbConnection db, DbTransaction tx, AccountOwners.Lease owner,
        TagEvildomAdmission admission, Guid instance)
    {
        var at = DateTimeOffset.FromUnixTimeSeconds(admission.AdmittedAt);
        if (!TagEvildomSchedule.CanEnter(at)) throw new InvalidOperationException("再战魔界05:30至06:00关闭入场");
        var period = TagEvildomPeriod.At(at);
        if (ReadTagEvildomRoute(db, tx, owner.Account, period.Day, admission.TeamIndex) is int previous && previous != admission.MazeOrdinal)
            throw new InvalidOperationException("再战魔界失败重进不能更换当天本队路线");
        using var command = db.CreateCommand();
        command.Transaction = tx;
        command.CommandText = (db is SqliteConnection ? """
            INSERT INTO account_tag_evildom_challenges(account,day,week,team_index,maze_ordinal,dungeon_id,instance_id,first,second,admitted_at,sequence,state)
            VALUES(@account,@day,@week,@team,@maze,@dungeon,@instance,@first,@second,@at,
              COALESCE((SELECT max(sequence) FROM account_tag_evildom_challenges WHERE account=@account),0)+1,0)
            ON CONFLICT(account,day,team_index) DO UPDATE SET dungeon_id=excluded.dungeon_id,
              instance_id=excluded.instance_id,first=excluded.first,second=excluded.second,
              admitted_at=excluded.admitted_at,sequence=excluded.sequence,state=0;
            UPDATE account_tag_evildom_challenges SET state=1
              WHERE account=@account AND day=@day AND state=0 AND instance_id<>@instance;
            """ : "UPDATE account_tag_evildom_challenges SET dungeon_id=@dungeon, instance_id=@instance,first=@first,second=@second, admitted_at=@at,sequence=COALESCE((SELECT max(sequence) FROM account_tag_evildom_challenges WHERE account=@account),0)+1,state=0 WHERE account=@account AND day=@day AND team_index=@team; INSERT INTO account_tag_evildom_challenges(account,day,week,team_index,maze_ordinal,dungeon_id,instance_id,first,second,admitted_at,sequence,state) SELECT @account,@day,@week,@team,@maze,@dungeon,@instance,@first,@second,@at,COALESCE((SELECT max(sequence) FROM account_tag_evildom_challenges WHERE account=@account),0)+1,0 WHERE NOT EXISTS(SELECT 1 FROM account_tag_evildom_challenges WHERE account=@account AND day=@day AND team_index=@team); UPDATE account_tag_evildom_challenges SET state=1 WHERE account=@account AND day=@day AND state=0 AND instance_id<>@instance");
        GuildBind(command, "@account", owner.Account);
        GuildBind(command, "@day", period.Day);
        GuildBind(command, "@week", period.Week);
        GuildBind(command, "@team", admission.TeamIndex);
        GuildBind(command, "@maze", admission.MazeOrdinal);
        GuildBind(command, "@dungeon", admission.DungeonId);
        GuildBind(command, "@instance", instance.ToString("N"));
        GuildBind(command, "@first", admission.Primary.Id);
        GuildBind(command, "@second", admission.Standby.Id);
        GuildBind(command, "@at", admission.AdmittedAt);
        command.ExecuteNonQuery();
    }

    public Character CommitTagEvildomReturn(AccountOwners.Lease owner, Character expected, Guid instance,
        Location position, Location? returnPoint, InventoryPlan? inventory, int day) => owner.Execute(() =>
    {
        using var db = database.Open();
        using var write = database.BeginWrite(db, "CharacterRepository.CommitTagEvildomReturn");
        using var tx = write.Transaction;

        var participantResult = CommitTagEvildomReturnInTransaction(db, tx, out bool commit, owner, expected, instance, position, returnPoint, inventory, day);
        if (commit) tx.Commit();
        return participantResult;
    });

    // 保留原入口的提交判据；拒绝/回放不会由外层盲目提交部分写入。
    internal Character CommitTagEvildomReturnInTransaction(System.Data.Common.DbConnection db, System.Data.Common.DbTransaction tx, out bool commit, AccountOwners.Lease owner, Character expected, Guid instance, Location position, Location? returnPoint, InventoryPlan? inventory, int day)
    {
        commit = false;
        var saved = expected.Position == position && inventory is null ? Require(db, tx, owner.Account, expected.Name)
            : SaveInTransaction(db, tx, owner, expected, position, returnPoint, inventory);
        // 角色资产版本仍由原保存事务检查；无位置/库存变化时也拒绝旧快照。
        if (saved.Id != expected.Id || expected.Position == position && inventory is null && saved.Revision != expected.Revision)
            throw new InvalidOperationException("再战退场角色快照已变化");
        using var command = db.CreateCommand();
        command.Transaction = tx;
        command.CommandText = """
            UPDATE account_tag_evildom_challenges SET state=1
            WHERE account=@account AND instance_id=@instance AND first=@first AND state=0 AND day=@day;
            """;
        GuildBind(command, "@account", owner.Account);
        GuildBind(command, "@instance", instance.ToString("N"));
        GuildBind(command, "@first", expected.Id);
        GuildBind(command, "@day", day);
        command.ExecuteNonQuery();
        commit = true;
        return saved;
    }
}
