using System.Runtime.CompilerServices;
using DfoServer.Infrastructure;
using DfoServer.Network.Builders;
using DfoServer.Network.Protocol;

namespace DfoServer.Network.Handlers;

// 客户端保活：CHECK_USER_CONNECTION(0x04FE，空 body) 与 PING(0x06BB) 都由客户端每 10 秒发送一次。
// CHECK_USER_CONNECTION 回同 opcode 成功 ack；PING 回成功标志与请求末尾时间戳，
// 消除“客户端发保活、服务端不回应”的 off-by-design 隐患。
// 固定构建的 PING 请求为17字节；异常只记 keepalive_rejected 并跳过，不终止会话。
internal sealed class KeepaliveHandler(ServerLog log) : IGameCommandModule
{
    // 保活包每 10 秒一次：逐包 recv/send 日志会刷屏，由本模块每连接每 60 秒汇总一条 keepalive。
    internal static bool IsKeepalive(ushort opcode) =>
        opcode is (ushort)CmdPacketType.CHECK_USER_CONNECTION or (ushort)CmdPacketType.PING;

    // 客户端 10 秒一次；正常回包不逐条写日志，每连接每 60 秒最多一条 keepalive 汇总。
    const long SummaryIntervalMilliseconds = 60_000;
    // 连接级计数器挂在连接上下文上，随连接回收，不按 Connection id 长期持有。
    readonly ConditionalWeakTable<GameConnectionContext, Tracker> trackers = new();

    sealed class Tracker
    {
        public long? LastSummaryTick;
        public int CheckConnections;
        public int Pings;
        public int Rejected;
    }

    public void Register(GameCommandRegistry commands)
    {
        commands.Register(CmdPacketType.CHECK_USER_CONNECTION, CheckConnectionAsync, nameof(KeepaliveHandler));
        commands.Register(CmdPacketType.PING, PingAsync, nameof(KeepaliveHandler));
    }

    // 参考 86 版：同 opcode 成功 ack（单字节 0x01），不读 body，也不要求角色已就绪。
    async Task<CommandResult> CheckConnectionAsync(GameConnectionContext context, Packet request)
    {
        var tracker = trackers.GetValue(context, static _ => new Tracker());
        try
        {
            await context.Reply(CmdPacketType.CHECK_USER_CONNECTION, KeepalivePackets.SuccessAck(), "keepalive_ack");
            tracker.CheckConnections++;
        }
        catch (Exception error) when (error is IOException or OperationCanceledException or ObjectDisposedException)
        {
            return EndConnection(context, error);
        }
        Summarize(context, tracker);
        return CommandResult.Handled;
    }

    async Task<CommandResult> PingAsync(GameConnectionContext context, Packet request)
    {
        var tracker = trackers.GetValue(context, static _ => new Tracker());
        try
        {
            // 客户端成功回复只消费1字节成功标志与4字节时间戳。
            await context.Reply(CmdPacketType.PING, KeepalivePackets.PingAck(request.Body), "keepalive_ack");
            tracker.Pings++;
        }
        catch (InvalidDataException error)
        {
            Reject(context, tracker, request, "invalid_ping_body", error);
            return CommandResult.Handled;
        }
        catch (Exception error) when (error is IOException or OperationCanceledException or ObjectDisposedException)
        {
            return EndConnection(context, error);
        }
        Summarize(context, tracker);
        return CommandResult.Handled;
    }

    internal static string ExitReason(GameConnectionContext context) => !context.Owner.IsCurrent ? "stale_generation" :
        context.Sender.WriterFailed || !context.Stop.IsCancellationRequested ? "writer_failed" : "connection_stopping";

    CommandResult EndConnection(GameConnectionContext context, Exception error)
    {
        if (!context.Owner.IsCurrent) throw new DfoServer.Game.Accounts.AccountOwners.Lease.StaleGenerationException(context.Owner);
        string reason = ExitReason(context);
        DfoServer.Game.DirectoryMetrics.Add(reason);
        log.Write("keepalive_exit", new { Connection = context.Id, Reason = reason, Error = error.GetType().Name });
        return CommandResult.CloseConnection;
    }

    void Reject(GameConnectionContext context, Tracker tracker, Packet request, string reason, Exception error)
    {
        DfoServer.Game.DirectoryMetrics.Add(reason);
        tracker.Rejected++;
        // kind 以 _rejected 结尾，控制台按 WARN 显示；Accepted=false 供日志侧过滤。
        log.Write("keepalive_rejected", new
        {
            Connection = context.Id, Opcode = request.Opcode, Name = ((CmdPacketType)request.Opcode).ToString(),
            Length = request.Body.Length, Reason = reason, Accepted = false, Message = error.Message
        });
    }

    void Summarize(GameConnectionContext context, Tracker tracker)
    {
        long now = Environment.TickCount64;
        if (tracker.LastSummaryTick is { } last && now - last < SummaryIntervalMilliseconds) return;
        tracker.LastSummaryTick = now;
        log.Write("keepalive", new
        {
            Connection = context.Id, CheckConnections = tracker.CheckConnections, Pings = tracker.Pings,
            Rejected = tracker.Rejected
        });
    }
}
