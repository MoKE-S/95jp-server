using System.Data.Common;
using DfoServer.Game.Inventory.Models;
using DfoServer.GameWorld.Towns;
using Microsoft.Data.Sqlite;
using MySqlConnector;

namespace DfoServer.Persistence;

internal sealed partial class CharacterRepository
{
    const string PortablePromotionScopeFilter = "campaign=@campaign AND period=@period AND realm=@realm AND promotion_group=@group";

    static SqliteCommand WarCommand(SqliteConnection db, SqliteTransaction? tx, string account, ushort character, Guid battle)
    {
        var command = db.CreateCommand(); command.Transaction = tx;
        command.Parameters.AddWithValue("$account", account);
        command.Parameters.AddWithValue("$id", character);
        command.Parameters.AddWithValue("$battle", battle.ToString("N"));
        return command;
    }

    static SqliteCommand ManagementCommand(SqliteConnection db, SqliteTransaction? transaction, string sql,
        params (string Name, object Value)[] values)
    {
        var command = db.CreateCommand(); command.Transaction = transaction; command.CommandText = sql;
        foreach (var (name, value) in values) command.Parameters.AddWithValue(name, value);
        return command;
    }

    static DbCommand ManagementCommand(DbConnection db, DbTransaction? transaction, string sql,
        params (string Name, object Value)[] values)
    {
        var command = db.CreateCommand(); command.Transaction = transaction; command.CommandText = sql;
        foreach (var (name, value) in values) DirectoryBind(command, name, value);
        return command;
    }

    static DbCommand PromotionCommand(DbConnection db, DbTransaction tx,
        DfoServer.GameWorld.Items.PromotionScope scope, string account)
    {
        var command = db.CreateCommand(); command.Transaction = tx;
        DirectoryBind(command, "@account", DirectoryText(db, account));
        DirectoryBind(command, "@campaign", scope.Campaign); DirectoryBind(command, "@period", scope.Period);
        DirectoryBind(command, "@realm", scope.Realm); DirectoryBind(command, "@group", scope.Group);
        return command;
    }

    static void Bind(DbCommand command, string prefix, Location? position)
    {
        DirectoryBind(command, "@" + prefix + "town", position?.Town);
        DirectoryBind(command, "@" + prefix + "area", position?.Area);
        DirectoryBind(command, "@" + prefix + "x", position?.X);
        DirectoryBind(command, "@" + prefix + "y", position?.Y);
        DirectoryBind(command, "@" + prefix + "direction", position?.Direction);
    }

    // SQLite单条upsert返回1；Maria的单行更新分支返回2，不能扩展到普通CAS UPDATE。
    static bool SingleUpsert(DbConnection db, int affected) => affected == 1 || db is MySqlConnection && affected == 2;

    static DbParameter IntegerParameter(DbCommand command, string name)
    {
        var parameter = command.CreateParameter(); parameter.ParameterName = name;
        parameter.DbType = System.Data.DbType.Int64; command.Parameters.Add(parameter); return parameter;
    }
}
