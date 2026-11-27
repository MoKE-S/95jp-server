using System.Data.Common;
using System.Collections.Immutable;
using System.Text.Json;
using DfoServer.Game.Currency;
using DfoServer.Game.Inventory.Services;
using DfoServer.Game.Raids;
using Microsoft.Data.Sqlite;

namespace DfoServer.Persistence;

internal sealed partial class CharacterRepository : ILukeRaidLifecycleStore
{
    // 调用方不持Account/Battle/Party领域gate；仅操作666原事务签发的身份行，不读写Selected或资产。
    bool ILukeRaidLifecycleStore.IsRetryable(Exception error) => SqliteBusyRetry.IsBusy(error);

    public LukePhaseCommit CommitLukePhase(AntonRaidBattle.LukePhaseSettlement candidate)
    {
        using var db = database.Open();
        using var write = database.BeginWrite(db, "CharacterRepository.CommitLukePhase");
        using var tx = write.Transaction;
        using var command = db.CreateCommand(); command.Transaction = tx;
        string instance = candidate.Instance.ToString("N"), prefix = candidate.Phase == 0 ? "phase0" : "phase1";
        GuildBind(command, "@instance", instance);
        GuildBind(command, "@type", (byte)candidate.RaidType);
        GuildBind(command, "@event", candidate.Event.ToString("N"));
        GuildBind(command, "@anchor", candidate.Anchor.ToUnixTimeSeconds());
        GuildBind(command, "@week", candidate.Week);
        IntegerParameter(command, "@id"); TextParameter(command, "@account");
        TextParameter(command, "@receipt"); IntegerParameter(command, "@state");
        IntegerParameter(command, "@clear");
        IntegerParameter(command, "@entryEpoch"); IntegerParameter(command, "@rewardEpoch");
        command.CommandText = "SELECT EXISTS(SELECT 1 FROM character_raid_reward_receipts WHERE instance_id=@instance AND raid_type<>@type)";
        if (Convert.ToInt32(command.ExecuteScalar()) != 0) throw new InvalidDataException("卢克终结不能覆盖其它类型实例");
        bool configuredUnlimited = RaidLimits.Unlimited(candidate.RaidType);
        var rows = ReadPhaseRows();
        var pending = candidate.Members.Select(member => (Member: member, Row: rows.GetValueOrDefault((member.Character, member.Account))))
            .Where(row => row.Row is { State: 0, Receipt: null } stored && row.Member.Present && stored.Source == candidate.Source)
            .Select(row => (row.Member, Row: row.Row!)).ToArray();
        var clears = ReadCounts(candidate.FinalPhase ? pending : [], clear: true);
        var eligibility = ReadCounts(pending.Where(row => row.Member.CommittedRuns >= candidate.Policy.MinimumCommittedRuns &&
            (!candidate.FinalPhase || clears.GetValueOrDefault((row.Member.Character, row.Member.Account, row.Row.EntryEpoch)) < candidate.WeeklyClearLimit || configuredUnlimited || row.Row.RewardEpoch == RaidLimitSettings.ExemptEpoch)).ToArray(), clear: false);
        var result = ImmutableArray.CreateBuilder<RaidPhaseEligibility>(candidate.Members.Length);
        var materials = new Dictionary<string, ImmutableSortedDictionary<int, AccountMaterialBalance>>(StringComparer.Ordinal);
        foreach (var member in candidate.Members)
        {
            var frozenRewards = candidate.RewardsFor(member.Character);
            command.Parameters["@id"].Value = member.Character; command.Parameters["@account"].Value = member.Account;
            int state = -1; string? source = null;
            long entryEpoch = 0, rewardEpoch = 0;
            if (rows.TryGetValue((member.Character, member.Account), out var stored))
            {
                state = stored.State; source = stored.Source; entryEpoch = stored.EntryEpoch; rewardEpoch = stored.RewardEpoch;
                command.Parameters["@entryEpoch"].Value = entryEpoch; command.Parameters["@rewardEpoch"].Value = rewardEpoch;
                if (stored.Receipt is not null)
                {
                    var previous = JsonSerializer.Deserialize<RaidPhaseEligibility>(stored.Receipt)
                        ?? throw new InvalidDataException("卢克已提交阶段回执为空");
                    bool sameOffers = AntonRaidBattle.SameLukeOffers(previous.Offers, frozenRewards.Offers);
                    bool reducedOffers = !sameOffers && candidate.SongLimit is not null &&
                        RaidSongQuota.IsOfferReduction(previous.Offers, frozenRewards.Offers);
                    if (source != candidate.Source || stored.Event != candidate.Event.ToString("N") || stored.Anchor != candidate.Anchor.ToUnixTimeSeconds() ||
                        previous.Instance != candidate.Instance || previous.RaidType != candidate.RaidType || previous.Phase != candidate.Phase ||
                        previous.Event != candidate.Event || previous.Anchor != candidate.Anchor.ToUnixTimeSeconds() ||
                        previous.Character != member.Character || previous.Week != candidate.Week || previous.Source != frozenRewards.Source ||
                        !(sameOffers || reducedOffers))
                        throw new InvalidDataException("卢克阶段终结事件或来源发生变化");
                    result.Add(previous); continue;
                }
            }
            bool present = state == 0 && member.Present && source == candidate.Source;
            bool counts = present && candidate.FinalPhase;
            string reason = state < 0 ? "admission-missing" : source != candidate.Source ? "admission-source-changed" :
                !present ? "admission-abandoned" : "eligible";
            bool unlimited = configuredUnlimited || rewardEpoch == RaidLimitSettings.ExemptEpoch;
            if (counts && !unlimited)
            {
                if (clears.GetValueOrDefault((member.Character, member.Account, entryEpoch)) >= candidate.WeeklyClearLimit)
                { counts = false; present = false; reason = "weekly-clear-limit"; }
            }
            bool eligible = present;
            if (eligible && member.CommittedRuns < candidate.Policy.MinimumCommittedRuns)
            { eligible = false; reason = "phase-participation"; }
            if (eligible && !unlimited)
            {
                if (eligibility.GetValueOrDefault((member.Character, member.Account, rewardEpoch)) >= candidate.Policy.WeeklyEligibilityLimit)
                { eligible = false; reason = "phase-eligibility-limit"; }
            }
            var offers = frozenRewards.Offers;
            int songAmount = 0;
            foreach (var offer in offers)
                songAmount = checked(songAmount + RaidSongQuota.PositiveAmount(offer.Grants));
            if (eligible && candidate.SongLimit is { } songLimit && songAmount > 0)
            {
                if (!materials.TryGetValue(member.Account, out var wallet))
                {
                    wallet = ReadAccountMaterials(db, member.Account, tx);
                    materials.Add(member.Account, wallet);
                }
                var balance = wallet.TryGetValue(RaidSongQuota.ItemId, out var found) ? found : AccountMaterialBalance.Empty;
                offers = RaidSongQuota.ClipOffersToRemaining(offers, balance, member.Character, songLimit,
                    AccountMaterialService.RaidWeek(candidate.Anchor));
            }
            var receipt = new RaidPhaseEligibility(candidate.Instance, candidate.RaidType, candidate.Phase, candidate.Event,
                candidate.Anchor.ToUnixTimeSeconds(), member.Character, counts, eligible, reason, frozenRewards.Source, candidate.Week, offers) { QuotaExempt = unlimited };
            result.Add(receipt);
            // 缺行不能补造；删角后Import同id仍无原instance能力。已放弃行只记拒绝结果，不重新激活。
            if (state < 0) continue;
            command.Parameters["@receipt"].Value = JsonSerializer.Serialize(receipt);
            command.Parameters["@state"].Value = candidate.FinalPhase ? counts ? 2 : 1 : state;
            command.Parameters["@clear"].Value = counts ? candidate.Week : DBNull.Value;
            command.CommandText = $"UPDATE character_raid_runs SET {prefix}_event=@event,{prefix}_anchor=@anchor,{prefix}_receipt=@receipt,state=@state" +
                (candidate.FinalPhase ? ",clear_week=@clear" : "") +
                $" WHERE character_id=@id AND account=@account AND instance_id=@instance AND raid_type=@type AND {prefix}_event IS NULL";
            if (command.ExecuteNonQuery() != 1) throw new InvalidOperationException("卢克阶段回执条件提交未命中原身份");
            if (counts && eligible && candidate.FiendwarNoFacilities)
                AddFiendwarTitleFact(db, tx, member.Character, member.Account, 7005);
            if (counts && eligible && candidate.FiendwarNoBaseThreat)
                AddFiendwarTitleFact(db, tx, member.Character, member.Account, 7004);
            ApplyBattlePassRaidCompletion(db,tx,candidate,receipt);
        }
        if (candidate.FinalPhase)
            CommitRaidGuildContribution(db, tx, candidate.Instance, candidate.RaidType, result,
                candidate.GuildParties, candidate.Anchor.ToUnixTimeSeconds());
        tx.Commit();
        return new(result.ToImmutable());

        Dictionary<(ushort Character, string Account), StoredLukePhase> ReadPhaseRows()
        {
            var found = new Dictionary<(ushort, string), StoredLukePhase>();
            // 当前政策人数远小于798；同时用角色主键前缀限定范围，避免仅按instance全表扫描。
            foreach (var batch in candidate.Members.Select(member => member.Character).Distinct().Chunk(798))
            {
                using var query = db.CreateCommand(); query.Transaction = tx;
                GuildBind(query, "@instance", instance); GuildBind(query, "@type", (byte)candidate.RaidType);
                var ids = new string[batch.Length];
                for (int row = 0; row < batch.Length; row++)
                {
                    ids[row] = "@member" + row;
                    GuildBind(query, ids[row], batch[row]);
                }
                // MariaDB稳定本次实例行的state/source/epoch；SQLite原写事务已串行保护。
                query.CommandText = $"SELECT character_id,account,state,source,entry_epoch,reward_epoch,{prefix}_event,{prefix}_anchor,{prefix}_receipt FROM character_raid_runs WHERE instance_id=@instance AND raid_type=@type AND character_id IN ({string.Join(',', ids)}) ORDER BY character_id" +
                    (db is SqliteConnection ? "" : " FOR UPDATE");
                using var reader = query.ExecuteReader();
                while (reader.Read())
                    found.Add((checked((ushort)reader.GetInt32(0)), DirectoryName(reader, 1)),
                        new(reader.GetInt32(2), DirectoryName(reader, 3), reader.GetInt64(4), reader.GetInt64(5),
                            reader.IsDBNull(6) ? null : DirectoryName(reader, 6), reader.IsDBNull(7) ? null : reader.GetInt64(7),
                            reader.IsDBNull(8) ? null : DirectoryName(reader, 8)));
            }
            return found;
        }

        Dictionary<(ushort Character, string Account, long Epoch), int> ReadCounts(
            (LukePhaseMember Member, StoredLukePhase Row)[] members, bool clear)
        {
            var found = new Dictionary<(ushort, string, long), int>();
            string epoch = clear ? "entry_epoch" : "reward_epoch";
            string eligibleValue = $"json_extract({prefix}_receipt,'$.Eligible')";
            string weekValue = $"json_extract({prefix}_receipt,'$.Week')";
            string predicate = $"{eligibleValue}=1 AND {weekValue}=@week AND COALESCE(CAST(json_extract({prefix}_receipt,'$.QuotaExempt') AS CHAR),'false') NOT IN ('true','1')";
            if (db is not SqliteConnection)
                predicate = $"JSON_TYPE({eligibleValue}) IN ('BOOLEAN','INTEGER','DOUBLE') AND JSON_TYPE({weekValue}) IN ('BOOLEAN','INTEGER','DOUBLE') AND {predicate}";
            // 3个公共参数加每位3个身份/代次参数，每批265位共798参数。
            foreach (var batch in members.Chunk(265))
            {
                using var query = db.CreateCommand(); query.Transaction = tx;
                GuildBind(query, "@instance", instance); GuildBind(query, "@type", (byte)candidate.RaidType);
                GuildBind(query, "@week", candidate.Week);
                var keys = new string[batch.Length];
                for (int row = 0; row < batch.Length; row++)
                {
                    GuildBind(query, "@id" + row, batch[row].Member.Character);
                    GuildBind(query, "@account" + row, batch[row].Member.Account);
                    GuildBind(query, "@epoch" + row, clear ? batch[row].Row.EntryEpoch : batch[row].Row.RewardEpoch);
                    keys[row] = $"(character_id=@id{row} AND account=@account{row} AND {epoch}=@epoch{row})";
                }
                query.CommandText = $"SELECT character_id,account,{epoch},count(*) FROM character_raid_runs WHERE raid_type=@type AND instance_id<>@instance AND " +
                    (clear ? "state=2 AND reward_epoch<>9223372036854775807 AND COALESCE(CAST(json_extract(COALESCE(phase1_receipt,phase0_receipt),'$.QuotaExempt') AS CHAR),'false') NOT IN ('true','1') AND clear_week=@week" : predicate) +
                    $" AND ({string.Join(" OR ", keys)}) GROUP BY character_id,account,{epoch}";
                using var reader = query.ExecuteReader();
                while (reader.Read())
                    found.Add((checked((ushort)reader.GetInt32(0)), DirectoryName(reader, 1), reader.GetInt64(2)), Convert.ToInt32(reader.GetValue(3)));
            }
            return found;
        }
    }

    sealed record StoredLukePhase(int State, string Source, long EntryEpoch, long RewardEpoch,
        string? Event, long? Anchor, string? Receipt);
}
