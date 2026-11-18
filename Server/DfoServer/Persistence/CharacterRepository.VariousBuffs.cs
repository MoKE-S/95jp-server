using System.Data.Common;
using System.Collections.Immutable;
using System.Text.Json;
using DfoServer.Game.Inventory.Models;
using Microsoft.Data.Sqlite;

namespace DfoServer.Persistence;

internal sealed partial class CharacterRepository
{
    static ImmutableArray<VariousBuffState> ReadVariousBuffs(DbConnection db, DbTransaction? tx, ushort id, string account)
    {
        using var command = db.CreateCommand(); command.Transaction = tx;
        command.CommandText = "SELECT account,buffs FROM character_various_buffs WHERE character_id=@id";
        DirectoryBind(command, "@id", id);
        using var reader = command.ExecuteReader();
        if (!reader.Read()) return [];
        if (DirectoryName(reader, 0) != account) throw new InvalidDataException("通用Buff账号归属损坏");
        var rows = JsonSerializer.Deserialize<ImmutableArray<VariousBuffState>>(DirectoryName(reader, 1));
        VariousBuffState.Validate(rows);
        return rows;
    }

    static void WriteVariousBuffs(DbConnection db, DbTransaction tx, ushort id, string account, ImmutableArray<VariousBuffState> rows)
    {
        VariousBuffState.Validate(rows);
        using var command = db.CreateCommand(); command.Transaction = tx;
        command.CommandText = rows.IsEmpty ? "DELETE FROM character_various_buffs WHERE character_id=@id AND account=@account" : (db is SqliteConnection ? """
            INSERT INTO character_various_buffs(character_id,account,buffs) VALUES(@id,@account,@buffs)
            ON CONFLICT(character_id) DO UPDATE SET buffs=excluded.buffs WHERE account=excluded.account
            """ : "UPDATE character_various_buffs SET buffs=@buffs WHERE character_id=@id AND (account=@account); INSERT INTO character_various_buffs(character_id,account,buffs) SELECT @id,@account,@buffs WHERE NOT EXISTS(SELECT 1 FROM character_various_buffs WHERE character_id=@id)");
        DirectoryBind(command, "@id", id); DirectoryBind(command, "@account", DirectoryText(db, account));
        if (!rows.IsEmpty) DirectoryBind(command, "@buffs", JsonSerializer.Serialize(rows));
        command.ExecuteNonQuery();
    }
}
