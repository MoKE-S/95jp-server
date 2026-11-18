using System.Data.Common;
using System.Text.Json;
using DfoServer.Game.Accounts;
using DfoServer.Game.Pvp;

namespace DfoServer.Persistence;

internal sealed partial class CharacterRepository : IPvpArenaResultStore
{
    public PvpArenaResultRecord CommitPvpArenaResult(AccountOwners.Lease reporter, PvpArenaResultRecord result) =>
        reporter.Execute(() =>
        {
            result.Validate();
            if (!result.Participants.Any(row => row.Account == reporter.Account))
                throw new InvalidOperationException("非本局账号不能提交决斗结果");
            string snapshot = JsonSerializer.Serialize(result);
            using var db = database.Open();
            using var write = database.BeginWrite(db, "CharacterRepository.CommitPvpArenaResult");
            using var tx = write.Transaction;

        var committed = CommitPvpArenaResultInTransaction(db, tx, out bool commit, reporter, result);
        if (commit) tx.Commit();
        return committed;
    });

    // 保留原入口的提交判据；拒绝/回放不会由外层盲目提交部分写入。
    internal PvpArenaResultRecord CommitPvpArenaResultInTransaction(System.Data.Common.DbConnection db, System.Data.Common.DbTransaction tx, out bool commit, AccountOwners.Lease reporter, PvpArenaResultRecord result)
    {
        commit = false;
            result.Validate();
            if (!result.Participants.Any(row => row.Account == reporter.Account))
                throw new InvalidOperationException("非本局账号不能提交决斗结果");
            string snapshot = JsonSerializer.Serialize(result);
            using var command = db.CreateCommand();
            command.Transaction = tx;
            GuildBind(command, "@match", result.MatchId.ToString("N"));
            command.CommandText = "SELECT result_json FROM pvp_arena_match_results WHERE match_id=@match";
            if (DirectoryScalarText(command.ExecuteScalar()) is string existing)
            {
                if (!string.Equals(existing, snapshot, StringComparison.Ordinal))
                    throw new InvalidOperationException("同一决斗局不能提交不同结果");
                commit = true;
                return result;
            }
            // 一行保存整局所有成员，任何异常均不会留下部分胜负；不改写对手在线角色或资产。
            GuildBind(command, "@result", snapshot);
            GuildBind(command, "@at", result.FinishedAt);
            command.CommandText = "INSERT INTO pvp_arena_match_results(match_id,result_json,finished_at) VALUES(@match,@result,@at)";
            command.ExecuteNonQuery();
            // 只为这次新提交生成来源，不给既有历史回执补造奖励；离线者由自己的新owner恢复消费。
            GuildBind(command, "@mode", (int)result.RatingMode);
            var account = TextParameter(command, "@account");
            var character = IntegerParameter(command, "@id");
            var outcome = IntegerParameter(command, "@outcome");
            command.CommandText = """
                INSERT INTO character_pvp_rating_claims(match_id,character_id,account,rating_mode,outcome)
                SELECT @match,id,account,@mode,@outcome FROM characters WHERE id=@id AND account=@account
                """;
            foreach (var participant in result.Participants)
            {
                account.Value = participant.Account;
                outcome.Value = (int)participant.Outcome;
                foreach (ushort id in result.RatingMode == PvpRatingMode.Total
                    ? participant.TotalTeam!.Characters.Select(id => id!.Value) : [participant.CharacterId])
                {
                    character.Value = id;
                    command.ExecuteNonQuery();
                }
            }
            if (result.RatingMode == PvpRatingMode.Total) InsertPvpTotalRatingClaims(db, tx, result);
            commit = true;
            return result;
    }

    public PvpArenaResultRecord? ReadPvpArenaResult(AccountOwners.Lease reader, Guid matchId) => reader.Execute(() =>
    {
        using var db = database.Open();

        var result = ReadPvpArenaResultInTransaction(db, null, reader, matchId);
        return result;
    });

    // 保留原入口的提交判据；拒绝/回放不会由外层盲目提交部分写入。
    internal PvpArenaResultRecord? ReadPvpArenaResultInTransaction(System.Data.Common.DbConnection db, System.Data.Common.DbTransaction? tx, AccountOwners.Lease reader, Guid matchId)
    {
        using var command = db.CreateCommand(); command.Transaction = tx;
        GuildBind(command, "@match", matchId.ToString("N"));
        command.CommandText = "SELECT result_json FROM pvp_arena_match_results WHERE match_id=@match";
        if (DirectoryScalarText(command.ExecuteScalar()) is not string snapshot) return null;
        var result = JsonSerializer.Deserialize<PvpArenaResultRecord>(snapshot) ??
            throw new InvalidDataException("整局决斗回执为空");
        result.Validate();
        return result.Participants.Any(row => row.Account == reader.Account) ? result : null;
    }
}
