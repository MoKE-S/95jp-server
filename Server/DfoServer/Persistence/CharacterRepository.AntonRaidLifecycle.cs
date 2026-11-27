using System.Data.Common;
using System.Collections.Immutable;
using System.Text.Json;
using DfoServer.Game.Raids;
using DfoServer.Game.Quests;
using Microsoft.Data.Sqlite;

namespace DfoServer.Persistence;

internal sealed partial class CharacterRepository : IAntonRaidLifecycleStore
{
    bool IAntonRaidLifecycleStore.IsRetryable(Exception error) => SqliteBusyRetry.IsBusy(error);
    // 复用666同事务签发的生命周期；阶段和通关次数独立于660领取，重复clear不重复计。
    public ImmutableArray<RaidPhaseEligibility> CommitAntonPhase(AntonRaidBattle.AntonPhaseSettlement candidate)
        => CommitAntonPhase(candidate, []);

    public ImmutableArray<RaidPhaseEligibility> CommitAntonPhase(AntonRaidBattle.AntonPhaseSettlement candidate,
        ImmutableArray<AntonPhaseQuestSnapshot> snapshots)
    {
        if (snapshots.IsDefault || snapshots.Select(row => row.Character).Distinct().Count() != snapshots.Length ||
            snapshots.Any(row => !candidate.Members.Any(member => member.Character == row.Character && member.Account == row.Account)))
            throw new InvalidDataException("安徒恩阶段任务快照不属于原成员");
        using var db = database.Open();
        using var write = database.BeginWrite(db, "CharacterRepository.CommitAntonPhase");
        using var tx = write.Transaction;
        using var command = db.CreateCommand(); command.Transaction = tx;
        string prefix = candidate.Phase == 0 ? "phase0" : "phase1";
        GuildBind(command, "@instance", candidate.Instance.ToString("N"));
        GuildBind(command, "@event", candidate.Event.ToString("N"));
        GuildBind(command, "@anchor", candidate.Anchor.ToUnixTimeSeconds());
        GuildBind(command, "@week", candidate.Week);
        IntegerParameter(command, "@id"); TextParameter(command, "@account");
        TextParameter(command, "@receipt"); IntegerParameter(command, "@state");
        IntegerParameter(command, "@clear");
        IntegerParameter(command, "@entryEpoch");
        var result = ImmutableArray.CreateBuilder<RaidPhaseEligibility>(candidate.Members.Length);
        foreach (var member in candidate.Members)
        {
            command.Parameters["@id"].Value = member.Character; command.Parameters["@account"].Value = member.Account;
            command.CommandText = $"SELECT state,source,entry_epoch,{prefix}_receipt,phase0_receipt,reward_epoch FROM character_raid_runs WHERE character_id=@id AND account=@account AND instance_id=@instance AND raid_type=0";
            int state;
            bool unlimited = RaidLimits.Unlimited(RaidKind.Anton);
            using (var reader = command.ExecuteReader())
            {
                if (!reader.Read() || DirectoryName(reader, 1) != member.Policy.Source)
                    throw new InvalidDataException("安徒恩阶段缺少原666身份或来源已变化");
                unlimited |= reader.GetInt64(5) == RaidLimitSettings.ExemptEpoch;
                state = reader.GetInt32(0); command.Parameters["@entryEpoch"].Value = reader.GetInt64(2);
                if (!reader.IsDBNull(3))
                {
                    var previous = JsonSerializer.Deserialize<RaidPhaseEligibility>(DirectoryName(reader, 3))
                        ?? throw new InvalidDataException("安徒恩阶段回执为空");
                    if (previous.Instance != candidate.Instance || previous.RaidType != RaidKind.Anton || previous.Phase != candidate.Phase ||
                        previous.Event != candidate.Event || previous.Anchor != candidate.Anchor.ToUnixTimeSeconds() ||
                        previous.Week != candidate.Week || previous.Character != member.Character || previous.Source != member.Policy.Source ||
                        candidate.TimedOut && (previous.Eligible || previous.CountsAsClear || previous.Reason != "phase-timeout") ||
                        !AntonRaidBattle.SameLukeOffers(previous.Offers, member.Policy.Offers))
                        throw new InvalidDataException("安徒恩阶段重放改变原事件或奖励");
                    result.Add(previous); continue;
                }
                if (candidate.Phase == 1 && reader.IsDBNull(4)) throw new InvalidDataException("安徒恩最终通关缺少阶段0回执");
            }
            bool eligible = !candidate.TimedOut && state == 0;
            if (eligible && candidate.Phase == 1 && !unlimited)
            {
                command.CommandText = "SELECT count(*) FROM character_raid_runs WHERE character_id=@id AND account=@account AND raid_type=0 AND state=2 AND reward_epoch<>9223372036854775807 AND COALESCE(CAST(json_extract(COALESCE(phase1_receipt,phase0_receipt),'$.QuotaExempt') AS CHAR),'false') NOT IN ('true','1') AND clear_week=@week AND entry_epoch=@entryEpoch AND instance_id<>@instance";
                eligible = Convert.ToInt32(command.ExecuteScalar()) < RaidRewardRules.WeeklyClearLimit;
            }
            bool counts = eligible && candidate.Phase == 1;
            var receipt = new RaidPhaseEligibility(candidate.Instance, RaidKind.Anton, candidate.Phase, candidate.Event,
                candidate.Anchor.ToUnixTimeSeconds(), member.Character, counts, eligible,
                candidate.TimedOut ? "phase-timeout" : eligible ? "eligible" : "admission-abandoned-or-weekly-limit", member.Policy.Source, candidate.Week, member.Policy.Offers)
            {
                QuotaExempt = unlimited,
                AntonQuestProgress = eligible && snapshots.SingleOrDefault(row => row.Character == member.Character) is { } snapshot
                    ? CommitAntonQuestProgress(db, tx, candidate.Phase, snapshot) : null
            };
            command.Parameters["@receipt"].Value = JsonSerializer.Serialize(receipt);
            command.Parameters["@state"].Value = candidate.TimedOut ? 1 : candidate.Phase == 1 ? counts ? 2 : 1 : state;
            command.Parameters["@clear"].Value = counts ? candidate.Week : DBNull.Value;
            command.CommandText = $"UPDATE character_raid_runs SET {prefix}_event=@event,{prefix}_anchor=@anchor,{prefix}_receipt=@receipt,state=@state" +
                (candidate.Phase == 1 ? ",clear_week=@clear" : "") +
                $" WHERE character_id=@id AND account=@account AND instance_id=@instance AND raid_type=0 AND {prefix}_event IS NULL";
            if (command.ExecuteNonQuery() != 1) throw new InvalidOperationException("安徒恩阶段条件提交未命中原身份");
            result.Add(receipt);
        }
        if (candidate.Phase == 1 && !candidate.TimedOut)
            CommitRaidGuildContribution(db, tx, candidate.Instance, RaidKind.Anton, result,
                candidate.GuildParties, candidate.Anchor.ToUnixTimeSeconds());
        tx.Commit(); return result.MoveToImmutable();
    }

