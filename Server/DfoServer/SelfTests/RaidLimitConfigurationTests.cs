using System.Text.Json;
using DfoServer.Game.Raids;
using DfoServer.Infrastructure;
using static DfoServer.Testing.TestCheck;

namespace DfoServer;

internal static class RaidLimitConfigurationTests
{
    internal static void RunCore()
    {
        string root = Path.Combine(Path.GetTempPath(), "raid-limit-configuration-" + Guid.NewGuid().ToString("N"));
        try { RunCore(root); }
        finally { if (Directory.Exists(root)) TestFiles.DeleteDirectory(root, true); }
    }
    internal static void RunCore(string root)
    {
        var settings = new RaidLimitSettings();
        var config = new RaidLimitConfiguration(root, settings, true);
        config.Reload();
        That(settings.Current == new RaidLimitSnapshot(EvildomWar: true), "缺文件继承魔界启动项，其余五项保留原限制");
        long Revision() => JsonSerializer.SerializeToElement(config.Read()).GetProperty("revision").GetInt64();
        RaidLimitSnapshot[] singles = [new(Anton: true), new(Luke: true), new(Fiendwar: true), new(Prey: true), new(RevisedBeast: true), new(EvildomWar: true)];
        foreach (var value in singles)
        {
            long revision = Revision();
            config.Save(revision, JsonSerializer.SerializeToElement(value));
            That(settings.Current == value && Revision() == revision + 1, "六项逐项独立CAS保存并热发布：" + value);
            Reject<InvalidOperationException>(() => config.Save(revision, JsonSerializer.SerializeToElement(new RaidLimitSnapshot())), "旧revision拒绝覆盖且允许重新读取");
            var reopened = new RaidLimitSettings();
            new RaidLimitConfiguration(root, reopened, false).Reload();
            That(reopened.Current == value, "显式保存后重开精确恢复六项，不被启动项覆盖");
        }
        config.Save(Revision(), JsonSerializer.SerializeToElement(new RaidLimitSnapshot()));
        var restored = new RaidLimitSettings(); new RaidLimitConfiguration(root, restored, true).Reload();
        That(restored.Current == new RaidLimitSnapshot(), "GM显式关闭魔界后重开不被启动true重新打开");
        string prior = File.ReadAllText(Path.Combine(root, "raid-limits.json"));
        using var missing = JsonDocument.Parse("{\"Anton\":true}");
        Reject<InvalidDataException>(() => config.Save(Revision(), missing.RootElement), "缺字段不把其它开关悄悄改默认值");
        That(File.ReadAllText(Path.Combine(root, "raid-limits.json")) == prior, "非法配置不改文件与生效快照");
        string old = "{\"Revision\":9,\"Configuration\":{\"Anton\":true,\"Luke\":false,\"Fiendwar\":false,\"Prey\":false,\"RevisedBeast\":false}}";
        File.WriteAllText(Path.Combine(root, "raid-limits.json"), old);
        new RaidLimitConfiguration(root, restored, true).Reload();
        That(restored.Current == new RaidLimitSnapshot(Anton: true, EvildomWar: true), "旧文件未显式配置魔界时仍继承启动项");
        string failing = Path.Combine(root, "failure"); Directory.CreateDirectory(Path.Combine(failing, "raid-limits.json"));
        var stable = settings.Current;
        bool rejected = false;
        try { new RaidLimitConfiguration(failing, settings).Save(0, JsonSerializer.SerializeToElement(new RaidLimitSnapshot())); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { rejected = true; }
        That(rejected, "落盘失败不能先发布新快照");
        That(ReferenceEquals(stable, settings.Current), "落盘失败保持原配置对象");
    }
}
