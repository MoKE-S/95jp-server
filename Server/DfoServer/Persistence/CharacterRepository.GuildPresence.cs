using System.Data.Common;
using DfoServer.Game.Accounts;
using DfoServer.Game.Guild;

namespace DfoServer.Persistence;

internal sealed partial class CharacterRepository : IGuildPresenceStore
{
    public void ObserveGuildMemberOnline(AccountOwners.Lease owner, ushort characterId, long observedAtUnix) =>
        owner.Execute(() =>
        {
            if (observedAtUnix <= 0) return false;
            using var db = database.Open();
            using var write = database.BeginWrite(db, "CharacterRepository.ObserveGuildMemberOnline");
            using var transaction = write.Transaction;

        var result = ObserveGuildMemberOnlineInTransaction(db, transaction, out bool commit, owner, characterId, observedAtUnix);
        if (commit) transaction.Commit();
        return result;
    });

    // 保留原入口的提交判据；拒绝/回放不会由外层盲目提交部分写入。
    internal bool ObserveGuildMemberOnlineInTransaction(DbConnection db, DbTransaction transaction, out bool commit, AccountOwners.Lease owner, ushort characterId, long observedAtUnix)
    {
        commit = false;
            if (observedAtUnix <= 0) return false;
            using var command = db.CreateCommand();
            command.Transaction = transaction;
            // 会话代次由owner保护；条件更新同时防止账号串读、时钟回拨和晚到观察覆盖新入会记录。
            command.CommandText = """
                UPDATE guild_members SET last_login_unix=@observed
                WHERE character_id=@character AND joined_at_unix <= @observed
                    AND last_login_unix < @observed
                    AND EXISTS(SELECT 1 FROM characters c
                        WHERE c.id=guild_members.character_id AND c.account=@account)
                """;
            GuildBind(command, "@observed", observedAtUnix);
            GuildBind(command, "@character", characterId);
            GuildBind(command, "@account", owner.Account);
            bool changed = command.ExecuteNonQuery() != 0;
            commit = true;
            return changed;
    }
}
