using System.Data.Common;
using System.Text;
using DfoServer.Game.Characters;
using DfoServer.GameWorld.Towns;
using Microsoft.Data.Sqlite;

namespace DfoServer.Persistence;

internal sealed partial class CharacterRepository
{
    // 只参与调用方的连接/事务；完整进度和初装仍由外层用例装载/提交。
    internal static Character[] ListDirectory(DbConnection db, DbTransaction transaction, string account)
    {
        using var command = db.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT * FROM characters WHERE account=@account ORDER BY slot";
        DirectoryBind(command, "@account", DirectoryText(db, account));
        using var reader = command.ExecuteReader();
        var rows = new List<Character>();
        while (reader.Read()) rows.Add(Read(reader));
        return rows.ToArray();
    }

    internal static bool DirectoryNameExists(DbConnection db, DbTransaction? transaction, string name)
    {
        using var command = db.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = db is SqliteConnection
            ? "SELECT count(*) FROM characters WHERE name=@name"
            : "SELECT count(*) FROM characters WHERE __r95_name_key=" + CharacterDirectorySchema.NameKey("@name");
        DirectoryBind(command, "@name", DirectoryText(db, name));
        return Convert.ToInt64(command.ExecuteScalar()) != 0;
    }

    internal static ushort InsertDirectory(DbConnection db, DbTransaction transaction, string account, int slot, NewCharacter character)
    {
        using var command = db.CreateCommand();
        command.Transaction = transaction;
        // MariaDB也使用实测的INSERT RETURNING，不改变同连接生成ID的归属。
        command.CommandText = """
            INSERT INTO characters(account,slot,name,town,area,x,y,direction,
              return_town,return_area,return_x,return_y,return_direction,job,grow_type,level,accepted_story_level,inventory_expansion,gold,experience,equipment_slot_flags)
            VALUES(@account,@slot,@name,@town,@area,@x,@y,@direction,
              @rtown,@rarea,@rx,@ry,@rdirection,@job,@grow,@level,@story,@expansion,@gold,@experience,@equipmentSlots) RETURNING id
            """;
        DirectoryBind(command, "@account", DirectoryText(db, account));
        DirectoryBind(command, "@name", DirectoryText(db, character.Name));
        DirectoryBind(command, "@slot", slot);
        DirectoryBind(command, "@job", character.Job);
        DirectoryBind(command, "@grow", character.GrowType);
        DirectoryBind(command, "@equipmentSlots", character.EquipmentSlotFlags);
        DirectoryBind(command, "@level", character.Level);
        DirectoryBind(command, "@story", character.AcceptedStoryLevel);
        DirectoryBind(command, "@experience", checked((long)character.InitialLearning.Experience));
        DirectoryBind(command, "@expansion", character.Inventory.Expansion);
        DirectoryBind(command, "@gold", character.Inventory.Gold);
        BindLocation("", character.Position);
        BindLocation("r", character.Return);
        return checked((ushort)Convert.ToInt64(command.ExecuteScalar()));

        void BindLocation(string prefix, Location? location)
        {
            DirectoryBind(command, "@" + prefix + "town", location?.Town);
            DirectoryBind(command, "@" + prefix + "area", location?.Area);
            DirectoryBind(command, "@" + prefix + "x", location?.X);
            DirectoryBind(command, "@" + prefix + "y", location?.Y);
            DirectoryBind(command, "@" + prefix + "direction", location?.Direction);
        }
    }

    static object DirectoryText(DbConnection db, string text) => db is SqliteConnection ? text : new UTF8Encoding(false, true).GetBytes(text);
    static string? DirectoryScalarText(object? value) => value is byte[] bytes
        ? new UTF8Encoding(false, true).GetString(bytes) : value as string;
    static string DirectoryName(DbDataReader reader, int ordinal) => reader.GetValue(ordinal) is byte[] bytes
        ? new UTF8Encoding(false, true).GetString(bytes) : reader.GetString(ordinal);
    static void DirectoryBind(DbCommand command, string name, object? value) => AccountDatabase.Bind(command, name, value ?? DBNull.Value);
}
