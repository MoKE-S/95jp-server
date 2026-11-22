using System.Data.Common;
using DfoServer.Game.Accounts;
using DfoServer.Game.Characters;
using DfoServer.Game.Quests;

namespace DfoServer.Persistence;

internal sealed partial class CharacterRepository : IQuestHiddenHistoryStore
{
    public bool HasQuestDungeonClear(AccountOwners.Lease owner, Character expected, int dungeonId, int count) => owner.Execute(() =>
    {
        if (dungeonId <= 0 || count <= 0) return false;
        using var db = database.Open();
        using var command = db.CreateCommand();
        GuildBind(command, "@id", expected.Id);
        GuildBind(command, "@account", owner.Account);
        GuildBind(command, "@revision", expected.Revision);
        GuildBind(command, "@dungeon", dungeonId);
        GuildBind(command, "@count", count);
        command.CommandText = """
            SELECT EXISTS(SELECT 1 FROM characters WHERE id=@id AND account=@account AND revision=@revision)
              AND (SELECT count(*) FROM
                (SELECT 1 FROM character_dungeon_settlement_receipts
                 WHERE character_id=@id AND account=@account AND dungeon_id=@dungeon
                 UNION ALL
                 SELECT 1 FROM character_raid_runs WHERE character_id=@id AND account=@account
                   AND raid_type=3 AND state=2 AND phase1_event IS NOT NULL AND @dungeon=291100397
                 LIMIT @count) AS clears)=@count
            """;
        return Convert.ToInt32(command.ExecuteScalar()) != 0;
    });
}
