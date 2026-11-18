using System.Data.Common;
using DfoServer.Game.Accounts;
using DfoServer.Game.BattlePass;
using DfoServer.Game.Characters;
using DfoServer.Game.Dungeons;

namespace DfoServer.Persistence;

internal sealed partial class CharacterRepository : IBattlePassAltarDeathStore
{
    public bool CommitBattlePassAltarDeath(AccountOwners.Lease owner, Character expected,
        SinglePlayerDungeonRun run, PreparedDungeonDeath prepared) => owner.Execute(() =>
    {
        if (battlePassMissionPolicy is null) return false;
        if (quests is null || prepared.BattlePassActivity is not {} fact ||
            !fact.MatchesAltarNonTarget(run,prepared,expected,quests))
            throw new InvalidDataException("祭坛独立战令提交需要原已发布非目标死亡、角色与接取目录的冻结事实");
        using var db=database.Open();
        using var write=database.BeginWrite(db, "CharacterRepository.CommitBattlePassAltarDeath",deferred:true);
        using var tx=write.Transaction;

        var result = CommitBattlePassAltarDeathInTransaction(db, tx, out bool commit, owner, expected, run, prepared);
        if (commit) tx.Commit();
        return result;
    });

    // 保留原入口的提交判据；拒绝/回放不会由外层盲目提交部分写入。
    internal bool CommitBattlePassAltarDeathInTransaction(System.Data.Common.DbConnection db, System.Data.Common.DbTransaction tx, out bool commit, AccountOwners.Lease owner, Character expected, SinglePlayerDungeonRun run, PreparedDungeonDeath prepared)
    {
        commit = false;
        if (battlePassMissionPolicy is null) return false;
        if (quests is null || prepared.BattlePassActivity is not {} fact ||
            !fact.MatchesAltarNonTarget(run,prepared,expected,quests))
            throw new InvalidDataException("祭坛独立战令提交需要原已发布非目标死亡、角色与接取目录的冻结事实");
        var current=Require(db,tx,owner.Account,expected.Name);
        if (current.Id!=expected.Id || current.Revision!=expected.Revision ||
            !current.ActiveMainQuests.SequenceEqual(expected.ActiveMainQuests))
            throw new InvalidOperationException("祭坛独立战令提交的角色revision或原接取已变化");
        using var command=db.CreateCommand();command.Transaction=tx;
        command.CommandText="SELECT season_key FROM account_battle_pass_source_events WHERE account=@account AND source_kind=@kind AND source_id=@source";
        GuildBind(command, "@account",owner.Account);GuildBind(command, "@kind",fact.SourceKind);
        GuildBind(command, "@source",fact.SourceId);
        if (DirectoryScalarText(command.ExecuteScalar()) is string season)
        {
            if (battlePassMissionPolicy is null || season!=battlePassMissionPolicy.SeasonKey)
                throw new InvalidDataException("原祭坛独立死亡来源的冻结赛季不一致");
            commit = true;
            return true;
        }
        // 仅原来源、任务进度与季版本同事务提交；不写角色、原任务或普通经验回执。
        ApplyBattlePassDungeonDeath(db,tx,owner.Account,run,prepared);
        bool recorded=DirectoryScalarText(command.ExecuteScalar()) is string;
        commit = true;
        return recorded;
    }
}
