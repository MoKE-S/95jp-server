using System.Data.Common;
using System.Text.Json;
using DfoServer.Game.Accounts;
using DfoServer.Game.Characters;
using DfoServer.Game.Pvp;
using Microsoft.Data.Sqlite;

namespace DfoServer.Persistence;

internal sealed partial class CharacterRepository
{
    static PvpTrainingSkills? ReadPvpTrainingSkills(DbConnection db,ushort id,DbTransaction? transaction)
    {
        using var command=db.CreateCommand();command.Transaction=transaction;
        command.CommandText="SELECT state_json FROM character_pvp_training_skills WHERE character_id=@id";
        DirectoryBind(command, "@id",id);
        if(DirectoryScalarText(command.ExecuteScalar()) is not string json) return null;
        var state=JsonSerializer.Deserialize<PvpTrainingSkills>(json) ?? throw new InvalidDataException("空训练技能快照");
        state.Validate();
        return state with {Learning=Freeze(state.Learning),Arena=state.Arena is null ? null : Freeze(state.Arena)};
        static CharacterLearningState Freeze(CharacterLearningState value)=>value with
            {Trees=Array.AsReadOnly(value.Trees.Select(tree=>tree.Freeze()).ToArray())};
    }

    public Character CommitPvpTrainingSkills(AccountOwners.Lease owner,PvpTrainingSkillPlan plan)=>owner.Execute(()=>
    {
        var expected=plan.Expected;plan.After.Validate();
        if(plan.OperationId==Guid.Empty || !plan.Result.Success || !Enum.IsDefined(plan.Kind) ||
            plan.Result.State!=(plan.Kind==PvpSkillPlanKind.Training ? plan.After.Learning : plan.After.Arena) ||
            plan.Kind==PvpSkillPlanKind.Training && expected.Position is not {Town:10,Area:4} ||
            plan.Kind==PvpSkillPlanKind.Training && (plan.After.Arena!=expected.PvpTrainingSkills?.Arena ||
                plan.After.ArenaJob!=expected.PvpTrainingSkills?.ArenaJob || plan.After.ArenaGrowType!=expected.PvpTrainingSkills?.ArenaGrowType) ||
            plan.Kind!=PvpSkillPlanKind.Training && (plan.After.ArenaJob!=expected.Job || plan.After.ArenaGrowType!=(expected.GrowType & 15)) ||
            plan.Kind==PvpSkillPlanKind.Arena && (plan.After.QuestId!=(expected.PvpTrainingSkills?.QuestId ?? 0) ||
                plan.After.AcceptanceId!=(expected.PvpTrainingSkills?.AcceptanceId ?? Guid.Empty)) ||
            plan.Kind!=PvpSkillPlanKind.Copy && (plan.After.CopyChoice!=(expected.PvpTrainingSkills?.CopyChoice ?? 0) ||
                plan.After.CopyQuestId!=(expected.PvpTrainingSkills?.CopyQuestId ?? 0) ||
                plan.After.CopyAcceptanceId!=(expected.PvpTrainingSkills?.CopyAcceptanceId ?? Guid.Empty)) ||
            plan.Kind!=PvpSkillPlanKind.Training && !expected.ActiveMainQuests.SequenceEqual(plan.ActiveAfter) ||
            plan.Kind==PvpSkillPlanKind.Copy && (expected.PvpTrainingSkills is not {CopyChoice:0} source ||
                source.QuestId!=plan.After.CopyQuestId || source.AcceptanceId!=plan.After.CopyAcceptanceId ||
                !DfoServer.Game.Quests.QuestEligibility.Completed(expected).Contains(source.QuestId)) ||
            plan.After.Learning.Experience!=expected.Learning.Experience)
            throw new InvalidDataException("训练技能事务身份或规划无效");
        using var db=database.Open();using var write=database.BeginWrite(db, "CharacterRepository.CommitPvpTrainingSkills");
        using var tx=write.Transaction;

        var result = CommitPvpTrainingSkillsInTransaction(db, tx, out bool commit, owner, plan);
        if (commit) tx.Commit();
        return result;
    });

