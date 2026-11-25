using System.Data.Common;
using DfoServer.Game.Accounts;
using DfoServer.Game.Dungeons;
using DfoServer.Game.Characters;
using DfoServer.Game.Inventory.Models;
using Microsoft.Data.Sqlite;

namespace DfoServer.Persistence;

internal sealed partial class CharacterRepository
{
    public CardMembership LoadCardMembership(AccountOwners.Lease owner,ushort characterId,DateTimeOffset now) => owner.Execute(() =>
    {
        using var db = database.Open();
        using var tx = AccountDatabase.ReadSnapshot(db);

        var participantResult = LoadCardMembershipInTransaction(db, tx, owner, characterId, now);
        tx.Commit();
        return participantResult;
    });

    // 原owner/预检/提交判据保留，数据参与者借用调用方连接与事务。
    internal CardMembership LoadCardMembershipInTransaction(System.Data.Common.DbConnection db, System.Data.Common.DbTransaction tx, AccountOwners.Lease owner, ushort characterId, DateTimeOffset now)
    {
        VerifyCardCharacter(db,tx,owner.Account,characterId);
        var result = ReadCardMembership(db,tx,owner.Account,characterId,now);
        _ = 0;
        return result;
    }

    public CardMembership SetCardMembership(AccountOwners.Lease owner,string name,CardMembershipKind kind,long expires) => owner.Execute(() =>
    {
        if (expires < 0 || !Enum.IsDefined(kind)) throw new InvalidDataException("会员类型或到期时间无效");
        using var db = database.Open();
        using var write = database.BeginWrite(db, "CharacterRepository.SetCardMembership", deferred: true);
        using var tx = write.Transaction;

        var participantResult = SetCardMembershipInTransaction(db, tx, out bool commit, owner, name, kind, expires);
        if (commit) tx.Commit();
        return participantResult;
    });

    // 原owner/预检/提交判据保留，数据参与者借用调用方连接与事务。
    internal CardMembership SetCardMembershipInTransaction(System.Data.Common.DbConnection db, System.Data.Common.DbTransaction tx, out bool commit, AccountOwners.Lease owner, string name, CardMembershipKind kind, long expires)
    {
        commit = false;
        if (expires < 0 || !Enum.IsDefined(kind)) throw new InvalidDataException("会员类型或到期时间无效");
        var current = Require(db, tx, owner.Account, name);
        int type = kind == CardMembershipKind.BlackDiamond ? CardMembership.BlackDiamondType : CardMembership.DevilContractType;
        var before = current.Inventory;
        var wallet = before.AccountWallet.SetContractExpiry(type, expires);
        // GM绝对设置须合并同一黄金牌的58/580来源，保留其他七项魔王契约期限。
        if (kind == CardMembershipKind.GoldCard)
            wallet = wallet with { Contracts = wallet.PremiumContracts.Remove(580) };
        var after = before with { AccountWallet = wallet };
        bool blackDiamond = kind == CardMembershipKind.BlackDiamond && expires > DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        if (blackDiamond)
            after = after with { StaminaUntil = 0 };
        var plan = new InventoryPlan(before, after, "gm_premium_contract");
        var committed = CommitInventoryInTransaction(db, tx, owner, current, plan);
        if (blackDiamond)
            GrantAccountBlackDiamondFatigue(db, tx, owner.Account, committed.Revision != current.Revision ? current.Id : null);
        var result = ReadCardMembership(db,tx,owner.Account,current.Id,DateTimeOffset.UtcNow);
        commit = true;
        return result;
    }

    static CardMembership ReadCardMembership(DbConnection db,DbTransaction tx,string account,ushort id,DateTimeOffset now)
    {
        using var query = db.CreateCommand();
        query.Transaction = tx;
        GuildBind(query, "@account",account);
        var wallet = ReadAccountWallet(db, account, tx);
        int day = CardMembership.ServiceDay(now);
        GuildBind(query, "@id",id);
        GuildBind(query, "@day",day);
        query.CommandText = "SELECT used FROM character_gold_card_uses WHERE character_id=@id AND account=@account AND service_day=@day";
        int used = query.ExecuteScalar() is long value ? checked((int)value) : 0;
        query.CommandText = "SELECT devil_usage FROM characters WHERE id=@id AND account=@account";
        var devilUses = System.Text.Json.JsonSerializer.Deserialize<Game.Inventory.Models.DevilServiceUsage[]>((DirectoryScalarText(query.ExecuteScalar()) ?? throw new InvalidDataException("Required stored text missing")));
        return new(wallet.ContractExpiry(CardMembership.BlackDiamondType), Game.Inventory.Services.DevilContractPolicy.Expiry(wallet, 0),
            wallet.Revision,day,used)
        {
            DevilServiceExpiries = System.Collections.Immutable.ImmutableArray.CreateRange(
                Enumerable.Range(0, 8).Select(slot => Game.Inventory.Services.DevilContractPolicy.Expiry(wallet, slot))),
            DevilServiceUsed = System.Collections.Immutable.ImmutableArray.CreateRange(Enumerable.Range(0, 8)
                .Select(slot => slot == 0 ? checked((byte)used) : Game.Inventory.Services.DevilContractPolicy.ClientUsed(
                    devilUses!.SingleOrDefault(row => row.Slot == slot && row.Day == day))))
        };
    }

    static void GrantAccountBlackDiamondFatigue(DbConnection db, DbTransaction tx, string account, ushort? committedCharacter = null)
    {
        using var query = db.CreateCommand();
        query.Transaction = tx;
        GuildBind(query, "@account", account);
        GuildBind(query, "@base", CharacterFatigueState.OrdinaryMaximum);
        GuildBind(query, "@bonus", CharacterFatigueState.BlackDiamondBonus);
        GuildBind(query, "@committed", (object?)committedCharacter ?? DBNull.Value);
        query.CommandText = """
            SELECT EXISTS(SELECT 1 FROM characters WHERE account=@account AND
              (stamina_until>0 OR id IN (SELECT character_id FROM character_fatigue WHERE account=@account AND maximum=@base)))
            """;
        if (Convert.ToInt32(query.ExecuteScalar()) == 0) return;
        query.CommandText = """
            UPDATE characters SET revision=revision+1,stamina_until=0
              WHERE account=@account AND (@committed IS NULL OR id<>@committed) AND
                (stamina_until>0 OR id IN (SELECT character_id FROM character_fatigue WHERE account=@account AND maximum=@base));
            UPDATE character_fatigue SET maximum=maximum+@bonus,remaining=remaining+@bonus
              WHERE account=@account AND maximum=@base;
            """;
        query.ExecuteNonQuery();
    }

    static void VerifyCardCharacter(DbConnection db,DbTransaction tx,string account,ushort id)
    {
        using var query = db.CreateCommand();
        query.Transaction = tx;
        GuildBind(query, "@account",account);
        GuildBind(query, "@id",id);
        query.CommandText = "SELECT count(*) FROM characters WHERE account=@account AND id=@id";
        if (Convert.ToInt64(query.ExecuteScalar()) != 1) throw new InvalidDataException("翻牌会员角色与账号不匹配");
    }
}
