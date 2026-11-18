using System.Data.Common;
using System.Collections.Immutable;
using DfoServer.Game.Accounts;
using DfoServer.Game.Characters;
using DfoServer.Game.Pvp;
using Microsoft.Data.Sqlite;

namespace DfoServer.Persistence;

internal sealed partial class CharacterRepository : IPvpTotalTeamStore
{
    public bool IsPvpTotalTeamNameTaken(AccountOwners.Lease owner, string name) => owner.Execute(() =>
    {
        using var db = database.Open();

        var result = IsPvpTotalTeamNameTakenInTransaction(db, null, owner, name);
        return result;
    });

    // 保留原入口的提交判据；拒绝/回放不会由外层盲目提交部分写入。
    internal bool IsPvpTotalTeamNameTakenInTransaction(System.Data.Common.DbConnection db, System.Data.Common.DbTransaction? tx, AccountOwners.Lease owner, string name)
    {
        using var query = db.CreateCommand(); query.Transaction = tx;
        query.CommandText = "SELECT EXISTS(SELECT 1 FROM account_pvp_total_teams WHERE name=@name AND account<>@account)";
        GuildBind(query, "@name", name);
        GuildBind(query, "@account", owner.Account);
        return Convert.ToInt64(query.ExecuteScalar()) == 1;
    }

    public PvpTotalTeam? ReadPvpTotalTeam(AccountOwners.Lease owner) => owner.Execute(() =>
    {
        using var db = database.Open();

        var result = ReadPvpTotalTeamInTransaction(db, null, owner);
        return result;
    });

    // 保留原入口的提交判据；拒绝/回放不会由外层盲目提交部分写入。
    internal PvpTotalTeam? ReadPvpTotalTeamInTransaction(System.Data.Common.DbConnection db, System.Data.Common.DbTransaction? tx, AccountOwners.Lease owner)
    {
        return ReadPvpTotalTeam(db, tx, owner.Account);
    }

    static PvpTotalTeam? ReadPvpTotalTeam(DbConnection db, DbTransaction? tx, string account)
    {
        using var query = db.CreateCommand();
        query.Transaction = tx;
        query.CommandText = "SELECT team_id,revision,name,first_id,second_id,third_id FROM account_pvp_total_teams WHERE account=@account";
        GuildBind(query, "@account", account);
        using var reader = query.ExecuteReader();
        if (!reader.Read()) return null;
        ushort? Character(int at) => reader.IsDBNull(at) ? null : checked((ushort)reader.GetInt32(at));
        return new(Guid.ParseExact(DirectoryName(reader, 0), "N"), reader.GetInt64(1), DirectoryName(reader, 2),
            [Character(3), Character(4), Character(5)]);
    }

    public PvpTotalTeam? SavePvpTotalTeam(AccountOwners.Lease owner, PvpTotalTeam? expected, PvpTotalTeam desired,
        ImmutableArray<CharacterRosterEntry> characters) => owner.Execute(() =>
    {
        if (desired.Id == Guid.Empty || !PvpTotalTeam.ValidName(desired.Name) || !desired.Complete ||
            desired.Characters.Distinct().Count() != 3 || characters.IsDefault || characters.Length != 3 ||
            !desired.Characters.SequenceEqual(characters.Select(row => (ushort?)row.Id)) ||
            desired.Revision != (expected?.Revision ?? 0) ||
            expected is not null && (desired.Id != expected.Id || desired.Name != expected.Name))
            throw new InvalidOperationException("总力编队规划身份无效");
        using var db = database.Open();
        using var write = database.BeginWrite(db, "CharacterRepository.SavePvpTotalTeam");
        using var tx = write.Transaction;

        var result = SavePvpTotalTeamInTransaction(db, tx, out bool commit, owner, expected, desired, characters);
        if (commit) tx.Commit();
        return result;
    });

