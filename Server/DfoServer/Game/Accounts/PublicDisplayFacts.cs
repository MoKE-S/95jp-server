using DfoServer.Game.Adventure;
using DfoServer.Game.Pvp;

namespace DfoServer.Game.Accounts;

// 每份租约独享，只在原账号锁中装载/失效；不保留角色、背包或业务凭据。
internal sealed class PublicDisplayFacts
{
    string? name;
    int? level;
    (ushort Id, long Epoch, PvpDisplayGrade Value)? grade;
    long version;
    internal long Version => Volatile.Read(ref version);

    internal string Name(Func<string> load) => name ??= load();
    internal int Level(Func<int> load) => level ??= load();
    internal PvpDisplayGrade Grade(ushort id, long epoch, Func<PvpDisplayGrade> load)
    {
        if (grade is { } old && old.Id == id && old.Epoch == epoch) return old.Value;
        var value = load();
        grade = (id, epoch, value);
        return value;
    }

    internal void Seed(AdventureState state)
    {
        string current = state.NameInitialized ? state.Name : "";
        if (name != null && name != current || level.HasValue && level != state.Level)
            Interlocked.Increment(ref version);
        name = current;
        level = state.Level;
    }

    internal void NameCommitted() { name = null; Interlocked.Increment(ref version); }
    internal void GrowthCommitted() { level = null; Interlocked.Increment(ref version); }
    internal void RatingCommitted() { grade = null; Interlocked.Increment(ref version); }
}
