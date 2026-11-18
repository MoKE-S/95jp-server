using System.Data.Common;
using System.Collections.Immutable;
using System.Text.Json;
using DfoServer.Game.Accounts;
using DfoServer.Game.Currency;
using DfoServer.Game.Inventory.Models;
using Microsoft.Data.Sqlite;

namespace DfoServer.Persistence;

internal sealed partial class CharacterRepository
{
    internal static AccountWallet ReadAccountWallet(DbConnection db, string account, DbTransaction? transaction = null)
    {
        using var command = db.CreateCommand();
        command.Transaction = transaction;
        DirectoryBind(command, "@account", DirectoryText(db, account));
        command.CommandText = "SELECT revision,rental_points,premium_contracts,seria_luck,character_slots,mileage,mileage_cash_earned,mileage_shop_purchases FROM account_wallets WHERE account=@account";
        long revision = 0;
        int rentalPoints = 0;
        int seriaLuck = 0;
        int mileage = 0;
        var mileageShop = MileageShopState.Empty;
        ushort characterSlots = 32;
        var contracts = ImmutableSortedDictionary.CreateBuilder<int, long>();
        using (var walletReader = command.ExecuteReader())
            if (walletReader.Read())
            {
                revision = walletReader.GetInt64(0);
                rentalPoints = walletReader.GetInt32(1);
                characterSlots = checked((ushort)walletReader.GetInt32(4));
                mileage = walletReader.GetInt32(5);
                mileageShop = new(walletReader.GetInt32(6), JsonSerializer.Deserialize<ImmutableSortedDictionary<int, int>>(DirectoryName(walletReader, 7))
                    ?? throw new InvalidDataException("积分商城限购状态为空"));
                if (!walletReader.IsDBNull(2))
                {
                    var persisted = JsonSerializer.Deserialize<Dictionary<int, long>>(DirectoryName(walletReader, 2));
                    if (persisted is not null)
                        foreach (var pair in persisted)
                            contracts.Add(pair.Key, pair.Value);
                }
                if (!walletReader.IsDBNull(3))
                    seriaLuck = walletReader.GetInt32(3);
            }
        command.CommandText = "SELECT currency_kind,balance FROM account_currency_balances WHERE account=@account ORDER BY currency_kind";
        var balances = ImmutableSortedDictionary.CreateBuilder<CurrencyKind, int>();
        using (var reader = command.ExecuteReader())
            while (reader.Read()) balances.Add((CurrencyKind)reader.GetInt32(0), reader.GetInt32(1));
        var wallet = new AccountWallet(revision, balances.ToImmutable(), rentalPoints, seriaLuck, contracts.ToImmutable()) { CharacterSlotCapacity = characterSlots, Mileage = mileage, MileageShop = mileageShop };
        wallet = wallet with { Materials = ReadAccountMaterials(db, account, transaction) };
        wallet.Validate();
        return wallet;
    }