    AntonPhaseQuestProgress? CommitAntonQuestProgress(DbConnection db, DbTransaction tx, int phase,
        AntonPhaseQuestSnapshot snapshot)
    {
        if (quests is null) return null;
        var before = ReadActiveMainQuests(db, snapshot.Character, tx).ToImmutableArray();
        using var command = db.CreateCommand(); command.Transaction = tx;
        GuildBind(command, "@id", snapshot.Character); GuildBind(command, "@account", snapshot.Account);
        command.CommandText = "SELECT revision FROM characters WHERE id=@id AND account=@account";
        if (command.ExecuteScalar() is not long revision || revision != snapshot.Revision || !before.SequenceEqual(snapshot.Active))
            throw new InvalidOperationException("安徒恩阶段任务角色或原版本已变化");
        var after = QuestRaidPhaseProgress.Apply(before, snapshot.Bindings, quests, phase);
        if (before.SequenceEqual(after)) return new(revision, revision, before, after) { Bindings = snapshot.Bindings };
        WriteQuestConditions(db, tx, snapshot.Character, before, after);
        GuildBind(command, "@revision", revision);
        command.CommandText = "UPDATE characters SET revision=revision+1 WHERE id=@id AND account=@account AND revision=@revision";
        if (command.ExecuteNonQuery() != 1) throw new InvalidOperationException("安徒恩阶段任务版本提交未命中原角色");
        return new(revision, checked(revision + 1), before, after) { Bindings = snapshot.Bindings };
    }
}
