namespace DfoServer.Game.Raids;

// 正式额度与不限次回执隔离；保留原实例/阶段唯一键，不能把“不计次”当成“无回执”。
internal sealed record RaidLimitSnapshot(bool Anton = false, bool Luke = false, bool Fiendwar = false,
    bool Prey = false, bool RevisedBeast = false, bool EvildomWar = false)
{
    public bool Unlimited(RaidKind kind) => kind switch
    {
        RaidKind.Anton => Anton, RaidKind.Luke => Luke, RaidKind.Fiendwar => Fiendwar, RaidKind.Prey => Prey, _ => false
    };
    public bool DungeonUnlimited(int dungeon) => dungeon == 5428 ? EvildomWar : RevisedBeast && dungeon is >= 5335 and <= 5339;
}

internal sealed class RaidLimitSettings
{
    // 现有非负BIGINT列的保留域；不推进账号正式世代，也不删除/覆盖历史额度。
    public const long ExemptEpoch = long.MaxValue;
    public const int ExemptPeriod = 1;
    RaidLimitSnapshot current = new();
    public RaidLimitSnapshot Current => Volatile.Read(ref current);
    // 订阅者只投递合并唤醒，不在配置锁内访问会话、查库或等待网络。
    internal event Action? Changed;
    public void Replace(RaidLimitSnapshot snapshot)
    {
        Volatile.Write(ref current, snapshot);
        Changed?.Invoke();
    }
    public bool Unlimited(RaidKind kind) => Current.Unlimited(kind);
    public bool DungeonUnlimited(int dungeon) => Current.DungeonUnlimited(dungeon);
}
