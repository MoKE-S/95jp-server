using Microsoft.Data.Sqlite;
using System.Data.Common;
using DfoServer.Game.Accounts;
using DfoServer.Game.PcRoom;

namespace DfoServer.Persistence;

internal sealed partial class CharacterRepository : IFatigueAccelerationStore
{
    public bool ReadFatigueAcceleration(AccountOwners.Lease owner, ushort characterId) => owner.Execute(() =>
    {
        using var db = database.Open();

        var participantResult = ReadFatigueAccelerationInTransaction(db, null, owner, characterId);
        return participantResult;
    });

    // 保留原入口的提交判据；拒绝/回放不会由外层盲目提交部分写入。
    internal bool ReadFatigueAccelerationInTransaction(System.Data.Common.DbConnection db, System.Data.Common.DbTransaction? tx, AccountOwners.Lease owner, ushort characterId)
    {
        using var command = db.CreateCommand(); command.Transaction = tx;
        command.CommandText = """
            SELECT COALESCE(f.enabled,0) FROM characters c
            LEFT JOIN character_fatigue_acceleration f ON f.character_id=c.id AND f.account=c.account
            WHERE c.id=@id AND c.account=@account
            """;
        GuildBind(command, "@id", characterId);
        GuildBind(command, "@account", owner.Account);
        return command.ExecuteScalar() is long value ? value != 0 :
            throw new InvalidOperationException("疲劳燃烧角色不属于当前账号");
    }

    public void SaveFatigueAcceleration(AccountOwners.Lease owner, ushort characterId, bool enabled) => owner.Execute(() =>
    {
        if (ReadFatigueAcceleration(owner, characterId) == enabled) return true;
        using var db = database.Open();
        using var write = database.BeginWrite(db, "CharacterRepository.SaveFatigueAcceleration");
        using var tx = write.Transaction;

        var participantResult = SaveFatigueAccelerationInTransaction(db, tx, out bool commit, owner, characterId, enabled);
        if (commit) tx.Commit();
        return participantResult;
    });

    // 保留原入口的提交判据；拒绝/回放不会由外层盲目提交部分写入。
    internal bool SaveFatigueAccelerationInTransaction(System.Data.Common.DbConnection db, System.Data.Common.DbTransaction tx, out bool commit, AccountOwners.Lease owner, ushort characterId, bool enabled)
    {
        commit = false;
        if (ReadFatigueAcceleration(owner, characterId) == enabled) return true;
        using var command = db.CreateCommand();
        command.Transaction = tx;
        command.CommandText = (db is SqliteConnection ? """
            INSERT INTO character_fatigue_acceleration(character_id,account,enabled)
            SELECT id,account,@enabled FROM characters WHERE id=@id AND account=@account
            ON CONFLICT(character_id) DO UPDATE SET enabled=excluded.enabled
            WHERE character_fatigue_acceleration.account=excluded.account
            """ : "UPDATE character_fatigue_acceleration a JOIN characters c ON c.id=a.character_id SET a.enabled=@enabled WHERE c.id=@id AND c.account=@account AND a.account=@account; INSERT INTO character_fatigue_acceleration(character_id,account,enabled) SELECT id,account,@enabled FROM characters WHERE id=@id AND account=@account AND NOT EXISTS(SELECT 1 FROM character_fatigue_acceleration WHERE character_id=@id)");
        GuildBind(command, "@id", characterId);
        GuildBind(command, "@account", owner.Account);
        GuildBind(command, "@enabled", enabled ? 1 : 0);
        if (command.ExecuteNonQuery() != 1) throw new InvalidOperationException("疲劳燃烧保存时角色归属已经变化");
        commit = true;
        return true;
    }
}
