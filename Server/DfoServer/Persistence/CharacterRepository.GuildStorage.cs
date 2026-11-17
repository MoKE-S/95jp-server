using System.Data.Common;
using Microsoft.Data.Sqlite;
using MySqlConnector;

namespace DfoServer.Persistence;

internal sealed partial class CharacterRepository
{
    static void GuildBind(DbCommand command, string name, object? value) =>
        DirectoryBind(command, name, value is string text ? DirectoryText(command.Connection!, text) : value);

    static bool GuildConstraint(DbException error) => error is SqliteException { SqliteErrorCode: 19 } ||
        error is MySqlException { Number: 1062 or 1451 or 1452 or 4025 or 1644 };

    // SQLite内建LOWER只折叠ASCII；二进制文本不交给Maria的Unicode大小写规则。
    static string GuildAsciiLower(string expression)
    {
        string result = "CONVERT(" + expression + " USING binary)";
        for (int code = 'A'; code <= 'Z'; code++)
            result = $"REPLACE({result},0x{code:X2},0x{code + 32:X2})";
        return result;
    }
}
