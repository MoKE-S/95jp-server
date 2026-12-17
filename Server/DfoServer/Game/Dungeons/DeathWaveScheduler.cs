namespace DfoServer.Game.Dungeons;

// 每个运行时一个配额。在取得整组账号锁之前按队准入，避免持锁者逐个抢最后几个名额。
internal sealed class DeathWaveScheduler
{
    readonly SemaphoreSlim teams, solos;
    internal int TeamLimit { get; }
    internal int MemberLimit { get; }
    internal int SoloLimit { get; }

    internal DeathWaveScheduler(uint poolSize, int processors)
    {
        // 默认 64 个业务连接：最多 8 队 × 4，另留 12 个单人；小池按比例缩减。
        int capacity = (int)Math.Clamp(poolSize, 1u, 64u);
        MemberLimit = Math.Clamp(capacity / 2, 1, 4);
        TeamLimit = Math.Clamp(capacity / (2 * MemberLimit), 1, Math.Clamp(processors, 1, 8));
        SoloLimit = Math.Clamp(capacity / 4, 1, Math.Clamp(processors, 1, 12));
        teams = new(TeamLimit, TeamLimit);
        solos = capacity <= 2 ? teams : new(SoloLimit, SoloLimit);
    }

    // 已冻结的波不能因连接停读放弃提交。外层命令门禁保留到原结果发布/失败清理。
    internal async ValueTask<T> CommitAsync<T>(bool party, Func<int, T> commit)
    {
        var permits = party ? teams : solos;
        long queued = DirectoryMetrics.StartScheduling();
        await permits.WaitAsync().ConfigureAwait(false);
        try
        {
            DirectoryMetrics.Scheduled(party ? "wave.teamAdmission" : "wave.soloAdmission", queued);
            using var active = DirectoryMetrics.Begin("wave.activeCommit", false);
            return commit(party ? MemberLimit : 1);
        }
        finally { permits.Release(); }
    }
}