    // 保留原入口的提交判据；拒绝/回放不会由外层盲目提交部分写入。
    internal PvpTotalTeam? SavePvpTotalTeamInTransaction(System.Data.Common.DbConnection db, System.Data.Common.DbTransaction tx, out bool commit, AccountOwners.Lease owner, PvpTotalTeam? expected, PvpTotalTeam desired, ImmutableArray<CharacterRosterEntry> characters)
    {
        commit = false;
        if (desired.Id == Guid.Empty || !PvpTotalTeam.ValidName(desired.Name) || !desired.Complete ||
            desired.Characters.Distinct().Count() != 3 || characters.IsDefault || characters.Length != 3 ||
            !desired.Characters.SequenceEqual(characters.Select(row => (ushort?)row.Id)) ||
            desired.Revision != (expected?.Revision ?? 0) ||
            expected is not null && (desired.Id != expected.Id || desired.Name != expected.Name))
            throw new InvalidOperationException("总力编队规划身份无效");
        var current = ReadPvpTotalTeam(db, tx, owner.Account);
        if (expected is null ? current is not null : current is null || !current.SameLineup(expected))
            throw new InvalidOperationException("总力编队版本已变化");
        using var command = db.CreateCommand();
        command.Transaction = tx;
        GuildBind(command, "@account", owner.Account);
        // 名册只读身份在同一提交事务内复验，不能把角色换槽或改名后的旧索引保存成新角色。
        command.CommandText = "SELECT slot,name,job,grow_type,level FROM characters WHERE account=@account AND id=@id";
        var id = IntegerParameter(command, "@id");
        foreach (var character in characters)
        {
            id.Value = character.Id;
            using var reader = command.ExecuteReader();
            if (!reader.Read() || reader.GetInt32(0) != character.Slot || DirectoryName(reader, 1) != character.Name ||
                reader.GetInt32(2) != character.Job || reader.GetInt32(3) != character.GrowType || reader.GetInt32(4) != character.Level)
                throw new InvalidOperationException("总力编队角色归属、身份或资格已变化");
        }
        if (current is not null && current.Characters.SequenceEqual(desired.Characters))
        {
            commit = true;
            return current;
        }
        GuildBind(command, "@name", desired.Name);
        command.CommandText = "SELECT EXISTS(SELECT 1 FROM account_pvp_total_teams WHERE name=@name AND account<>@account)";
        if (Convert.ToInt64(command.ExecuteScalar()) == 1) return null;
        GuildBind(command, "@team", desired.Id.ToString("N"));
        long revision = checked(desired.Revision + 1);
        GuildBind(command, "@revision", revision);
        GuildBind(command, "@before", desired.Revision);
        GuildBind(command, "@first", desired.Characters[0]!.Value);
        GuildBind(command, "@second", desired.Characters[1]!.Value);
        GuildBind(command, "@third", desired.Characters[2]!.Value);
        command.CommandText = (db is SqliteConnection ? """
            INSERT INTO account_pvp_total_teams(account,team_id,revision,name,first_id,second_id,third_id)
            VALUES(@account,@team,@revision,@name,@first,@second,@third)
            ON CONFLICT(account) DO UPDATE SET revision=excluded.revision,
                first_id=excluded.first_id,second_id=excluded.second_id,third_id=excluded.third_id
            WHERE account_pvp_total_teams.team_id=@team AND account_pvp_total_teams.revision=@before
            """ : "UPDATE account_pvp_total_teams SET revision=@revision, first_id=@first,second_id=@second,third_id=@third WHERE account=@account AND (account_pvp_total_teams.team_id=@team AND account_pvp_total_teams.revision=@before); INSERT INTO account_pvp_total_teams(account,team_id,revision,name,first_id,second_id,third_id) SELECT @account,@team,@revision,@name,@first,@second,@third WHERE NOT EXISTS(SELECT 1 FROM account_pvp_total_teams WHERE account=@account)");
        if (command.ExecuteNonQuery() != 1) throw new InvalidOperationException("总力编队提交冲突");
        commit = true;
        return desired with { Revision = revision };
    }

    static void RemovePvpTotalCharacter(DbConnection db, DbTransaction tx, string account, ushort character)
    {
        using var command = db.CreateCommand();
        command.Transaction = tx;
        command.CommandText = """
            UPDATE account_pvp_total_teams SET revision=revision+1,
                first_id=CASE WHEN first_id=@id THEN NULL ELSE first_id END,
                second_id=CASE WHEN second_id=@id THEN NULL ELSE second_id END,
                third_id=CASE WHEN third_id=@id THEN NULL ELSE third_id END
            WHERE account=@account AND (first_id=@id OR second_id=@id OR third_id=@id)
            """;
        GuildBind(command, "@account", account);
        GuildBind(command, "@id", character);
        command.ExecuteNonQuery();
    }
}
