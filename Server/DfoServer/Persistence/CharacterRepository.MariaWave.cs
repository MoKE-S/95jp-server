using System.Collections.Immutable;
using DfoServer.Game.Accounts;
using DfoServer.Game.Characters;
using DfoServer.Game.Dungeons;
using DfoServer.GameWorld.Characters;
using MySqlConnector;

namespace DfoServer.Persistence;

internal sealed partial class CharacterRepository
{
    // 只在一次事务尝试内存活。角色行先锁定；任何已存在的事件都交回原逐笔重放校验。
    sealed class MariaWave(MySqlConnection db, MySqlTransaction tx, Character baseline) : IDisposable
    {
        internal readonly MySqlBatch Batch = new(db, tx);
        internal readonly List<Action<Func<int>>> Checks = [];
        internal MariaGrowthBatchState? Accounts;
        internal MariaDbRowCountWrites Writes = new();
        long persistedRevision = baseline.Revision;
        GuildExperienceEntitlement? entitlement;
        long validUntil;
        bool guildRead;

        internal bool Begin(AccountOwners.Lease owner, PreparedDungeonGrowthWave wave)
        {
            using var query = db.CreateCommand();
            query.Transaction = tx;
            query.Parameters.AddWithValue("@id", baseline.Id);
            query.Parameters.AddWithValue("@owner", DirectoryText(db, owner.Account));
            var events = new List<string>();
            foreach (var death in wave.Deaths)
            {
                string key = "@e" + events.Count;
                events.Add(key);
                query.Parameters.AddWithValue(key, death.Death.EventId.ToString("N"));
            }
            string ids = string.Join(',', events);
            query.CommandText = $"""
                SELECT id FROM characters WHERE id=@id AND account=@owner FOR UPDATE;
                SELECT EXISTS(SELECT 1 FROM character_dungeon_growth_receipts WHERE character_id=@id AND event_id IN ({ids}))
                    OR EXISTS(SELECT 1 FROM character_quest_clear_receipts WHERE character_id=@id AND event_id IN ({ids}));
                """;
            using var reader = query.ExecuteReader();
            if (!reader.Read()) throw new InvalidOperationException("成长角色或账号已变化");
            NextGrowthResult(reader);
            if (!reader.Read()) throw new InvalidOperationException("波次回执检查不完整");
            return !reader.GetBoolean(0);
        }

        internal ExperienceBonuses? Recheck(ExperienceBonuses? bonuses)
        {
            if (bonuses?.GuildEntitlement is not { } guild) return bonuses;
            if (!guildRead || guild != entitlement)
            {
                // READ COMMITTED 下对实际命中的会籍、福利行持共享锁；到期秒数仍逐怪判断。
                using var query = db.CreateCommand();
                query.Transaction = tx;
                query.CommandText = """
                    SELECT b.expires_unix FROM guild_members m JOIN guild_benefits b ON b.guild_id=m.guild_id AND b.type=1
                    WHERE m.character_id=@id AND m.guild_id=@guild AND m.joined_at_unix=@joined AND b.value>=@percent
                    LOCK IN SHARE MODE
                    """;
                query.Parameters.AddWithValue("@id", baseline.Id);
                query.Parameters.AddWithValue("@guild", guild.GuildId);
                query.Parameters.AddWithValue("@joined", guild.JoinedAtUnix);
                query.Parameters.AddWithValue("@percent", guild.Percent);
                var expires = query.ExecuteScalar();
                validUntil = Convert.ToInt64(expires);
                guildRead = expires is not null;
                entitlement = guild;
            }
            return validUntil > DateTimeOffset.UtcNow.ToUnixTimeSeconds() ? bonuses : bonuses with
            {
                Parts = bonuses.Parts.Where(part => part.Source != ExperienceBonusSource.Guild).ToImmutableArray()
            };
        }

        internal void Flush(AccountOwners.Lease owner, Character current)
        {
            Writes.AppendTo(Batch, Checks);
            if (current.Revision == persistedRevision)
            {
                if (Checks.Count != 0) ExecuteMariaDbCheckedWrites(Batch, Checks);
                return;
            }
            var update = GrowthReadCommand("""
                UPDATE characters SET level=@level,experience=@xp,gold=@gold,revision=@next
                WHERE id=@id AND account=@account AND revision=@revision AND equipment_slot_flags=@flags AND clone_title_item_id=@title;
                SELECT ROW_COUNT();
                """, ("@level", current.Level), ("@xp", checked((long)current.Learning.Experience)), ("@gold", current.Inventory.Gold),
                ("@next", current.Revision), ("@id", baseline.Id), ("@account", DirectoryText(db, owner.Account)),
                ("@revision", persistedRevision), ("@flags", baseline.EquipmentSlotFlags), ("@title", baseline.CloneTitleItemId));
            Batch.BatchCommands.Add(update);
            Checks.Add(read => { if (read() != 1) throw new InvalidOperationException("成长revision或账号已变化"); });
            ExecuteMariaDbCheckedWrites(Batch, Checks);
            Batch.BatchCommands.Clear();
            Checks.Clear();
            Writes = new();
            persistedRevision = current.Revision;
        }

        public void Dispose() => Batch.Dispose();
    }
}
