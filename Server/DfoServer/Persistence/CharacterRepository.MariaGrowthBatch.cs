using System.Collections.Immutable;
using System.Globalization;
using DfoServer.Game.Adventure;
using DfoServer.Game.BattlePass;
using DfoServer.Game.Events;
using DfoServer.GameWorld.Adventure;
using DfoServer.GameWorld.Characters;
using MySqlConnector;

namespace DfoServer.Persistence;

internal sealed partial class CharacterRepository
{
    sealed record MariaGrowthAdventureSnapshot(bool PrivateCharacter, AdventureState? State, int StoredMonth,
        bool CreditExists, ulong Baseline, ulong Position);

    sealed record MariaGrowthBattlePassSnapshot(ServerEventSchedule Schedule, bool SeasonExists,
        long TotalExperience, byte PassType, long Revision, ImmutableHashSet<BattlePassRewardKey> RewardClaims,
        Dictionary<BattlePassMissionKey, long> Progress, HashSet<BattlePassMissionKey> Claims);

    sealed record MariaGrowthSourceEvent(string Kind, string Id, long OccurredAt);

    sealed class MariaGrowthBatchState
    {
        readonly string account;
        readonly object accountParameter;
        readonly uint characterId;
        readonly MariaGrowthAdventureSnapshot? adventure;
        readonly AdventureCatalog? adventureCatalog;
        readonly CharacterGrowthCatalog? growthCatalog;
        readonly BattlePassMissionPolicy? battlePassPolicy;
        readonly MariaGrowthBattlePassSnapshot? battlePass;
        readonly Dictionary<BattlePassMissionKey, long> progress;
        readonly HashSet<(string Kind, string Id)> sourceKeys = [];
        readonly List<MariaGrowthSourceEvent> sourceEvents = [];
        readonly Dictionary<BattlePassMissionKey, (long Before, long After)> progressWrites = [];
        AdventureCreditPlan? adventureCredit;
        bool ensureBattlePassSeason;

        internal MariaGrowthBatchState(string account, object accountParameter, uint characterId, MariaGrowthAdventureSnapshot? adventure,
            AdventureCatalog? adventureCatalog, CharacterGrowthCatalog? growthCatalog,
            BattlePassMissionPolicy? battlePassPolicy, MariaGrowthBattlePassSnapshot? battlePass)
        {
            this.account = account;
            this.accountParameter = accountParameter;
            this.characterId = characterId;
            this.adventure = adventure;
            this.adventureCatalog = adventureCatalog;
            this.growthCatalog = growthCatalog;
            this.battlePassPolicy = battlePassPolicy;
            this.battlePass = battlePass;
            progress = battlePass is null ? [] : new(battlePass.Progress);
        }

        internal AdventureCreditPlan? PlanAdventureCredit(AdventureCreditSource source, ulong amount,
            ulong effectivePosition, int levelBefore, int levelAfter, DateTimeOffset now)
        {
            if (adventureCatalog is not { } catalog || growthCatalog is null || adventure is null || adventure.PrivateCharacter)
                return null;
            var before = adventure.State ?? AdventureState.Initial(account, now);
            before = AdventurePeriod.Apply(before, catalog, now);
            before.Validate(catalog);
            ulong storedPosition = adventure.CreditExists ? adventure.Position : effectivePosition;
            ulong storedBaseline = adventure.CreditExists ? adventure.Baseline :
                levelBefore < AdventureCredit.CountingLevel ? 0 : storedPosition;
            return AdventureCredit.Apply(before, source, storedPosition, storedBaseline, effectivePosition, amount,
                AdventureCapForGrowth(growthCatalog), catalog, levelBefore, levelAfter) with { OccurredAt = now };
        }

