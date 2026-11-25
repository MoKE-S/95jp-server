// 定级：一级（请求号、邮件及回执同事务）。唯一键保护并发，回放只读原提交，不重抽随机奖励。
using System.Collections.Immutable;
using System.Data.Common;
using System.Text.Json;
using DfoServer.Game.Mailbox;
using Microsoft.Data.Sqlite;

namespace DfoServer.Persistence;
internal sealed partial class CharacterRepository : IMailRewardStore
{
    public MailRewardReceipt? ReadMailReward(string source, string requestId)
    {
        using var db = database.Open();
        return ReadMailRewardInTransaction(db, null, source, requestId);
    }
    internal static MailRewardReceipt? ReadMailRewardInTransaction(DbConnection db, DbTransaction? tx, string source, string requestId)
    {
        using var query = ManagementCommand(db, tx,
            "SELECT receipt_json FROM __r95_mail_rewards WHERE source=@source AND request_id=@request",
            ("@source", source), ("@request", requestId));
        object? value = query.ExecuteScalar();
        return value is null or DBNull ? null : JsonSerializer.Deserialize<MailRewardReceipt>((string)value)
            ?? throw new InvalidDataException("发奖回执缺失");
    }
    public MailRewardReceipt CommitMailReward(MailRewardRequest request, ImmutableArray<MailboxDelivery> plan)
    {
        using var db = database.Open();
        using var write = database.BeginWrite(db, "CharacterRepository.CommitMailReward");
        using var tx = write.Transaction;
        var receipt = CommitMailRewardInTransaction(db, tx, request, plan);
        tx.Commit();
        return receipt;
    }
    // CDK核销调用方先取得自己的资格行，再参加同一连接/事务；本入口不建连接、不Commit、不发布通知。
    internal static MailRewardReceipt CommitMailRewardInTransaction(DbConnection db, DbTransaction tx,
        MailRewardRequest input, ImmutableArray<MailboxDelivery> plan)
    {
        var request = input.Normalize();
        using var reserve = ManagementCommand(db, tx, db is SqliteConnection ?
            "INSERT INTO __r95_mail_rewards(source,request_id,request_digest,account,character_id) VALUES(@source,@request,@digest,@account,@id) ON CONFLICT(source,request_id) DO NOTHING" :
            "INSERT INTO __r95_mail_rewards(source,request_id,request_digest,account,character_id) VALUES(@source,@request,@digest,@account,@id) ON DUPLICATE KEY UPDATE request_id=VALUES(request_id)",
            ("@source", request.Source), ("@request", request.RequestId), ("@digest", request.Digest),
            ("@account", DirectoryText(db, request.Account)), ("@id", request.CharacterId));
        reserve.ExecuteNonQuery();
        // Maria INSERT唯一键等待首个事务结束；随后读当前已提交回执，而不是事务开始前快照。
        using var claim = ManagementCommand(db, tx,
            "SELECT request_digest,account,character_id,receipt_json FROM __r95_mail_rewards WHERE source=@source AND request_id=@request" +
            (db is SqliteConnection ? "" : " FOR UPDATE"), ("@source", request.Source), ("@request", request.RequestId));
        using (var row = claim.ExecuteReader())
        {
            if (!row.Read() || row.GetString(0) != request.Digest || DirectoryName(row, 1) != request.Account || row.GetInt32(2) != request.CharacterId)
                throw new MailRewardConflict("同一请求号的目标或奖励已变化；本次未发放");
            if (!row.IsDBNull(3))
                return MailRewardService.Match(request, JsonSerializer.Deserialize<MailRewardReceipt>(row.GetString(3))
                    ?? throw new InvalidDataException("发奖回执无效")) with { Replayed = true };
        }
        if (plan.IsDefaultOrEmpty || plan.Length > 2) throw new InvalidDataException("发奖计划不完整");
        var ids = ImmutableArray.CreateBuilder<uint>();
        for (int part = 0; part < plan.Length; part++)
        {
            var delivery = plan[part];
            if (delivery.Key != request.DeliveryKey(part) || delivery.Recipient.Id != request.CharacterId ||
                delivery.Recipient.Account != request.Account || delivery.Recipient.Name != request.Name)
                throw new InvalidDataException("发奖计划与请求目标不一致");
            var result = DeliverMailInTransaction(db, tx, delivery);
            if (result.Error != MailboxError.None) throw new InvalidDataException("邮件投递失败：" + result.Error);
            foreach (var message in delivery.NativeMessages())
            {
                using var id = ManagementCommand(db, tx, "SELECT mail_id FROM mailbox_messages WHERE delivery_key=@key", ("@key", message.Key));
                ids.Add(checked((uint)Convert.ToInt64(id.ExecuteScalar())));
            }
        }
        var receipt = new MailRewardReceipt(request.Source, request.RequestId, request.Account, request.Name,
            request.CharacterId, request.Digest, ids.ToImmutable(), DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        using var save = ManagementCommand(db, tx,
            "UPDATE __r95_mail_rewards SET receipt_json=@receipt WHERE source=@source AND request_id=@request AND receipt_json IS NULL",
            ("@receipt", JsonSerializer.Serialize(receipt)), ("@source", request.Source), ("@request", request.RequestId));
        if (save.ExecuteNonQuery() != 1) throw new InvalidOperationException("发奖回执版本已变化");
        return receipt;
    }
}
