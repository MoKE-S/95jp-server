using System.Data.Common;
using System.Collections.Immutable;
using DfoServer.Game.Accounts;
using DfoServer.Game.Characters;
using Microsoft.Data.Sqlite;

namespace DfoServer.Persistence;

internal sealed partial class CharacterRepository : ICharacterNameHistoryStore
{
    public ImmutableArray<CharacterFormerName> ReadNameHistory(AccountOwners.Lease owner, ushort characterId) => owner.Execute(() =>
    {
        using var db = database.Open();

        var result = ReadNameHistoryInTransaction(db, null, owner, characterId);
        return result;
    });

    // 保留原入口的提交判据；拒绝/回放不会由外层盲目提交部分写入。
    internal ImmutableArray<CharacterFormerName> ReadNameHistoryInTransaction(DbConnection db, DbTransaction? tx, AccountOwners.Lease owner, ushort characterId)
    {
        using var command = db.CreateCommand(); command.Transaction = tx;
        command.CommandText = """
            SELECT former_name,changed_at FROM character_name_history
            WHERE character_id=@id AND account=@account ORDER BY revision DESC LIMIT 255
            """;
        GuildBind(command, "@id", characterId);
        GuildBind(command, "@account", owner.Account);
        using var reader = command.ExecuteReader();
        var rows = ImmutableArray.CreateBuilder<CharacterFormerName>();
        while (reader.Read()) rows.Add(new(DirectoryName(reader, 0), checked((uint)reader.GetInt64(1))));
        return rows.ToImmutable();
    }

    static void RecordFormerName(DbConnection db, DbTransaction tx, AccountOwners.Lease owner, Character before, string newName)
    {
        if (before.Name == newName) return;
        using var command = db.CreateCommand();
        command.Transaction = tx;
        command.CommandText = """
            INSERT INTO character_name_history(character_id,account,revision,former_name,changed_at)
            VALUES(@id,@account,@revision,@name,@at)
            """;
        GuildBind(command, "@id", before.Id);
        GuildBind(command, "@account", owner.Account);
        GuildBind(command, "@revision", before.Revision);
        GuildBind(command, "@name", before.Name);
        GuildBind(command, "@at", checked((uint)DateTimeOffset.UtcNow.ToUnixTimeSeconds()));
        command.ExecuteNonQuery();
    }
}
