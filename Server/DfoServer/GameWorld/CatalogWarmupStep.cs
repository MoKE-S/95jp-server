namespace DfoServer.GameWorld;

// 只声明无参聚合缓存；调用方不得据此遍历按ID懒加载目录。
internal sealed record CatalogWarmupStep(string Name, Action<CancellationToken> Load)
{
    internal static CatalogWarmupStep From<T>(string name, Lazy<T> value) => new(name, ct =>
    {
        ct.ThrowIfCancellationRequested();
        using var scope = CatalogWarmupScope.Enter();
        // 同步Lazy必须完整发布；不能在工厂内部抛取消异常并永久污染该缓存。
        _ = value.Value;
    });
}

internal static class CatalogWarmupScope
{
    static readonly AsyncLocal<bool> active = new();
    internal static bool IsActive => active.Value;
    internal static Lease Enter()
    {
        var lease = new Lease(active.Value);
        active.Value = true;
        return lease;
    }
    internal readonly struct Lease(bool previous) : IDisposable
    {
        public void Dispose() => active.Value = previous;
    }
}
