using System.Data.Common;
using Microsoft.Data.Sqlite;
using DfoServer.Game.Accounts;
using DfoServer.Game.Characters;
using DfoServer.Game.Raids;
using DfoServer.Game.Titles;

namespace DfoServer.Persistence;

internal sealed partial class CharacterRepository : IFiendwarCounterStore
{
    public bool RecordFiendwarCounter(AccountOwners.Lease owner, Character expected,
        AntonRaidBattle.FiendwarCounterFact fact, string stream, uint sequence) => owner.Execute(() =>
    {
        ArgumentNullException.ThrowIfNull(fact);
        if (fact.Character != expected.Id || !fact.IsCurrent || string.IsNullOrEmpty(stream) || stream.Length > 256 || sequence == 0)
            throw new InvalidOperationException("漩涡破招事实的原角色或房间已失效");
        using var db = database.Open();
        using var write = database.BeginWrite(db, "CharacterRepository.RecordFiendwarCounter");
        using var tx = write.Transaction;
        if (!fact.IsCurrent) throw new InvalidOperationException("漩涡破招等待存储期间原房间已失效");
        using var command = db.CreateCommand(); command.Transaction = tx;
        command.CommandText = (db is SqliteConnection ? """
            INSERT INTO character_fiendwar_counter_stream(character_id,account,stream,sequence)
            SELECT @id,@account,@stream,@sequence WHERE EXISTS(
              SELECT 1 FROM characters WHERE id=@id AND account=@account AND revision=@revision)
            ON CONFLICT(character_id) DO UPDATE SET stream=excluded.stream,sequence=excluded.sequence
            WHERE account=@account AND (stream<>excluded.stream OR sequence<excluded.sequence);
            """ : "UPDATE character_fiendwar_counter_stream SET stream=@stream,sequence=@sequence WHERE character_id=@id AND account=@account AND (stream<>@stream OR sequence<@sequence) AND EXISTS(SELECT 1 FROM characters WHERE id=@id AND account=@account AND revision=@revision); INSERT INTO character_fiendwar_counter_stream(character_id,account,stream,sequence) SELECT @id,@account,@stream,@sequence WHERE EXISTS(SELECT 1 FROM characters WHERE id=@id AND account=@account AND revision=@revision) AND NOT EXISTS(SELECT 1 FROM character_fiendwar_counter_stream WHERE character_id=@id)");
        GuildBind(command, "@id", expected.Id); GuildBind(command, "@account", owner.Account);
        GuildBind(command, "@revision", expected.Revision); GuildBind(command, "@stream", stream);
        GuildBind(command, "@sequence", (long)sequence);
        if (command.ExecuteNonQuery() == 0) return false;
        AddFiendwarTitleFact(db, tx, expected.Id, owner.Account, 7006);
        tx.Commit();
        return true;
    });
}
