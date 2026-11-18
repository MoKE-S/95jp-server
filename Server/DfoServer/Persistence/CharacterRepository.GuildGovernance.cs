using Microsoft.Data.Sqlite;
using System.Data.Common;
using DfoServer.Game.Guild;

namespace DfoServer.Persistence;

internal static class GuildRecommendedChannelSchema
{
    public const string Sql = """
        CREATE TABLE IF NOT EXISTS guild_recommended_channels(
            guild_id INTEGER PRIMARY KEY REFERENCES guilds(guild_id) ON DELETE CASCADE,
            region INTEGER NOT NULL CHECK(typeof(region)='integer' AND region BETWEEN 0 AND 249),
            channel INTEGER NOT NULL CHECK(typeof(channel)='integer' AND channel BETWEEN 1 AND 255)
        );
        """;
}

internal sealed partial class CharacterRepository : IGuildGovernanceStore
{
    public GuildManagementCommit ChangeGuildGovernance(GuildManagementIdentity actor, GuildGovernanceChange change, long now) =>
        actor.Owner.Execute(() =>
        {
            if (!actor.IsCurrent()) return new GuildManagementCommit(3);
            using var db = database.Open();
            using var write = database.BeginWrite(db, "CharacterRepository.ChangeGuildGovernance");
            using var transaction = write.Transaction;

        var result = ChangeGuildGovernanceInTransaction(db, transaction, out bool commit, actor, change, now);
        if (commit) transaction.Commit();
        return result;
    });

