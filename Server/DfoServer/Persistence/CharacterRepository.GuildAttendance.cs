using Microsoft.Data.Sqlite;
using System.Data.Common;
using DfoServer.Game.Accounts;
using DfoServer.Game.Guild;

namespace DfoServer.Persistence;

internal sealed partial class CharacterRepository : IGuildAttendanceStore
{
    public uint ReadGuildAttendanceCount(uint guildId, long now)
    {
        using var db = database.Open();
        using var tx = AccountDatabase.ReadSnapshot(db);
        using var command = GuildCommand(db, tx, """
            SELECT count(*) FROM guild_attendance a JOIN guild_members m
              ON m.character_id=a.character_id AND m.guild_id=a.guild_id AND m.joined_at_unix=a.joined_at_unix
            WHERE a.guild_id=@guild AND a.business_day_unix=@day AND a.observed_at_unix<=@now
            """, ("@guild", guildId), ("@day", GuildAttendanceDay.Start(now)), ("@now", now));
        return checked((uint)Convert.ToInt64(command.ExecuteScalar()));
    }

    public bool ObserveGuildAttendance(AccountOwners.Lease owner, ushort characterId, long observedAtUnix) =>
        owner.Execute(() =>
        {
            if (observedAtUnix <= 0) return false;
            long day = GuildAttendanceDay.Start(observedAtUnix);
            using var db = database.Open();
            using var write = database.BeginWrite(db, "CharacterRepository.ObserveGuildAttendance");
            using var tx = write.Transaction;

        var result = ObserveGuildAttendanceInTransaction(db, tx, out bool commit, owner, characterId, observedAtUnix);
        if (commit) tx.Commit();
        return result;
    });

    // 保留原入口的提交判据；拒绝/回放不会由外层盲目提交部分写入。
    internal bool ObserveGuildAttendanceInTransaction(DbConnection db, DbTransaction tx, out bool commit, AccountOwners.Lease owner, ushort characterId, long observedAtUnix)
    {
        commit = false;
            if (observedAtUnix <= 0) return false;
            long day = GuildAttendanceDay.Start(observedAtUnix);
            // 记录当前账号本次会籍的真实入城观察，不从在线历史回填出勤，不产生任何奖励。
            using var command = GuildCommand(db, tx, (db is SqliteConnection ? """
                INSERT INTO guild_attendance(character_id,guild_id,joined_at_unix,business_day_unix,observed_at_unix)
                SELECT m.character_id,m.guild_id,m.joined_at_unix,@day,@observed
                FROM guild_members m JOIN characters c ON c.id=m.character_id
                WHERE c.id=@id AND c.account=@account AND m.joined_at_unix<=@observed
                ON CONFLICT(guild_id,business_day_unix,character_id,joined_at_unix) DO NOTHING
                """ : "INSERT INTO guild_attendance(character_id,guild_id,joined_at_unix,business_day_unix,observed_at_unix) SELECT m.character_id,m.guild_id,m.joined_at_unix,@day,@observed FROM guild_members m JOIN characters c ON c.id=m.character_id WHERE c.id=@id AND c.account=@account AND m.joined_at_unix<=@observed AND NOT EXISTS(SELECT 1 FROM guild_attendance a WHERE a.guild_id=m.guild_id AND a.business_day_unix=@day AND a.character_id=m.character_id AND a.joined_at_unix=m.joined_at_unix)"), ("@id", characterId), ("@account", owner.Account), ("@day", day), ("@observed", observedAtUnix));
            bool changed = command.ExecuteNonQuery() != 0;
            commit = true;
            return changed;
    }

    public GuildAttendanceView? ReadGuildAttendance(AccountOwners.Lease owner, ushort characterId, long nowUnix) =>
        owner.Execute(() =>
        {
            if (nowUnix <= 0) return null;
            using var db = database.Open();
            using var tx = AccountDatabase.ReadSnapshot(db);

        var result = ReadGuildAttendanceInTransaction(db, tx, owner, characterId, nowUnix);
        return result;
    });

    // 保留原入口的提交判据；拒绝/回放不会由外层盲目提交部分写入。
    internal GuildAttendanceView? ReadGuildAttendanceInTransaction(DbConnection db, DbTransaction tx, AccountOwners.Lease owner, ushort characterId, long nowUnix)
    {
            if (nowUnix <= 0) return null;
            using var command = GuildCommand(db, tx, """
                SELECT m.guild_id,g.master_character_id FROM guild_members m
                JOIN characters c ON c.id=m.character_id JOIN guilds g ON g.guild_id=m.guild_id
                WHERE c.id=@id AND c.account=@account
                """, ("@id", characterId), ("@account", owner.Account));
            uint guild;
            ushort master;
            using (var row = command.ExecuteReader())
            {
                if (!row.Read()) return null;
                guild = checked((uint)row.GetInt64(0));
                master = checked((ushort)row.GetInt32(1));
            }
            long day = GuildAttendanceDay.Start(nowUnix);
            command.CommandText = """
                SELECT c.id,c.name,c.level,c.job,c.grow_type,m.grade,a.observed_at_unix
                FROM guild_attendance a JOIN guild_members m ON m.character_id=a.character_id
                  AND m.guild_id=a.guild_id AND m.joined_at_unix=a.joined_at_unix
                JOIN characters c ON c.id=m.character_id
                WHERE a.guild_id=@guild AND a.business_day_unix=@day AND a.observed_at_unix<=@now
                ORDER BY a.observed_at_unix,c.id
                """;
            command.Parameters.Clear();
            GuildBind(command, "@guild", guild);
            GuildBind(command, "@day", day);
            GuildBind(command, "@now", nowUnix);
            var members = new List<GuildAttendanceRow>();
            using (var row = command.ExecuteReader())
                while (row.Read())
                {
                    ushort id = checked((ushort)row.GetInt32(0));
                    members.Add(new(id, DirectoryName(row, 1), checked((ushort)row.GetInt32(2)), checked((byte)row.GetInt32(3)),
                        checked((byte)row.GetInt32(4)), GuildRoleRules.NormalizeGrade(id, master, checked((byte)row.GetInt32(5))),
                        row.GetInt64(6)));
                }
            return new GuildAttendanceView(guild, day, members.ToArray());
    }
}
