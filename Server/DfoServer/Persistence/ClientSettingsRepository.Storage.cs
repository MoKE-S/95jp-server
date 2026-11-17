using System.Data;
using System.Data.Common;

namespace DfoServer.Persistence;

internal sealed partial class ClientSettingsRepository
{
    void SettingsBind(DbCommand command, string name, object value) =>
        AccountDatabase.Bind(command, name, name == "@account" && value is string account ? database.AccountValue(account) : value);

    static DbParameter SettingsParameter(DbCommand command, string name, DbType type)
    {
        var parameter = command.CreateParameter(); parameter.ParameterName = name; parameter.DbType = type;
        command.Parameters.Add(parameter); return parameter;
    }
}