        internal BattlePassMissionState? ReadBattlePassMissionState(BattlePassMissionPolicy policy, DateTimeOffset at)
        {
            if (battlePass is null || battlePassPolicy is null || policy.SeasonKey != battlePassPolicy.SeasonKey) return null;
            var active = ActiveBattlePassMissions(policy, at);
            var season = new BattlePassSeasonState(policy.SeasonKey, battlePass.TotalExperience, battlePass.PassType,
                battlePass.RewardClaims, battlePass.Revision);
            season.Validate();
            if (active.IsEmpty) return new(season, []);
            bool terminal = policy.Catalog.LevelAtTotalExperience(checked((ulong)season.TotalExperience)) >= 80;
            return new(season, active.Select(instance =>
            {
                long count = progress.GetValueOrDefault(instance.Key);
                bool completed = battlePass.Claims.Contains(instance.Key);
                return new BattlePassMissionSlot(instance, count, completed,
                    !terminal && !completed && count >= instance.Definition.RequiredCount && (!instance.Premium || season.PassType == 1));
            }).ToImmutableArray());
        }

        internal ImmutableArray<BattlePassMissionInstance> ActiveBattlePassMissions(BattlePassMissionPolicy policy,
            DateTimeOffset at)
        {
            if (battlePass is null) return [];
            if (policy.EventControlled && !ServerEventService.BattlePassScheduleActive(
                battlePass.Schedule, at, policy.DefaultEnabled)) return [];
            return policy.Active(at);
        }

        internal void RecordBattlePassSource(string kind, string id,
            DateTimeOffset at)
        {
            if (!sourceKeys.Add((kind, id))) throw new InvalidOperationException("同一成长事务重复产生战令来源");
            sourceEvents.Add(new(kind, id, at.ToUnixTimeSeconds()));
            EnsureBattlePassSeason();
        }

        internal void AddBattlePassProgress(BattlePassMissionSlot slot, long next)
        {
            long beforeOverlay = progress.GetValueOrDefault(slot.Instance.Key);
            if (next <= beforeOverlay || next > slot.Instance.Definition.RequiredCount)
                throw new InvalidOperationException("战令成长进度合并范围无效");
            long beforeStored = battlePass!.Progress.GetValueOrDefault(slot.Instance.Key);
            if (progressWrites.TryGetValue(slot.Instance.Key, out var existing)) beforeStored = existing.Before;
            progressWrites[slot.Instance.Key] = (beforeStored, next);
            progress[slot.Instance.Key] = next;
        }

        internal void EnsureBattlePassSeason() => ensureBattlePassSeason = battlePass is { SeasonExists: false };

        internal void RecordAdventureCredit(AdventureCreditPlan plan) => adventureCredit = plan;

        // 上一只的写命令已冻结。下一只只继承实际到账的余额、进度和版本，不重复追加来源。
        internal MariaGrowthBatchState NextDeath()
        {
            var nextAdventure = adventure;
            if (adventure is { PrivateCharacter: false } && adventureCredit is { } credit)
            {
                bool changed = credit.After != credit.Before;
                var state = changed ? credit.After with { Revision = checked(credit.Before.Revision + 1) }
                    : adventure.State ?? AdventureState.Initial(account, credit.OccurredAt ?? DateTimeOffset.UtcNow);
                nextAdventure = new(false, state, state.Month, true, credit.BaselineAfter, credit.PositionAfter);
            }
            var nextPass = battlePass is null ? null : battlePass with
            {
                SeasonExists = battlePass.SeasonExists || ensureBattlePassSeason,
                Revision = checked(battlePass.Revision + (progressWrites.Count == 0 ? 0 : 1)),
                Progress = progress
            };
            return new(account, accountParameter, characterId, nextAdventure, adventureCatalog, growthCatalog,
                battlePassPolicy, nextPass);
        }

        internal void AppendWrites(MySqlBatch batch, List<Action<Func<int>>> checks)
        {
            AppendAdventureWrites(batch, checks);
            AppendBattlePassWrites(batch, checks);
        }

