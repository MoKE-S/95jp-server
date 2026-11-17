using System.Data.Common;
using DfoServer.Game.Accounts;
using DfoServer.Game.Characters;
using DfoServer.Game.Dungeons;
using Microsoft.Data.Sqlite;

namespace DfoServer.Persistence;

internal sealed partial class CharacterRepository
{
    static DungeonDespairProgress ReadDespairProgress(DbConnection db,DbTransaction? tx,string account,ushort id)
    {
        using var command=db.CreateCommand();
        command.Transaction=tx;
        command.CommandText="SELECT next_layer,last_clear_day,clear_count FROM dungeon_despair_progress WHERE character_id=@id AND account=@account";
        GuildBind(command, "@id",id);
        GuildBind(command, "@account",account);
        using var reader=command.ExecuteReader();
        var result=reader.Read()?new DungeonDespairProgress(reader.GetInt32(0),reader.GetInt32(1),reader.GetInt32(2)):new();
        result.Validate();
        return result;
    }

    public DungeonDespairProgress LoadDespairProgress(AccountOwners.Lease owner,Character expected) => owner.Execute(() =>
    {
        using var db=database.Open();

        var participantResult = LoadDespairProgressInTransaction(db, null, owner, expected);
        return participantResult;
    });

    // 保留原入口的提交判据；拒绝/回放不会由外层盲目提交部分写入。
    internal DungeonDespairProgress LoadDespairProgressInTransaction(System.Data.Common.DbConnection db, System.Data.Common.DbTransaction? tx, AccountOwners.Lease owner, Character expected)
    {
        using var identity=db.CreateCommand(); identity.Transaction = tx;
        identity.CommandText="SELECT count(*) FROM characters WHERE id=@id AND account=@account AND name=@name";
        GuildBind(identity, "@id",expected.Id);
        GuildBind(identity, "@account",owner.Account);
        GuildBind(identity, "@name",expected.Name);
        if(Convert.ToInt64(identity.ExecuteScalar())!=1) throw new InvalidOperationException("绝望进度角色归属变化");
        return ReadDespairProgress(db,tx,owner.Account,expected.Id);
    }

    static void ValidateDespairEntry(DbConnection db,DbTransaction tx,AccountOwners.Lease owner,
        Character expected,DungeonSpecialEntry entry)
    {
        if(entry.Kind!=DungeonSpecialEntryKind.Despair) return;
        var progress=entry.DespairProgress ?? throw new InvalidDataException("绝望入场缺少原楼层版本");
        progress.Validate();
        if(progress.NextLayer!=entry.Layer || progress.LastClearDay==entry.Day ||
            ReadDespairProgress(db,tx,owner.Account,expected.Id)!=progress)
            throw new InvalidOperationException("绝望楼层或当日通关状态已变化");
        using var command=db.CreateCommand();
        command.Transaction=tx;
        command.CommandText=(db is SqliteConnection ? """
            INSERT INTO dungeon_despair_progress(character_id,account,next_layer,last_clear_day,clear_count)
            VALUES(@id,@account,@layer,@day,@count) ON CONFLICT(character_id) DO NOTHING
            """ : "INSERT INTO dungeon_despair_progress(character_id,account,next_layer,last_clear_day,clear_count) SELECT @id,@account,@layer,@day,@count WHERE NOT EXISTS(SELECT 1 FROM dungeon_despair_progress WHERE character_id=@id)");
        GuildBind(command, "@id",expected.Id);
        GuildBind(command, "@account",owner.Account);
        GuildBind(command, "@layer",progress.NextLayer);
        GuildBind(command, "@day",progress.LastClearDay);
        GuildBind(command, "@count",progress.ClearCount);
        command.ExecuteNonQuery();
    }
}
