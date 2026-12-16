using DfoServer.Game;
using System.Collections.Immutable;
using System.Security.Cryptography;
using DfoServer.Game.Dungeons;
using DfoServer.Game.Session;
using DfoServer.Network.Builders;
using DfoServer.Network.Parsers;
using DfoServer.Network.Projection;
using DfoServer.Network.Protocol;

namespace DfoServer.Network.Handlers;

internal sealed partial class DungeonHandler
{
    // TCP隔离夹具在死亡可视批与提交之间，或逐怪提交与发布之间插入会籍变更。
    internal static readonly AsyncLocal<Func<GameSession, Task>?> KillInterleave = new();

    async Task<CommandResult?> TryDeathWaveAsync(GameConnectionContext context, IReadOnlyList<Packet> packets)
    {
        using var batch = DirectoryMetrics.Begin("wave.total", false);
        var inputs = new NativeDungeonDeathObservation[packets.Count];
        for (int i = 0; i < packets.Count; i++)
        {
            var packet = packets[i];
            if (!DungeonRequests.TryParseDeath(packet.Body, out var parsed) || parsed!.SinglePlayerStatistics is not { } statistics)
                return null;
            var part = statistics.Participant;
            inputs[i] = new(parsed.ObjectKey, parsed.Reporter, part.Kind, part.ObjectKey, part.CumulativeHpDecrease,
                part.PositiveHpDecreaseCount, statistics.RewriteFlag, statistics.SpawnLevel, statistics.SpawnHpSnapshot,
                statistics.Unknown18, statistics.Unknown26, statistics.ChecksumMatches, Convert.ToHexString(SHA256.HashData(packet.Body)))
                { Participants = statistics.Participants.Select(p => new NativeDungeonDeathParticipant(p.Kind, p.ObjectKey,
                    p.CumulativeHpDecrease, p.PositiveHpDecreaseCount)).ToImmutableArray() };
        }

        if (context.Session.PartyDungeon is not { } instance)
        {
            var candidate = context.Session.PrepareFormalKillWave(inputs, rewards, growth, 1);
            if (candidate is null) return null;
            var wave = context.Session.FreezeFormalKillWave(candidate);
            try { if (!wave.Deferred) await PublishWaveVisualsAsync(context, wave); }
            catch (Exception error) when (error is IOException or OperationCanceledException or ObjectDisposedException) { context.Disconnect(); }
            FormalDungeonDeathResult result;
            if (KillInterleave.Value is { } probe) await probe(context.Session);
            try
            {
                using var commit = DirectoryMetrics.Begin("wave.commit", false);
                result = waveScheduler is null ? context.Session.CommitFormalKillWave(wave, growth)
                    : await waveScheduler.CommitAsync(false, _ => context.Session.CommitFormalKillWave(wave, growth));
            }
            catch (Exception error) { return AbortWave(context, error, packets.Count); }
            if (wave.Deferred) await PublishWaveVisualsAsync(context, wave, result);
            return await PublishDeathAsync(context, result, candidate.Baseline, result.MonsterKey, new { Wave = packets.Count }, waveGrowthOnly: true);
        }

        // 同队所有入站操作沿用现有命令门禁。包含拾取、进门、结算、退队与断线收尾。
        using var peers = await PartyDungeonProjection.AcquirePeersAsync(context, instance.Members);
        var members = instance.Members;
        (DfoServer.Game.Party.PartyMember Member, GameSession.DungeonDeathWave Wave)[] waves;
        FormalDungeonDeathResult[] results;
        try
        {
            waves = instance.PrepareMemberDeathWaves(context.Session, inputs, rewards, growth);
            if (waves.Length == 0) return null;
            members = waves.Select(row => row.Member).ToArray();
            await PartyDungeonProjection.PublishAsync(waves.Where(row => !row.Wave.Deferred).Select(row => new PartyDungeonNotice(PartyDungeonNoticeKind.Death,
                row.Member, members) { WaveVisual = row.Wave }));
            if (KillInterleave.Value is { } probe) await probe(context.Session);
            using var commit = DirectoryMetrics.Begin("wave.commit", false);
            long queued = DirectoryMetrics.StartScheduling();
            results = waveScheduler is null ? instance.CommitMemberDeathWaves(waves, growth, queued)
                : await waveScheduler.CommitAsync(true, limit => instance.CommitMemberDeathWaves(waves, growth, queued, limit));
        }
        catch (Exception error)
        {
            foreach (var member in members) member.Actor.Session.Disconnect();
            return AbortWave(context, error, packets.Count);
        }
        await PartyDungeonProjection.PublishAsync(waves.Select((row, index) => (row, index)).Where(x => x.row.Wave.Deferred)
            .Select(x => new PartyDungeonNotice(PartyDungeonNoticeKind.Death, x.row.Member, members, results[x.index].Receipt,
                Death: results[x.index]) { WaveVisual = x.row.Wave }));
        await PartyDungeonProjection.PublishAsync(waves.Select((row, index) => new PartyDungeonNotice(PartyDungeonNoticeKind.Death,
            row.Member, members, results[index].Receipt, Death: results[index], Previous: row.Wave.Candidate.Baseline) { WaveGrowthOnly = true, WaveCount = packets.Count }));
        return CommandResult.Handled;
    }

    CommandResult AbortWave(GameConnectionContext context, Exception error, int count)
    {
        log.Write("formal_death_wave_failed", new { Connection = context.Id, Count = count, Error = error.GetType().Name,
            Code = error is System.Data.Common.DbException db ? db.ErrorCode : (int?)null });
        return CommandResult.CloseConnection;
    }

    static async Task PublishWaveVisualsAsync(GameConnectionContext context, GameSession.DungeonDeathWave wave, FormalDungeonDeathResult? committed = null)
    {
        int dungeon = checked((int)wave.Scene.Entry.DungeonId);
        bool Guard() => context.Session.CanPublishFormalDungeon(committed?.Receipt ?? wave.Scene, kill: true);
        var picked = committed?.DirectPickup.GroundKeys.ToHashSet();
        var frames = new GameConnectionSender.BatchFrame[wave.Inputs.Length];
        for (int i = 0; i < frames.Length; i++)
        {
            var death = wave.Candidate.Wave.Deaths[i];
            var drops = wave.Inputs[i].Loot?.Grounds ?? [];
            var rows = drops.Where(drop => picked?.Contains(drop.Reservation.GroundKey) != true).Select(drop => new DungeonDropPacketItem(drop.Reservation.GroundKey, drop.Reservation.RecordSlot,
                drop.Content.Item, 0, 0) { GoldAmount = drop.GoldAmount }).ToArray();
            frames[i] = new(0, (ushort)NotiPacketType.DIE_MONSTER, ExclusiveDropPackets.MonsterDeath(death.Death.MonsterKey, rows, dungeon),
                "formal_wave_monster_death");
        }
        await context.Sender.SendBatchConfirmedAsync(frames, Guard, Guard);
    }
}