    internal static InventorySnapshot WriteWallet(DbConnection db, DbTransaction transaction, AccountOwners.Lease owner,
        ushort characterId, InventoryPlan plan, InventorySnapshot after)
    {
        var before = plan.Before;
        string reason = plan.Reason;
        var changes = plan.ChangedCurrencies;
        bool characterCurrenciesChanged = before.ReviveCoins != after.ReviveCoins || before.WinPoints != after.WinPoints ||
            before.GoldCarryLimit != after.GoldCarryLimit || before.AuctionGoldLimit != after.AuctionGoldLimit;
        bool contractsChanged = !before.AccountWallet.PremiumContracts.SequenceEqual(after.AccountWallet.PremiumContracts);
        bool seriaLuckChanged = before.AccountWallet.SeriaLuck != after.AccountWallet.SeriaLuck;
        bool accountWalletChanged = before.AccountWallet.CharacterSlotCapacity != after.AccountWallet.CharacterSlotCapacity ||
            changes.Any(CurrencyWallet.IsAccount) || contractsChanged || seriaLuckChanged ||
            !before.AccountWallet.MileageShop.Same(after.AccountWallet.MileageShop) || plan.AccountMaterialsChanged;
        if (!characterCurrenciesChanged && !accountWalletChanged && changes.IsEmpty)
            return after;
        using var command = db.CreateCommand();
        command.Transaction = transaction;
        if (characterCurrenciesChanged)
        {
            command.CommandText = """
                UPDATE characters SET revive_coins=@coins,win_points=@wins,gold_carry_limit=@carry,auction_gold_limit=@auction WHERE id=@id AND account=@account;
                """;
            DirectoryBind(command, "@id", characterId);
            DirectoryBind(command, "@account", DirectoryText(db, owner.Account));
            DirectoryBind(command, "@coins", after.ReviveCoins);
            DirectoryBind(command, "@wins", after.WinPoints);
            DirectoryBind(command, "@carry", after.GoldCarryLimit);
            DirectoryBind(command, "@auction", after.AuctionGoldLimit);
            if (command.ExecuteNonQuery() != 1) throw new InvalidOperationException("钱包角色所有权变化");
        }
        if (accountWalletChanged)
        {
            command.Parameters.Clear();
            DirectoryBind(command, "@account", DirectoryText(db, owner.Account));
            DirectoryBind(command, "@revision", before.AccountWallet.Revision);
            command.CommandText = db is SqliteConnection
                ? "INSERT INTO account_wallets(account) VALUES(@account) ON CONFLICT(account) DO NOTHING"
                : "INSERT INTO account_wallets(account) VALUES(@account) ON DUPLICATE KEY UPDATE account=VALUES(account)";
            command.ExecuteNonQuery();
            DirectoryBind(command, "@rental", after.AccountWallet.RentalPoints);
            DirectoryBind(command, "@mileage", after.AccountWallet.Mileage);
            DirectoryBind(command, "@cashMileage", after.AccountWallet.MileageShop.CashEarned);
            DirectoryBind(command, "@mileagePurchases", JsonSerializer.Serialize(after.AccountWallet.MileageShop.Purchases));
            DirectoryBind(command, "@slots", after.AccountWallet.CharacterSlotCapacity);
            DirectoryBind(command, "@contracts", JsonSerializer.Serialize(after.AccountWallet.PremiumContracts));
            DirectoryBind(command, "@luck", after.AccountWallet.SeriaLuck);
            command.CommandText = "UPDATE account_wallets SET revision=revision+1,rental_points=@rental,mileage=@mileage,mileage_cash_earned=@cashMileage,mileage_shop_purchases=@mileagePurchases,character_slots=@slots,premium_contracts=@contracts,seria_luck=@luck WHERE account=@account AND revision=@revision";
            if (command.ExecuteNonQuery() != 1) throw new InvalidOperationException("账号钱包版本变化");
            // 仅元数据/材料变化时保留余额行，避免无效DELETE与逐项回写。
            if (!before.AccountWallet.Balances.SequenceEqual(after.AccountWallet.Balances))
            {
                command.CommandText = "DELETE FROM account_currency_balances WHERE account=@account";
                command.ExecuteNonQuery();
                DirectoryBind(command, "@kind", 0);
                DirectoryBind(command, "@balance", 0);
                command.CommandText = "INSERT INTO account_currency_balances(account,currency_kind,balance) VALUES(@account,@kind,@balance)";
                foreach (var pair in after.AccountWallet.Balances)
                {
                    command.Parameters["@kind"].Value = (int)pair.Key;
                    command.Parameters["@balance"].Value = pair.Value;
                    command.ExecuteNonQuery();
                }
            }
            after = after with { AccountWallet = after.AccountWallet with { Revision = checked(before.AccountWallet.Revision + 1) } };
        }
        WriteAccountMaterials(db, transaction, owner, characterId, plan);
        foreach (var kind in changes)
        {
            command.Parameters.Clear();
            DirectoryBind(command, "@account", DirectoryText(db, owner.Account));
            DirectoryBind(command, "@id", characterId);
            DirectoryBind(command, "@generation", owner.Generation);
            DirectoryBind(command, "@action", reason);
            DirectoryBind(command, "@kind", (int)kind);
            DirectoryBind(command, "@scope", CurrencyWallet.IsAccount(kind) ? 1 : 0);
            DirectoryBind(command, "@before", CurrencyWallet.Get(before, kind));
            DirectoryBind(command, "@after", CurrencyWallet.Get(after, kind));
            command.CommandText = """
                INSERT INTO currency_audit_log(account,character_id,generation,action_name,currency_kind,account_scope,balance_before,balance_after)
                VALUES(@account,@id,@generation,@action,@kind,@scope,@before,@after);
                """;
            command.ExecuteNonQuery();
        }
        return after;
    }

