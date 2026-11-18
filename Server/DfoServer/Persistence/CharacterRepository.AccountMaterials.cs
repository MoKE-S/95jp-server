using System.Data.Common;
using System.Collections.Immutable;
using System.Text.Json;
using DfoServer.Game.Accounts;
using DfoServer.Game.Currency;
using DfoServer.Game.Inventory.Models;
using Microsoft.Data.Sqlite;
using DfoServer.Game.Characters;
using DfoServer.Game.Inventory.Services;
using DfoServer.Game.Raids;
using DfoServer.GameWorld.Items;

namespace DfoServer.Persistence;

internal sealed partial class CharacterRepository : IAccountMaterialStore
{
    public Character ReconcileAccountMaterials(AccountOwners.Lease owner, Character expected, InventoryPlan legacy,
        IReadOnlyDictionary<int, AccountMaterialDefinition> limits, DateTimeOffset now) => owner.Execute(() =>
    {
        if (legacy.Reason != "account_material_legacy" || legacy.Before != expected.Inventory)
            throw new InvalidDataException("账号材料存量迁移身份不匹配");
        int week = AccountMaterialService.RaidWeek(now);
        var pending = limits.Where(pair => legacy.After.AccountWallet.Material(pair.Key).RaidWeek != week)
            .Select(pair => pair.Key).ToHashSet();
        if (!legacy.Changed && pending.Count == 0) return expected;
        using var db = database.Open();
        using var write = database.BeginWrite(db, "CharacterRepository.ReconcileAccountMaterials");
        using var tx = write.Transaction;
        var wallet = legacy.After.AccountWallet;
        var earned = pending.ToDictionary(id => id, _ => ImmutableSortedDictionary<ushort, int>.Empty);
        using (var command = db.CreateCommand())
        {
            command.Transaction = tx;
            command.CommandText = "SELECT character_id,plan_json FROM character_raid_reward_receipts WHERE account=@account AND created_at>=@start AND created_at<@end";
            GuildBind(command, "@account", owner.Account);
            GuildBind(command, "@start", AccountMaterialService.WeekStart(week).ToUnixTimeSeconds());
            GuildBind(command, "@end", AccountMaterialService.WeekStart(week).AddDays(7).ToUnixTimeSeconds());
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                ushort character = checked((ushort)reader.GetInt32(0));
                var receipt = JsonSerializer.Deserialize<PreparedRaidReward>(DirectoryName(reader, 1))
                    ?? throw new InvalidDataException("历史攻坚材料奖励为空");
                if (receipt.Grants.IsDefault || receipt.Character != character)
                    throw new InvalidDataException("历史攻坚材料奖励身份无效");
                foreach (var grant in receipt.Grants.Where(row => pending.Contains(row.ItemId)))
                {
                    if (grant.Count <= 0) throw new InvalidDataException("历史攻坚材料数量无效");
                    var rows = earned[grant.ItemId];
                    earned[grant.ItemId] = rows.SetItem(character, checked(rows.GetValueOrDefault(character) + grant.Count));
                }
            }
        }
        foreach (int itemId in pending)
        {
            var rows = earned[itemId];
            var current = wallet.Material(itemId);
            wallet = wallet.SetMaterial(itemId, current with { RaidWeek = week, RaidEarned = checked((int)rows.Sum(row => (long)row.Value)), Characters = rows });
        }
        var plan = legacy.WithAfter(legacy.After with { AccountWallet = wallet });
        var result = CommitInventoryInTransaction(db, tx, owner, expected, plan);
        tx.Commit();
        return result;
    });


}