    // 保留原入口的提交判据；拒绝/回放不会由外层盲目提交部分写入。
    internal Character CommitPvpTrainingSkillsInTransaction(System.Data.Common.DbConnection db, System.Data.Common.DbTransaction tx, out bool commit, AccountOwners.Lease owner, PvpTrainingSkillPlan plan)
    {
        commit = false;
        var expected=plan.Expected;plan.After.Validate();
        if(plan.OperationId==Guid.Empty || !plan.Result.Success || !Enum.IsDefined(plan.Kind) ||
            plan.Result.State!=(plan.Kind==PvpSkillPlanKind.Training ? plan.After.Learning : plan.After.Arena) ||
            plan.Kind==PvpSkillPlanKind.Training && expected.Position is not {Town:10,Area:4} ||
            plan.Kind==PvpSkillPlanKind.Training && (plan.After.Arena!=expected.PvpTrainingSkills?.Arena ||
                plan.After.ArenaJob!=expected.PvpTrainingSkills?.ArenaJob || plan.After.ArenaGrowType!=expected.PvpTrainingSkills?.ArenaGrowType) ||
            plan.Kind!=PvpSkillPlanKind.Training && (plan.After.ArenaJob!=expected.Job || plan.After.ArenaGrowType!=(expected.GrowType & 15)) ||
            plan.Kind==PvpSkillPlanKind.Arena && (plan.After.QuestId!=(expected.PvpTrainingSkills?.QuestId ?? 0) ||
                plan.After.AcceptanceId!=(expected.PvpTrainingSkills?.AcceptanceId ?? Guid.Empty)) ||
            plan.Kind!=PvpSkillPlanKind.Copy && (plan.After.CopyChoice!=(expected.PvpTrainingSkills?.CopyChoice ?? 0) ||
                plan.After.CopyQuestId!=(expected.PvpTrainingSkills?.CopyQuestId ?? 0) ||
                plan.After.CopyAcceptanceId!=(expected.PvpTrainingSkills?.CopyAcceptanceId ?? Guid.Empty)) ||
            plan.Kind!=PvpSkillPlanKind.Training && !expected.ActiveMainQuests.SequenceEqual(plan.ActiveAfter) ||
            plan.Kind==PvpSkillPlanKind.Copy && (expected.PvpTrainingSkills is not {CopyChoice:0} source ||
                source.QuestId!=plan.After.CopyQuestId || source.AcceptanceId!=plan.After.CopyAcceptanceId ||
                !DfoServer.Game.Quests.QuestEligibility.Completed(expected).Contains(source.QuestId)) ||
            plan.After.Learning.Experience!=expected.Learning.Experience)
            throw new InvalidDataException("训练技能事务身份或规划无效");
        var current=Require(db,tx,owner.Account,expected.Name);
        string after=JsonSerializer.Serialize(plan.After);
        using var command=db.CreateCommand();command.Transaction=tx;
        GuildBind(command, "@id",expected.Id);GuildBind(command, "@account",owner.Account);
        GuildBind(command, "@operation",plan.OperationId.ToString("N"));
        GuildBind(command, "@before",expected.Revision);GuildBind(command, "@state",after);
        command.CommandText="SELECT state_json,operation_id,before_revision FROM character_pvp_training_skills WHERE character_id=@id";
        using(var reader=command.ExecuteReader())
            if(reader.Read() && DirectoryName(reader, 1)==plan.OperationId.ToString("N"))
            {
                if(DirectoryName(reader, 0)!=after || reader.GetInt64(2)!=expected.Revision || current.Revision!=expected.Revision+1 ||
                    !current.ActiveMainQuests.SequenceEqual(plan.ActiveAfter) || !SameLearning(current.Learning,expected.Learning))
                    throw new InvalidOperationException("已提交的训练技能快照已过期，不恢复旧投影");
                return current;
            }
        if(current.Id!=expected.Id || current.Revision!=expected.Revision || current.Job!=expected.Job ||
            current.GrowType!=expected.GrowType || current.Level!=expected.Level ||
            !SameLearning(current.Learning,expected.Learning) || !current.ActiveMainQuests.SequenceEqual(expected.ActiveMainQuests) ||
            JsonSerializer.Serialize(current.PvpTrainingSkills)!=JsonSerializer.Serialize(expected.PvpTrainingSkills))
            throw new InvalidOperationException("训练技能原角色快照已变化");
        command.CommandText="UPDATE characters SET revision=revision+1 WHERE id=@id AND account=@account AND revision=@before";
        if(command.ExecuteNonQuery()!=1) throw new InvalidOperationException("训练技能角色版本失配");
        command.CommandText=(db is SqliteConnection ? """
            INSERT INTO character_pvp_training_skills VALUES(@id,@state,@operation,@before)
            ON CONFLICT(character_id) DO UPDATE SET state_json=@state,operation_id=@operation,before_revision=@before
            """ : "UPDATE character_pvp_training_skills SET state_json=@state,operation_id=@operation,before_revision=@before WHERE character_id=@id; INSERT INTO character_pvp_training_skills(character_id,state_json,operation_id,before_revision) SELECT @id,@state,@operation,@before WHERE NOT EXISTS(SELECT 1 FROM character_pvp_training_skills WHERE character_id=@id)");
        command.ExecuteNonQuery();
        WriteQuestConditions(db,tx,current.Id,current.ActiveMainQuests,plan.ActiveAfter);
        commit = true;
        return current with {Revision=current.Revision+1,PvpTrainingSkills=plan.After,ActiveMainQuests=plan.ActiveAfter};
    }
}
