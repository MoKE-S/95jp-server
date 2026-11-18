using System.Data.Common;
using System.Text.Json;
using DfoServer.Game.Accounts;
using DfoServer.Game.BattlePass;
using DfoServer.Game.Characters;
using DfoServer.Game.Currency;
using Microsoft.Data.Sqlite;

namespace DfoServer.Persistence;

internal sealed partial class CharacterRepository : IBattlePassCertificateStore
{
    public BattlePassCertificateCommit CommitBattlePassCertificate(AccountOwners.Lease owner, Character expected,
        BattlePassCertificatePlan plan, DateTimeOffset now) => owner.Execute(() =>
    {
        plan.Before.Validate();
        var deluxeOffer = plan.DeluxeOffer;
        bool deluxe = deluxeOffer is not null;
        if (battlePassMissionPolicy is not { } policy || policy.SeasonKey != plan.Before.SeasonKey ||
            (!deluxe && plan.Before.PassType != 0) || (deluxe && plan.Before.PassType is not (0 or 1)) ||
            policy.Active(now).IsEmpty || now < plan.PlannedAt || plan.OrderId == Guid.Empty ||
            (deluxe ? !BattlePassDeluxePurchase.IsRequest(plan.Request, deluxeOffer) : !BattlePassCertificatePurchase.IsRequest(plan.Request)) ||
            plan.Inventory.Reason != "cash_shop_buy" ||
            plan.Inventory.CharacterPrecondition is null || plan.Receipt.Products is not
            [{ CommodityId: var commodity, ItemId: var item, Count: 1, CeraPrice: var cera,
                GoldPrice: 0, OtherPrice: 0, Section: "package", IsMileage: false }] ||
            (deluxe ? commodity != deluxeOffer!.CommodityId || item != BattlePassDeluxePurchase.Item || cera != deluxeOffer.CeraPrice ||
                policy.Catalog.MaximumLevel < BattlePassDeluxePurchase.TargetLevel :
                commodity != BattlePassCertificatePurchase.Commodity || item != BattlePassCertificatePurchase.Item || cera != BattlePassCertificatePurchase.Cera))
            throw new BattlePassCertificateChangedException();
        var before = plan.Inventory.Before; var after = plan.Inventory.After;
        int expectedCera = deluxe ? deluxeOffer!.CeraPrice : BattlePassCertificatePurchase.Cera;
        if (expectedCera <= 0) throw new BattlePassCertificateChangedException();
        int specialItem = deluxe ? BattlePassDeluxePurchase.Item : BattlePassCertificatePurchase.Item;
        if (CurrencyWallet.Get(before, CurrencyKind.Cera) - CurrencyWallet.Get(after, CurrencyKind.Cera) != expectedCera ||
            CurrencyWallet.Get(before, CurrencyKind.TokenCera) != CurrencyWallet.Get(after, CurrencyKind.TokenCera) ||
            CurrencyWallet.Get(before, CurrencyKind.HappyTokenCera) != CurrencyWallet.Get(after, CurrencyKind.HappyTokenCera) ||
            !before.Items.Where(row => row.Core.ItemId == specialItem).SequenceEqual(after.Items.Where(row => row.Core.ItemId == specialItem)) ||
            plan.Inventory.OverflowItems.Any(row => row.Core.ItemId == specialItem))
            throw new BattlePassCertificateChangedException();
        using var db = database.Open(); using var write = database.BeginWrite(db, "CharacterRepository.CommitBattlePassCertificate");
        using var tx = write.Transaction;

        var result = CommitBattlePassCertificateInTransaction(db, tx, out bool commit, owner, expected, plan, now);
        if (commit) tx.Commit();
        return result;
    });

