using Microsoft.Data.Sqlite;
using System.Data.Common;
using System.Text.Json;
using DfoServer.Game.Accounts;
using DfoServer.Game.Adventure;
using DfoServer.GameWorld.Adventure;

namespace DfoServer.Persistence;

internal sealed partial class CharacterRepository
{
    public AdventureSnapshot CommitAdventureExpedition(AccountOwners.Lease owner, AdventureExpeditionPlan plan,
        AdventureCatalog catalog, DateTimeOffset now) => owner.Execute(() =>
    {
        plan.After.Validate(catalog);
        var allowed = plan.Action switch
        {
            "expedition_start" or "expedition_cancel" => plan.Before.State with { Expeditions = plan.After.Expeditions },
            "expedition_claim" => plan.Before.State with { Expeditions = plan.After.Expeditions, Points = plan.After.Points },
            _ => throw new InvalidDataException("未定义的远征操作")
        };
        if (JsonSerializer.Serialize(allowed) != JsonSerializer.Serialize(plan.After)) throw new InvalidDataException("远征修改了未参与的账号状态");
        using var db = database.Open(); using var write = database.BeginWrite(db, "CharacterRepository.CommitAdventureExpedition", deferred: true);
        using var tx = write.Transaction;

        var result = CommitAdventureExpeditionInTransaction(db, tx, out bool commit, owner, plan, catalog, now);
        if (commit) tx.Commit();
        return result;
    });

    // 保留原入口的提交判据；拒绝/回放不会由外层盲目提交部分写入。
    internal AdventureSnapshot CommitAdventureExpeditionInTransaction(DbConnection db, DbTransaction tx, out bool commit, AccountOwners.Lease owner, AdventureExpeditionPlan plan, AdventureCatalog catalog, DateTimeOffset now)
    {
        commit = false;
        plan.After.Validate(catalog);
        var allowed = plan.Action switch
        {
            "expedition_start" or "expedition_cancel" => plan.Before.State with { Expeditions = plan.After.Expeditions },
            "expedition_claim" => plan.Before.State with { Expeditions = plan.After.Expeditions, Points = plan.After.Points },
            _ => throw new InvalidDataException("未定义的远征操作")
        };
        if (JsonSerializer.Serialize(allowed) != JsonSerializer.Serialize(plan.After)) throw new InvalidDataException("远征修改了未参与的账号状态");
        var current = ReadAdventure(db, tx, owner.Account, catalog, now);
        if (!current.Members.Any(member => member.Id == plan.ActorId) || !current.Members.SequenceEqual(plan.Before.Members) ||
            JsonSerializer.Serialize(current.State) != JsonSerializer.Serialize(plan.Before.State))
            throw new InvalidOperationException("远征或账号角色在规划后已变化");
        WriteAdventureBalances(db, tx, owner.Account, current.State, plan.After, catalog);
        using var command = db.CreateCommand(); command.Transaction = tx;
        GuildBind(command, "@account", owner.Account);
        command.CommandText = "DELETE FROM account_adventure_expeditions WHERE account=@account";
        command.ExecuteNonQuery();
        foreach (var run in plan.After.Expeditions)
        {
            if (run.Members.Any(id => !current.Members.Any(member => member.Id == id))) throw new InvalidDataException("远征成员不属于本账号");
            GuildBind(command, "@area", run.Area); GuildBind(command, "@id", run.Id.ToString("N"));
            GuildBind(command, "@start", run.Started); GuildBind(command, "@end", run.Ends);
            GuildBind(command, "@reward", run.Reward); GuildBind(command, "@extra", run.ExtraReward);
            GuildBind(command, "@attributes", JsonSerializer.Serialize(run.Attributes));
            command.CommandText = (db is SqliteConnection ? "INSERT INTO account_adventure_expeditions VALUES(@account,@area,@id,@start,@end,@reward,@extra,@attributes)" : "INSERT INTO account_adventure_expeditions(account,area,run_id,started,ends,reward,extra_reward,attributes) VALUES(@account,@area,@id,@start,@end,@reward,@extra,@attributes)");
            command.ExecuteNonQuery();
            foreach (string key in new[] { "@id", "@start", "@end", "@reward", "@extra", "@attributes" }) command.Parameters.RemoveAt(key);
            GuildBind(command, "@ordinal", 0); GuildBind(command, "@member", 0); GuildBind(command, "@snapshot", "");
            for (int index = 0; index < run.Members.Length; index++)
            {
                command.Parameters["@ordinal"].Value = index; command.Parameters["@member"].Value = run.Members[index];
                command.Parameters["@snapshot"].Value = JsonSerializer.Serialize(run.FrozenMembers[index]);
                command.CommandText = (db is SqliteConnection ? "INSERT INTO account_adventure_expedition_members VALUES(@account,@area,@ordinal,@member,@snapshot)" : "INSERT INTO account_adventure_expedition_members(account,area,ordinal,character_id,member_snapshot) VALUES(@account,@area,@ordinal,@member,@snapshot)");
                command.ExecuteNonQuery();
            }
            foreach (string key in new[] { "@area", "@ordinal", "@member", "@snapshot" }) command.Parameters.RemoveAt(key);
        }
        var changed = plan.Action == "expedition_start" ? plan.After.Expeditions.Single(run => !current.State.Expeditions.Any(old => old.Id == run.Id)) :
            current.State.Expeditions.Single(run => !plan.After.Expeditions.Any(after => after.Id == run.Id));
        command.Parameters.Clear();
        command.CommandText = (db is SqliteConnection ? "INSERT INTO account_adventure_receipts VALUES(@account,@event,@character,@action,@amount,@before,@revision)" : "INSERT INTO account_adventure_receipts(account,event_id,character_id,action,amount,before_revision,revision) VALUES(@account,@event,@character,@action,@amount,@before,@revision)");
        GuildBind(command, "@account", owner.Account); GuildBind(command, "@event", changed.Id.ToString("N") + ":" + plan.Action);
        GuildBind(command, "@character", plan.ActorId); GuildBind(command, "@action", plan.Action);
        GuildBind(command, "@amount", plan.Action == "expedition_claim" ? changed.Reward : 0);
        GuildBind(command, "@before", current.State.Revision); GuildBind(command, "@revision", current.State.Revision + 1);
        command.ExecuteNonQuery();
        if (plan.Action == "expedition_start")
            ApplyBattlePassExpeditionStart(db, tx, owner.Account, changed.Id, changed.Started);
        else if (plan.Action == "expedition_claim")
            ApplyBattlePassGloryCrystalAcquisition(db, tx, owner.Account, plan, changed, catalog, now);
        var committed = ReadAdventure(db, tx, owner.Account, catalog, now);
        commit = true; return committed;
    }
}