    internal static ImmutableSortedDictionary<int, AccountMaterialBalance> ReadAccountMaterials(DbConnection db, string account, DbTransaction? tx)
    {
        using var command = db.CreateCommand();
        command.Transaction = tx;
        command.CommandText = "SELECT item_id,balance,raid_week,raid_earned,character_earned FROM account_material_balances WHERE account=@account ORDER BY item_id";
        DirectoryBind(command, "@account", DirectoryText(db, account));
        using var reader = command.ExecuteReader();
        var values = ImmutableSortedDictionary.CreateBuilder<int, AccountMaterialBalance>();
        while (reader.Read())
        {
            var characters = JsonSerializer.Deserialize<ImmutableSortedDictionary<ushort, int>>(DirectoryName(reader, 4))
                ?? throw new InvalidDataException("账号材料角色额度为空");
            var value = new AccountMaterialBalance(reader.GetInt32(1), reader.GetInt32(2), reader.GetInt32(3), characters);
            value.Validate();
            values.Add(reader.GetInt32(0), value);
        }
        return values.ToImmutable();
    }

    internal static void WriteAccountMaterials(DbConnection db, DbTransaction tx, AccountOwners.Lease owner, ushort characterId, InventoryPlan plan)
    {
        if (!plan.AccountMaterialsChanged) return;
        using var command = db.CreateCommand();
        command.Transaction = tx;
        foreach (int itemId in plan.Before.AccountWallet.Materials.Keys.Union(plan.After.AccountWallet.Materials.Keys))
        {
            var before = plan.Before.AccountWallet.Material(itemId);
            var after = plan.After.AccountWallet.Material(itemId);
            if (before.Same(after)) continue;
            after.Validate();
            command.Parameters.Clear();
            DirectoryBind(command, "@account", DirectoryText(db, owner.Account));
            DirectoryBind(command, "@item", itemId);
            if (!plan.After.AccountWallet.Materials.ContainsKey(itemId))
            {
                command.CommandText = "DELETE FROM account_material_balances WHERE account=@account AND item_id=@item";
                command.ExecuteNonQuery();
            }
            else
            {
                DirectoryBind(command, "@balance", after.Balance);
                DirectoryBind(command, "@week", after.RaidWeek);
                DirectoryBind(command, "@earned", after.RaidEarned);
                DirectoryBind(command, "@characters", JsonSerializer.Serialize(after.CharacterEarned));
                command.CommandText = db is SqliteConnection ? """
                    INSERT INTO account_material_balances(account,item_id,balance,raid_week,raid_earned,character_earned)
                    VALUES(@account,@item,@balance,@week,@earned,@characters)
                    ON CONFLICT(account,item_id) DO UPDATE SET balance=excluded.balance,raid_week=excluded.raid_week,
                      raid_earned=excluded.raid_earned,character_earned=excluded.character_earned
                    """ : """
                    INSERT INTO account_material_balances(account,item_id,balance,raid_week,raid_earned,character_earned)
                    VALUES(@account,@item,@balance,@week,@earned,@characters)
                    ON DUPLICATE KEY UPDATE balance=VALUES(balance),raid_week=VALUES(raid_week),
                      raid_earned=VALUES(raid_earned),character_earned=VALUES(character_earned)
                    """;
                command.ExecuteNonQuery();
            }
            command.Parameters.Clear();
            DirectoryBind(command, "@account", DirectoryText(db, owner.Account));
            DirectoryBind(command, "@item", itemId);
            DirectoryBind(command, "@id", characterId);
            DirectoryBind(command, "@generation", owner.Generation);
            DirectoryBind(command, "@action", plan.Reason);
            DirectoryBind(command, "@before", JsonSerializer.Serialize(before));
            DirectoryBind(command, "@after", JsonSerializer.Serialize(after));
            command.CommandText = """
                INSERT INTO account_material_audit(account,character_id,generation,action_name,item_id,before_state,after_state)
                VALUES(@account,@id,@generation,@action,@item,@before,@after)
                """;
            command.ExecuteNonQuery();
        }
    }
}