        void AppendAdventureWrites(MySqlBatch batch, List<Action<Func<int>>> checks)
        {
            if (adventure is null || adventureCredit is not { } plan || adventureCatalog is not { } catalog) return;
            if (!adventure.PrivateCharacter && adventure.State is null)
            {
                var initial = AdventureState.Initial(account, plan.OccurredAt ?? DateTimeOffset.UtcNow);
                byte[] points = AdventurePoints(initial.Points);
                AddAffected(batch, checks, """
                    INSERT INTO account_adventures(account,revision,name,created_date,level,experience,remainder,
                      capsule_experience,brave_experience,points,month,name_initialized,capsule_week,login_streak_days,last_login_day,
                      opening_experience,excluded_experience)
                    SELECT @account,0,@name,@date,1,0,'0',0,0,@points,@month,0,0,0,0,'0','0'
                    WHERE NOT EXISTS(SELECT 1 FROM account_adventures WHERE account=@account)
                    """, Values(("@account", accountParameter), ("@name", initial.Name),
                    ("@date", initial.CreatedDate), ("@points", points), ("@month", initial.Month)),
                    count => count == 1, "冒险团账号行未按预读状态补建");
            }

            if (!adventure.PrivateCharacter && plan.After != plan.Before)
            {
                byte[] points = AdventurePoints(plan.After.Points);
                AddAffected(batch, checks, """
                    UPDATE account_adventures SET revision=revision+1,level=@level,experience=@experience,remainder=@remainder,
                      brave_experience=@brave,excluded_experience=@excluded,points=@points,month=@month,
                      capsule_experience=@capsule,capsule_week=@week
                    WHERE account=@account AND revision=@before
                    """, Values(("@level", plan.After.Level), ("@experience", checked((long)plan.After.Experience)),
                    ("@remainder", plan.After.Remainder.ToString(CultureInfo.InvariantCulture)),
                    ("@brave", checked((long)plan.After.BraveExperience)),
                    ("@excluded", plan.After.ExcludedExperience.ToString(CultureInfo.InvariantCulture)),
                    ("@points", points), ("@month", plan.After.Month),
                    ("@capsule", checked((long)plan.After.CapsuleExperience)), ("@week", plan.After.CapsuleWeek),
                    ("@account", accountParameter), ("@before", plan.Before.Revision)),
                    count => count == 1, "冒险团余额或周期版本失配");

                if (adventure.StoredMonth < plan.After.Month)
                {
                    int[] resetItems = catalog.Products.Values.Where(row => row.ResetType == 3)
                        .Select(row => row.ItemId).Distinct().ToArray();
                    if (resetItems.Length != 0)
                    {
                        var parameters = new List<(string Name, object Value)> { ("@account", accountParameter) };
                        var names = new string[resetItems.Length];
                        for (int index = 0; index < resetItems.Length; index++)
                        {
                            names[index] = "@item" + index.ToString(CultureInfo.InvariantCulture);
                            parameters.Add((names[index], resetItems[index]));
                        }
                        AddAffected(batch, checks,
                            "DELETE FROM account_adventure_purchases WHERE account=@account AND item_id IN (" + string.Join(',', names) + ")",
                            parameters, _ => true, "冒险团月限购清理结果无效");
                    }
                }
            }

            if (adventure.PrivateCharacter) return;
            if (!adventure.CreditExists)
            {
                AddAffected(batch, checks, """
                    INSERT INTO character_adventure_credits(character_id,account,baseline_experience,position_experience)
                    VALUES(@id,@account,@baseline,@position)
                    """, Values(("@id", characterId), ("@account", accountParameter),
                    ("@baseline", checked((long)plan.BaselineAfter)), ("@position", checked((long)plan.PositionAfter))),
                    count => count == 1, "冒险团角色里程行未建立");
            }
            else if (plan.PositionAfter != adventure.Position || plan.BaselineAfter != adventure.Baseline)
            {
                AddAffected(batch, checks, """
                    UPDATE character_adventure_credits SET baseline_experience=@baseline,position_experience=@position
                    WHERE character_id=@id AND account=@account AND baseline_experience=@oldBaseline AND position_experience=@oldPosition
                    """, Values(("@baseline", checked((long)plan.BaselineAfter)), ("@position", checked((long)plan.PositionAfter)),
                    ("@id", characterId), ("@account", accountParameter),
                    ("@oldBaseline", checked((long)adventure.Baseline)), ("@oldPosition", checked((long)adventure.Position))),
                    count => count == 1, "冒险团角色里程版本失配");
            }
        }