    // 保留原入口的提交判据；拒绝/回放不会由外层盲目提交部分写入。
    internal BattlePassCertificateCommit CommitBattlePassCertificateInTransaction(System.Data.Common.DbConnection db, System.Data.Common.DbTransaction tx, out bool commit, AccountOwners.Lease owner, Character expected, BattlePassCertificatePlan plan, DateTimeOffset now)
    {
        commit = false;
        plan.Before.Validate();
        var deluxeOffer = plan.DeluxeOffer;
        bool deluxe = deluxeOffer is not null;
        if (battlePassMissionPolicy is not { } policy || policy.SeasonKey != plan.Before.SeasonKey ||
            (!deluxe && plan.Before.PassType != 0) || (deluxe && plan.Before.PassType is not (0 or 1)) ||
            policy.Active(now).IsEmpty || now < plan.PlannedAt || plan.OrderId == Guid.Empty ||
            (deluxe ? !BattlePassDeluxePurchase.IsRequest(plan.Request, deluxeOffer) : !BattlePassCertificatePurchase.IsRequest(plan.Request)) ||
            plan.Inventory.Reason != "cash_shop_buy" ||
            plan.Inventory.CharacterPrecondition is null || plan.Receipt.Products is not
            [{ CommodityId: var commodity, ItemId: var item, Count: 1, CeraPrice: var cera,
                GoldPrice: 0, OtherPrice: 0, Section: "package", IsMileage: false }] ||
            (deluxe ? commodity != deluxeOffer!.CommodityId || item != BattlePassDeluxePurchase.Item || cera != deluxeOffer.CeraPrice ||
                policy.Catalog.MaximumLevel < BattlePassDeluxePurchase.TargetLevel :
                commodity != BattlePassCertificatePurchase.Commodity || item != BattlePassCertificatePurchase.Item || cera != BattlePassCertificatePurchase.Cera))
            throw new BattlePassCertificateChangedException();
        var before = plan.Inventory.Before; var after = plan.Inventory.After;
        int expectedCera = deluxe ? deluxeOffer!.CeraPrice : BattlePassCertificatePurchase.Cera;
        if (expectedCera <= 0) throw new BattlePassCertificateChangedException();
        int specialItem = deluxe ? BattlePassDeluxePurchase.Item : BattlePassCertificatePurchase.Item;
        if (CurrencyWallet.Get(before, CurrencyKind.Cera) - CurrencyWallet.Get(after, CurrencyKind.Cera) != expectedCera ||
            CurrencyWallet.Get(before, CurrencyKind.TokenCera) != CurrencyWallet.Get(after, CurrencyKind.TokenCera) ||
            CurrencyWallet.Get(before, CurrencyKind.HappyTokenCera) != CurrencyWallet.Get(after, CurrencyKind.HappyTokenCera) ||
            !before.Items.Where(row => row.Core.ItemId == specialItem).SequenceEqual(after.Items.Where(row => row.Core.ItemId == specialItem)) ||
            plan.Inventory.OverflowItems.Any(row => row.Core.ItemId == specialItem))
            throw new BattlePassCertificateChangedException();
        // 等待原SQLite writer期间可能跨季结束；获取writer后重新采样同一服务端时钟。
        now = plan.Clock.GetUtcNow();
        if (now < plan.PlannedAt || ActiveBattlePassMissions(db, tx, policy, now).IsEmpty) throw new BattlePassCertificateChangedException();
        using var command = db.CreateCommand(); command.Transaction = tx;
        GuildBind(command, "@account", owner.Account); GuildBind(command, "@season", policy.SeasonKey);
        command.CommandText = "SELECT rules_json FROM battle_pass_season_rules WHERE season_key=@season";
        if (DirectoryScalarText(command.ExecuteScalar()) is not string rules || rules != policy.RulesJson) throw new BattlePassCertificateChangedException();
        var current = ReadBattlePassMissionState(db, tx, owner.Account, policy, now);
        if (!current.Active || current.Season.PassType != plan.Before.PassType ||
            (!deluxe && current.Season.PassType != 0) || (deluxe && current.Season.PassType is not (0 or 1)) ||
            current.Season.Revision != plan.Before.Revision ||
            current.Season.TotalExperience != plan.Before.TotalExperience || !current.Season.Claims.SetEquals(plan.Before.Claims))
            throw new BattlePassCertificateChangedException();
        long threshold = deluxe ? checked((long)policy.Catalog.TotalExperienceToReach(BattlePassDeluxePurchase.TargetLevel)) : 0;
        command.CommandText = "SELECT 1 FROM account_battle_pass_certificate_orders WHERE account=@account AND season_key=@season";
        bool ordinaryPurchased = command.ExecuteScalar() is not null;
        if (!deluxe && ordinaryPurchased) throw new BattlePassCertificateChangedException();
        command.CommandText = "SELECT 1 FROM account_battle_pass_deluxe_orders WHERE account=@account AND item_id=@item";
        GuildBind(command, "@item", BattlePassDeluxePurchase.Item);
        if (command.ExecuteScalar() is not null) throw new BattlePassCertificateChangedException();
        // 原库存唯一实现承担余额实读/版本/期限/event、UID、附赠/邮件与钱包审计；仅参与此同库事务。
        var character = CommitInventoryInTransaction(db, tx, owner, expected, plan.Inventory);
        // 通用库存同事务已记真实消费XP；资格仍核原快照，只合并本事务的新季版本。
        var paidState = ReadBattlePassMissionState(db, tx, owner.Account, policy, now);
        if (!paidState.Active || (!deluxe && paidState.Season.PassType != 0) ||
            (deluxe && paidState.Season.PassType is not (0 or 1)) ||
            !paidState.Season.Claims.SetEquals(current.Season.Claims)) throw new BattlePassCertificateChangedException();
        long next = checked(paidState.Season.Revision + 1);
        long resultingXp = deluxe ? Math.Max(paidState.Season.TotalExperience, threshold) : paidState.Season.TotalExperience;
        command.CommandText = deluxe
            ? "UPDATE account_battle_pass_seasons SET pass_type=1,total_experience=@experience,revision=@next WHERE account=@account AND season_key=@season AND pass_type IN (0,1) AND revision=@before"
            : "UPDATE account_battle_pass_seasons SET pass_type=1,revision=@next WHERE account=@account AND season_key=@season AND pass_type=0 AND revision=@before";
        GuildBind(command, "@next", next); GuildBind(command, "@before", paidState.Season.Revision);
        GuildBind(command, "@experience", resultingXp);
        if (command.ExecuteNonQuery() != 1) throw new BattlePassCertificateChangedException();
        command.CommandText = deluxe ? """
            INSERT INTO account_battle_pass_deluxe_orders
              (account,season_key,order_id,commodity_id,item_id,cera,recipient_character_id,
               before_season_revision,resulting_season_revision,before_total_experience,paid_total_experience,resulting_total_experience,business_snapshot,committed_at)
            VALUES(@account,@season,@order,@commodity,@item,@cera,@character,@original,@next,@before_xp,@paid_xp,@resulting_xp,@business,@at)
            """ : """
            INSERT INTO account_battle_pass_certificate_orders
              (account,season_key,order_id,commodity_id,item_id,cera,recipient_character_id,
               before_season_revision,resulting_season_revision,business_snapshot,committed_at)
            VALUES(@account,@season,@order,105659,490705043,4900,@character,@original,@next,@business,@at)
            """;
        GuildBind(command, "@original", current.Season.Revision);
        GuildBind(command, "@order", plan.OrderId.ToString("N")); GuildBind(command, "@character", character.Id);
        GuildBind(command, "@commodity", deluxe ? deluxeOffer!.CommodityId : BattlePassCertificatePurchase.Commodity);
        GuildBind(command, "@cera", expectedCera);
        GuildBind(command, "@before_xp", plan.Before.TotalExperience);
        GuildBind(command, "@paid_xp", paidState.Season.TotalExperience);
        GuildBind(command, "@resulting_xp", resultingXp);
        GuildBind(command, "@business", JsonSerializer.Serialize(new { plan.Request, plan.Receipt }));
        GuildBind(command, "@at", now.ToUnixTimeSeconds());
        command.ExecuteNonQuery();
        // type1使已有真实高级任务进度重新计算ready，不新写任务source/XP或领取事实。
        var committed = ReadBattlePassMissionState(db, tx, owner.Account, policy, now);
        commit = true;
        return new BattlePassCertificateCommit(character, committed, plan.OrderId);
    }
}
