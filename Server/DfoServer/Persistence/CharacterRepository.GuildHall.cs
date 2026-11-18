using System.Data.Common;
using DfoServer.Game.Accounts;
using DfoServer.Game.Characters;
using DfoServer.Game.Guild;
using DfoServer.GameWorld.Towns;

namespace DfoServer.Persistence;

internal sealed partial class CharacterRepository : IGuildHallStore
{
    public Character? SaveGuildHallPosition(AccountOwners.Lease owner, Character expected, Location position, Location? returnPoint, DfoServer.Game.BattlePass.GuildHallEntryFact? entry = null) =>
        owner.Execute(() =>
        {
            using var db = database.Open();
            using var write = database.BeginWrite(db, "CharacterRepository.SaveGuildHallPosition");
            using var transaction = write.Transaction;

        var result = SaveGuildHallPositionInTransaction(db, transaction, out bool commit, owner, expected, position, returnPoint, entry);
        if (commit) transaction.Commit();
        return result;
    });

    // 保留原入口的提交判据；拒绝/回放不会由外层盲目提交部分写入。
    internal Character? SaveGuildHallPositionInTransaction(DbConnection db, DbTransaction transaction, out bool commit, AccountOwners.Lease owner, Character expected, Location position, Location? returnPoint, DfoServer.Game.BattlePass.GuildHallEntryFact? entry = null)
    {
        commit = false;
            // 会籍和落点同事务复核；被踢后的旧位置规划不能重新进入大厅。
            var guild = ReadGuildMembership(db, expected.Id, transaction);
            if (guild is null || expected.Guild?.Id != guild.Id) return null;
            var character = SaveInTransaction(db, transaction, owner, expected, position, returnPoint, null) with { Guild = guild };
            ApplyBattlePassGuildHallEntry(db, transaction, owner.Account, expected, position, guild.Id, entry);
            commit = true;
            return character;
    }
}