        void AppendBattlePassWrites(MySqlBatch batch, List<Action<Func<int>>> checks)
        {
            if (battlePass is null || battlePassPolicy is null || !ensureBattlePassSeason && sourceEvents.Count == 0) return;
            if (ensureBattlePassSeason)
            {
                AddAffected(batch, checks, """
                    INSERT INTO account_battle_pass_seasons(account,season_key)
                    SELECT @account,@season WHERE NOT EXISTS(
                      SELECT 1 FROM account_battle_pass_seasons WHERE account=@account AND season_key=@season)
                    """, Values(("@account", accountParameter), ("@season", battlePassPolicy.SeasonKey)),
                    count => count == 1, "战令赛季行未按预读状态补建");
            }
            foreach (var source in sourceEvents)
                AddAffected(batch, checks, """
                    INSERT INTO account_battle_pass_source_events(account,source_kind,source_id,season_key,occurred_at)
                    SELECT @account,@kind,@source,@season,@at WHERE NOT EXISTS(
                      SELECT 1 FROM account_battle_pass_source_events WHERE account=@account AND source_kind=@kind AND source_id=@source)
                    """, Values(("@account", accountParameter), ("@kind", source.Kind),
                    ("@source", source.Id), ("@season", battlePassPolicy.SeasonKey), ("@at", source.OccurredAt)),
                    count => count == 1, "战令来源已提交，不能重复累计");

            foreach (var row in progressWrites.OrderBy(pair => pair.Key.Category)
                .ThenBy(pair => pair.Key.Period).ThenBy(pair => pair.Key.Id))
            {
                var key = row.Key;
                var values = new (string Name, object Value)[]
                {
                    ("@account", accountParameter), ("@season", battlePassPolicy.SeasonKey),
                    ("@category", key.Category), ("@period", key.Period), ("@mission", key.Id),
                    ("@before", row.Value.Before), ("@next", checked((int)row.Value.After))
                };
                // 已存在的行必须匹配原计数；预读缺行只允许 INSERT，由唯一键拒绝后来的同键写入。
                string sql = battlePass.Progress.ContainsKey(key) ? """
                    UPDATE account_battle_pass_mission_progress SET current_count=@next
                    WHERE account=@account AND season_key=@season AND category=@category AND period_key=@period
                      AND mission_id=@mission AND current_count=@before
                    """ : """
                    INSERT INTO account_battle_pass_mission_progress(account,season_key,category,period_key,mission_id,current_count)
                    VALUES(@account,@season,@category,@period,@mission,@next)
                    """;
                AddAffected(batch, checks, sql, values, count => count == 1, "战令任务进度current_count版本失配");
            }
            if (progressWrites.Count != 0)
            {
                AddAffected(batch, checks, """
                    UPDATE account_battle_pass_seasons SET revision=@next
                    WHERE account=@account AND season_key=@season AND revision=@before
                    """, Values(("@next", checked(battlePass.Revision + 1)), ("@account", accountParameter),
                    ("@season", battlePassPolicy.SeasonKey), ("@before", battlePass.Revision)),
                    count => count == 1, "战令赛季revision版本失配");
            }
        }

        static (string Name, object Value)[] Values(params (string Name, object Value)[] values) => values;

        static byte[] AdventurePoints(ImmutableArray<uint> points)
        {
            byte[] bytes = new byte[20];
            for (int index = 0; index < points.Length; index++)
                System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(index * 4), points[index]);
            return bytes;
        }

        static void AddAffected(MySqlBatch batch, List<Action<Func<int>>> checks, string sql,
            IEnumerable<(string Name, object Value)> values, Func<int, bool> valid, string failure)
        {
            batch.BatchCommands.Add(Command(sql.TrimEnd().TrimEnd(';') + "; SELECT ROW_COUNT();", values));
            checks.Add(read =>
            {
                if (!valid(read())) throw new InvalidOperationException(failure);
            });
        }

        static MySqlBatchCommand Command(string sql, IEnumerable<(string Name, object Value)> values)
        {
            var command = new MySqlBatchCommand(sql);
            foreach (var (name, value) in values)
                command.Parameters.Add(new MySqlParameter(name, value ?? DBNull.Value));
            return command;
        }
    }

    static ulong AdventureCapForGrowth(CharacterGrowthCatalog growth) =>
        growth.GetLevelStartExperience(CharacterGrowthCatalog.MaximumSupportedLevel);
}
