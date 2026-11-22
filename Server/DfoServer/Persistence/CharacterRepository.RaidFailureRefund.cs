using System.Data.Common;
using DfoServer.Game.Mailbox;
using DfoServer.Game.Raids;
using Microsoft.Data.Sqlite;

namespace DfoServer.Persistence;

internal sealed partial class CharacterRepository : IRaidFailureRefundStore
{
    // 已有入场行证明真实扣费；既有系统邮件的稳定key和完整内容即为退款收据，不另造资产账本。
    public void CommitRaidFailureRefund(AntonRaidBattle.RaidFailureRefund candidate)
    {
        using var db = database.Open();
        using var write = database.BeginWrite(db, "CharacterRepository.CommitRaidFailureRefund");
        using var tx = write.Transaction;
        using var command = db.CreateCommand(); command.Transaction = tx;
        GuildBind(command, "@instance", candidate.Instance.ToString("N"));
        GuildBind(command, "@source", candidate.Source);
        GuildBind(command, "@type", (byte)candidate.Kind);
        IntegerParameter(command, "@id");
        TextParameter(command, "@account");
        IntegerParameter(command, "@admitted");
        TextParameter(command, "@key");
        foreach (var member in candidate.Members)
        {
            command.Parameters["@id"].Value = member.Character;
            command.Parameters["@account"].Value = member.Account;
            command.Parameters["@admitted"].Value = member.Admitted;
            string key = candidate.Kind.ToString().ToLowerInvariant() + "-refund:" + candidate.Instance.ToString("N") + ":" + member.Character;
            command.Parameters["@key"].Value = key;
            command.CommandText = """
                SELECT state FROM character_raid_runs WHERE character_id=@id AND account=@account
                  AND instance_id=@instance AND raid_type=@type AND source=@source AND admitted_at=@admitted
                  AND clear_week IS NULL
                  AND (raid_type<>2 OR phase0_event IS NULL)
                """;
            object? value = command.ExecuteScalar();
            if (value is null) continue;
            int state = Convert.ToInt32(value);
            if (state == 1)
            {
                // 新开战放弃的旧行不能补退；仅回放原邮件，或接续安徒恩已提交的阶段超时。
                const string phase0 = "json_extract(phase0_receipt,'$.Reason')";
                const string phase1 = "json_extract(phase1_receipt,'$.Reason')";
                string timeout = db is SqliteConnection
                    ? $"{phase0}='phase-timeout' OR {phase1}='phase-timeout'"
                    : $"BINARY JSON_UNQUOTE({phase0})='phase-timeout' OR BINARY JSON_UNQUOTE({phase1})='phase-timeout'";
                command.CommandText = $"""
                    SELECT EXISTS(SELECT 1 FROM mailbox_messages WHERE delivery_key=@key AND recipient_id=@id AND recipient_account=@account)
                      OR EXISTS(SELECT 1 FROM character_raid_runs WHERE character_id=@id AND account=@account
                        AND instance_id=@instance AND raid_type=0 AND source=@source AND admitted_at=@admitted
                        AND ({timeout}))
                    """;
                if (Convert.ToInt32(command.ExecuteScalar()) == 0) continue;
            }
            else if (state != 0) continue;
            if (member.Refund && FindMailRecipientById(db, tx, member.Character) is { } recipient && recipient.Account == member.Account)
            {
                string raid = candidate.Kind switch { RaidKind.Anton => "安徒恩", RaidKind.Luke => "卢克", RaidKind.Prey => "普雷", _ => "超时空漩涡" };
                var delivery = new MailboxDelivery(key, recipient,
                    "攻坚战指挥部", raid + "攻坚失败，返还本次入场门票。", 0, member.Items, candidate.At.ToUnixTimeSeconds());
                var result = DeliverMailInTransaction(db, tx, delivery);
                if (result.Error != MailboxError.None) throw new InvalidOperationException("攻坚退票邮件提交失败：" + result.Error);
            }
            command.CommandText = """
                UPDATE character_raid_runs SET state=1 WHERE character_id=@id AND account=@account
                  AND instance_id=@instance AND raid_type=@type AND source=@source AND admitted_at=@admitted
                  AND state=0 AND clear_week IS NULL AND (raid_type<>2 OR phase0_event IS NULL)
                """;
            command.ExecuteNonQuery();
        }
        tx.Commit();
    }
}
