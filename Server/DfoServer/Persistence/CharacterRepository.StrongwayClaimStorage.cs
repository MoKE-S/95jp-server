using System.Data.Common;

namespace DfoServer.Persistence;

internal sealed partial class CharacterRepository
{
    internal static bool[] ReadStrongwayClaims(DbConnection db, DbTransaction tx, string account, int week)
    {
        using var command = db.CreateCommand(); command.Transaction = tx;
        command.CommandText = "SELECT spec_id FROM account_strongway2019_event_claims WHERE account=@account AND period=CASE WHEN spec_id<2 THEN @week ELSE 0 END";
        DirectoryBind(command, "@account", DirectoryText(db, account)); DirectoryBind(command, "@week", week);
        var claimed = new bool[5];
        using var reader = command.ExecuteReader();
        while (reader.Read()) claimed[reader.GetInt32(0)] = true;
        return claimed;
    }
    internal static void InsertStrongwayClaim(DbConnection db, DbTransaction tx, string account, int spec, int period, ushort character, long at, long mail)
    {
        using var command = db.CreateCommand(); command.Transaction = tx;
        command.CommandText = "INSERT INTO account_strongway2019_event_claims(account,spec_id,period,character_id,claimed_at,mail_id) VALUES(@account,@id,@period,@character,@at,@mail)";
        DirectoryBind(command, "@account", DirectoryText(db, account)); DirectoryBind(command, "@id", spec); DirectoryBind(command, "@period", period);
        DirectoryBind(command, "@character", character); DirectoryBind(command, "@at", at); DirectoryBind(command, "@mail", mail);
        command.ExecuteNonQuery();
    }
}
