using System.Data.Common;
using DfoServer.Game.PrivilegeServices;
using DfoServer.Game.Accounts;
using System.Collections.Immutable;
using Microsoft.Data.Sqlite;

namespace DfoServer.Persistence;

internal sealed partial class CharacterRepository : IPrivilegeServiceRoster
{
    public ImmutableArray<PrivilegeServiceRosterEntry> ReadPrivilegeServiceRoster(AccountOwners.Lease owner) => owner.Execute(() =>
    {
        using var db = database.Open();
        using var command = db.CreateCommand();
        command.CommandText = """
            SELECT c.slot,COALESCE(p.expires_at,0) FROM characters c
            LEFT JOIN character_privilege_service p ON p.character_id=c.id
            WHERE c.account=$account ORDER BY c.slot;
            """;
        command.Parameters.AddWithValue("$account", owner.Account);
        var result = ImmutableArray.CreateBuilder<PrivilegeServiceRosterEntry>();
        using var reader = command.ExecuteReader();
        while (reader.Read()) result.Add(new(checked((ushort)reader.GetInt32(0)), reader.GetInt64(1)));
        return result.ToImmutable();
    });

    static PrivilegeServiceState ReadPrivilegeService(DbConnection db, DbTransaction? transaction, ushort id, string account)
    {
        using var command = db.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT p.started_at,p.expires_at,p.purchase_season,p.reward_season,p.last_login_day,
                   p.login_days,p.daily_claim_day,p.claimed_milestones
            FROM character_privilege_service p JOIN characters c ON c.id=p.character_id
            WHERE c.id=@id AND c.account=@account;
            """;
        DirectoryBind(command, "@id", id);
        DirectoryBind(command, "@account", DirectoryText(db, account));
        using var reader = command.ExecuteReader();
        if (!reader.Read()) return PrivilegeServiceState.Empty;
        var state = new PrivilegeServiceState(reader.GetInt64(0), reader.GetInt64(1), reader.GetInt32(2), reader.GetInt32(3),
            reader.GetInt32(4), reader.GetInt32(5), reader.GetInt32(6), checked((uint)reader.GetInt64(7)));
        state.Validate();
        return state;
    }

    static void WritePrivilegeService(DbConnection db, DbTransaction transaction, string account, ushort id,
        PrivilegeServiceState state)
    {
        state.Validate();
        using var command = db.CreateCommand();
        command.Transaction = transaction;
        DirectoryBind(command, "@id", id);
        DirectoryBind(command, "@account", DirectoryText(db, account));
        if (state == PrivilegeServiceState.Empty)
        {
            command.CommandText = """
                DELETE FROM character_privilege_service WHERE character_id=@id
                AND EXISTS(SELECT 1 FROM characters WHERE id=@id AND account=@account);
                """;
            command.ExecuteNonQuery();
            return;
        }
        command.CommandText = (db is SqliteConnection ? """
            INSERT INTO character_privilege_service(character_id,started_at,expires_at,purchase_season,reward_season,
                last_login_day,login_days,daily_claim_day,claimed_milestones)
            SELECT id,@started,@expires,@purchaseSeason,@rewardSeason,@day,@days,@claimed,@milestones
            FROM characters WHERE id=@id AND account=@account
            ON CONFLICT(character_id) DO UPDATE SET started_at=excluded.started_at,expires_at=excluded.expires_at,
                purchase_season=excluded.purchase_season,reward_season=excluded.reward_season,
                last_login_day=excluded.last_login_day,login_days=excluded.login_days,
                daily_claim_day=excluded.daily_claim_day,claimed_milestones=excluded.claimed_milestones;
            """ : "INSERT INTO character_privilege_service(character_id,started_at,expires_at,purchase_season,reward_season, last_login_day,login_days,daily_claim_day,claimed_milestones) SELECT id,@started,@expires,@purchaseSeason,@rewardSeason,@day,@days,@claimed,@milestones FROM characters WHERE id=@id AND account=@account ON DUPLICATE KEY UPDATE started_at=VALUES(started_at),expires_at=VALUES(expires_at), purchase_season=VALUES(purchase_season),reward_season=VALUES(reward_season), last_login_day=VALUES(last_login_day),login_days=VALUES(login_days), daily_claim_day=VALUES(daily_claim_day),claimed_milestones=VALUES(claimed_milestones)");
        DirectoryBind(command, "@started", state.StartedAt);
        DirectoryBind(command, "@expires", state.ExpiresAt);
        DirectoryBind(command, "@purchaseSeason", state.PurchaseSeason);
        DirectoryBind(command, "@rewardSeason", state.RewardSeason);
        DirectoryBind(command, "@day", state.LastLoginDay);
        DirectoryBind(command, "@days", state.LoginDays);
        DirectoryBind(command, "@claimed", state.DailyClaimDay);
        DirectoryBind(command, "@milestones", (long)state.ClaimedMilestones);
        if (!SingleUpsert(db, command.ExecuteNonQuery())) throw new InvalidOperationException("礼遇特权角色归属已变化");
    }
}