    // 保留原入口的提交判据；拒绝/回放不会由外层盲目提交部分写入。
    internal GuildManagementCommit ChangeGuildGovernanceInTransaction(DbConnection db, DbTransaction transaction, out bool commit, GuildManagementIdentity actor, GuildGovernanceChange change, long now)
    {
        commit = false;
            if (!actor.IsCurrent()) return new GuildManagementCommit(3);
            var state = ReadManagement(db, transaction, actor.Owner.Account, actor.CharacterId);
            if (state is null) return new(34);
            ushort error = GuildGovernanceRules.Validate(state, actor.CharacterId, change);
            if (error != 0) return new(error);
            uint guildId = state.Guild.Id;
            using var command = GuildCommand(db, transaction, "SELECT 1", ("@guild", guildId));
            bool changed;
            switch (change.Action)
            {
                case GuildGovernanceAction.MasterTransfer:
                {
                    var successor = change.Target!;
                    // 会长字段与双方职位在同一写事务变更；不改目标角色资产，也不取得目标账号锁。
                    command.CommandText = """
                        SELECT m.grade FROM guild_members m JOIN characters c ON c.id=m.character_id
                        WHERE m.guild_id=@guild AND c.id=@target AND c.account=@account AND c.name=@name
                        """;
                    GuildBind(command, "@target", successor.Id);
                    GuildBind(command, "@account", successor.Account);
                    GuildBind(command, "@name", successor.Name);
                    if (command.ExecuteScalar() is not long grade || grade == 5) return new(86);
                    command.CommandText = "UPDATE guilds SET master_character_id=@target WHERE guild_id=@guild AND master_character_id=@actor";
                    GuildBind(command, "@actor", actor.CharacterId);
                    if (command.ExecuteNonQuery() != 1) return new(36);
                    command.CommandText = """
                        UPDATE guild_members SET grade=CASE WHEN character_id=@target THEN 1 ELSE 4 END
                        WHERE guild_id=@guild AND character_id IN (@actor,@target)
                        """;
                    if (command.ExecuteNonQuery() != 2) throw new InvalidOperationException("会长转让成员状态不完整");
                    changed = true;
                    break;
                }
                case GuildGovernanceAction.RecommendedChannel:
                {
                    var channel = change.RecommendedChannel!.Identity;
                    if (channel != actor.Channel) return new(7);
                    changed = state.RecommendedChannel != channel;
                    if (!changed) break;
                    command.CommandText = (db is SqliteConnection ? """
                        INSERT INTO guild_recommended_channels(guild_id,region,channel) VALUES(@guild,@region,@channel)
                        ON CONFLICT(guild_id) DO UPDATE SET region=excluded.region,channel=excluded.channel
                        """ : "UPDATE guild_recommended_channels SET region=@region,channel=@channel WHERE guild_id=@guild; INSERT INTO guild_recommended_channels(guild_id,region,channel) SELECT @guild,@region,@channel WHERE NOT EXISTS(SELECT 1 FROM guild_recommended_channels WHERE guild_id=@guild)");
                    GuildBind(command, "@region", channel.ServerIndex);
                    GuildBind(command, "@channel", channel.Number);
                    command.ExecuteNonQuery();
                    break;
                }
                case GuildGovernanceAction.RolePermissions:
                case GuildGovernanceAction.RoleName:
                {
                    var role = state.Roles[change.Grade];
                    uint mask = change.Action == GuildGovernanceAction.RolePermissions ? change.Permissions : role.Permissions;
                    string name = change.Action == GuildGovernanceAction.RoleName ? change.Text : role.Name;
                    changed = role.Permissions != mask || role.Name != name;
                    if (!changed) break;
                    command.CommandText = (db is SqliteConnection ? """
                        INSERT INTO guild_roles(guild_id,grade,permissions,name) VALUES(@guild,@grade,@mask,@name)
                        ON CONFLICT(guild_id,grade) DO UPDATE SET permissions=excluded.permissions,name=excluded.name
                        """ : "UPDATE guild_roles SET permissions=@mask,name=@name WHERE guild_id=@guild AND grade=@grade; INSERT INTO guild_roles(guild_id,grade,permissions,name) SELECT @guild,@grade,@mask,@name WHERE NOT EXISTS(SELECT 1 FROM guild_roles WHERE guild_id=@guild AND grade=@grade)");
                    GuildBind(command, "@grade", change.Grade);
                    GuildBind(command, "@mask", mask);
                    GuildBind(command, "@name", name);
                    command.ExecuteNonQuery();
                    break;
                }
                case GuildGovernanceAction.Settings:
                {
                    var selected = change.Settings!;
                    command.CommandText = "SELECT COALESCE((SELECT webpage FROM guild_settings WHERE guild_id=@guild),0)";
                    bool currentWebpage = Convert.ToInt64(command.ExecuteScalar()) != 0;
                    changed = (selected.Mask & GuildGovernanceRules.Promotion) != 0 &&
                            (state.Promotion != selected.Promotion || currentWebpage != selected.Webpage) ||
                        (selected.Mask & GuildGovernanceRules.Tags) != 0 && state.Tags != selected.Tags ||
                        (selected.Mask & GuildGovernanceRules.JoinMode) != 0 && state.JoinMode != selected.JoinMode;
                    if (!changed) break;
                    command.CommandText = (db is SqliteConnection ? "INSERT INTO guild_settings(guild_id) VALUES(@guild) ON CONFLICT(guild_id) DO NOTHING" : "INSERT INTO guild_settings(guild_id) SELECT @guild WHERE NOT EXISTS(SELECT 1 FROM guild_settings WHERE guild_id=@guild)");
                    command.ExecuteNonQuery();
                    // 客户端会携带未选择字段的旧值；只有选中位参与比较、修改与权限判定。
                    command.CommandText = """
                        UPDATE guild_settings SET
                            promotion=CASE WHEN @promotion THEN @text ELSE promotion END,
                            webpage=CASE WHEN @promotion THEN @webpage ELSE webpage END,
                            tags=CASE WHEN @tags THEN @tagValue ELSE tags END,
                            join_mode=CASE WHEN @join THEN @mode ELSE join_mode END
                        WHERE guild_id=@guild AND
                            ((@promotion AND (promotion<>@text OR webpage<>@webpage)) OR
                             (@tags AND tags<>@tagValue) OR (@join AND join_mode<>@mode))
                        """;
                    GuildBind(command, "@promotion", (selected.Mask & GuildGovernanceRules.Promotion) != 0);
                    GuildBind(command, "@tags", (selected.Mask & GuildGovernanceRules.Tags) != 0);
                    GuildBind(command, "@join", (selected.Mask & GuildGovernanceRules.JoinMode) != 0);
                    GuildBind(command, "@text", selected.Promotion);
                    GuildBind(command, "@webpage", selected.Webpage);
                    GuildBind(command, "@tagValue", selected.Tags);
                    GuildBind(command, "@mode", selected.JoinMode);
                    changed = command.ExecuteNonQuery() != 0;
                    break;
                }
                case GuildGovernanceAction.MemberGrade:
                {
                    if (change.Region != actor.Channel.ServerIndex) return new(3);
                    var target = change.Target!;
                    command.CommandText = """
                        SELECT m.grade FROM guild_members m JOIN characters c ON c.id=m.character_id
                        WHERE m.guild_id=@guild AND c.id=@target AND c.account=@account AND c.name=@name
                        """;
                    GuildBind(command, "@target", target.Id);
                    GuildBind(command, "@account", target.Account);
                    GuildBind(command, "@name", target.Name);
                    object? grade = command.ExecuteScalar();
                    if (grade is null || grade is DBNull) return new(3);
                    if (Convert.ToByte(grade) == 1) return new(87);
                    // 存量0号只作普通会员；会长资格始终同时依赖公会会长字段。
                    byte current = GuildRoleRules.NormalizeGrade(target.Id, state.MasterId, Convert.ToByte(grade));
                    if (current == 1) return new(87);
                    changed = current != change.Grade;
                    if (!changed) break;
                    command.CommandText = "UPDATE guild_members SET grade=@grade WHERE guild_id=@guild AND character_id=@target";
                    GuildBind(command, "@grade", change.Grade);
                    if (command.ExecuteNonQuery() != 1) return new(3);
                    break;
                }
                default:
                    return new(23);
            }
            long revision = changed ? TouchManagement(db, transaction, guildId) : state.Revision;
            if (!actor.IsCurrent()) return new(3);
            commit = true;
            return new(0, guildId, revision, Members: state.Members);
    }
}
