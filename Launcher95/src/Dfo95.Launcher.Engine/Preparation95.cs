// Level 1: owned workspace only, durable two-INI preparation, unchanged-data rollback and held resource generation.
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using Dfo95.Runtime.Core;
[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("Dfo95.Launcher.Tests")]

namespace Dfo95.Launcher.Engine;

public sealed partial class Preparation95(WorkspacePolicy policy)
{
    private string Root => Path95.Canonical(policy.ClientRoot);
    private string StateDir => Path.Combine(Root, ".95jp-launcher", "rebuild95");
    internal Action<int>? AfterWriteForTests { get; set; }
    public PluginSelectionReport95 Plugins(LauncherProfile profile)
    {
        CheckWorkspace(profile);
        CheckNoReparse(Managed("client.ini"));
        var enabled = ValidatePluginSections(File.ReadAllText(Managed("client.ini")));
        var items = PluginSelection95.Catalog.Select(item =>
        {
            var file = PluginSelection95.Inspect(Root, item.FileName, policy.BinarySha256);
            return new LauncherPlugin95(item.FileName, item.Name, item.Stage, item.Required, enabled.Contains(item.FileName),
                file.Available, file.Integrity, item.Description);
        }).ToArray();
        return new(items, "已读取当前插件配置；更改后请保存并准备，游戏内效果另行确认。");
    }
    public void CheckWorkspace(LauncherProfile profile)
    {
        if (profile.Validate() is { } error) throw new LauncherFailure("invalid_profile", error);
        if (!Path95.Same(profile.ClientDirectory, Root)) throw new LauncherFailure("workspace_required", "请选择本登录器的独立客户端副本，原安装不会被修改。");
        var marker = Json95.Read<WorkspaceMarker>(File.ReadAllText(Path.Combine(Root, ".95-rebuild-workspace.json")));
        string markerRoot;
        if (marker.Schema == 2)
        {
            // 玩家整合包没有源机器路径；身份来自显式模式、同目录策略和本包workspaceId。
            if (!policy.ColocatedClient || marker.ClientRoot != "." || marker.SourceRoot is not null)
                throw new LauncherFailure("workspace_required", "客户端副本标记不匹配。");
            markerRoot = Root;
        }
        else if (marker.Schema == 1 && marker.SourceRoot is { } sourceRoot)
        {
            markerRoot = marker.ClientRoot;
            if (Path95.Same(sourceRoot, Root)) throw new LauncherFailure("workspace_required", "客户端副本标记不匹配。");
        }
        else throw new LauncherFailure("workspace_required", "客户端副本标记不匹配。");
        if (marker.WorkspaceId != policy.WorkspaceId || !Path95.Same(markerRoot, Root))
            throw new LauncherFailure("workspace_required", "客户端副本标记不匹配。");
        if (new[] { "ARAD.exe", "95JP.dll", "DisplayCompat.dll", "GameNative.dll" }.Any(x => !policy.BinarySha256.ContainsKey(x)))
            throw new LauncherFailure("binary_manifest_incomplete", "缺少匹配的客户端二进制清单。");
        // Prevent path aliases/reparse points in this owned workspace's ancestors and managed paths.
        for (DirectoryInfo? p = new(Root); p is not null; p = p.Parent)
            if ((p.Attributes & FileAttributes.ReparsePoint) != 0) throw new LauncherFailure("workspace_alias", "客户端目录包含重解析路径，请使用独立实际目录。");
        // 配置journal和停用区同样必须留在本副本，不能经过目录别名写到外部。
        foreach (var relative in new[] { ".95jp-launcher", ".95jp-launcher/rebuild95", ".95jp-launcher/configs", ".95jp-launcher/configs/inactive" })
        {
            var path = Path.Combine(Root, relative);
            if (Directory.Exists(path) || File.Exists(path)) CheckNoReparse(path);
        }
    }
    private static void CheckNoReparse(string path)
    {
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) throw new LauncherFailure("managed_alias", "受管资源包含重解析路径。");
    }
    private void RequireNoGame()
    {
        foreach (var p in Process.GetProcessesByName("ARAD")) using (p)
        {
            try
            {
                if (!p.HasExited && Path95.Same(Path.GetDirectoryName(p.MainModule!.FileName)!, Root))
                    throw new LauncherFailure("client_in_use", "客户端副本仍有游戏运行，请先结束该实例。");
            }
            catch (System.ComponentModel.Win32Exception) { throw new LauncherFailure("client_identity_unknown", "有游戏进程身份无法确认，请关闭它后再准备。"); }
            catch (InvalidOperationException) { /* process exited during observation */ }
        }
        using var scope = new FileSessionStore95(Root).OpenScope();
        var read = scope.Read();
        if (read.Kind != ReadKind95.Missing) throw new LauncherFailure("claim_requires_reconcile", "客户端有未完成的会话记录，请先刷新状态复核。");
    }
    private sealed record WorkspaceMarker(string WorkspaceId, string ClientRoot, string? SourceRoot, int Schema = 1);
    private sealed record Change(string File, byte[]? Before, byte[]? After);
    private sealed record Journal(Change[] Changes);
    private string JournalPath => Path.Combine(StateDir, "preparation-transaction.json");
    private static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));
    private static bool Equal(byte[]? a, byte[]? b) => a is null ? b is null : b is not null && a.AsSpan().SequenceEqual(b);
    private static byte[]? Existing(string path) => File.Exists(path) ? File.ReadAllBytes(path) : null;
    private static void Atomic(string path, byte[] bytes)
    {
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None)) { file.Write(bytes); file.Flush(true); }
            if (File.Exists(path)) File.Replace(temporary, path, null); else File.Move(temporary, path);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
    private string Managed(string file)
    {
        if (!IsManagedConfiguration(file)) throw new LauncherFailure("transaction_invalid", "准备事务包含未知目标，已保留现场。");
        var path = Root;
        foreach (var segment in file.Split('/'))
        {
            path = Path.Combine(path, segment);
            if (File.Exists(path) || Directory.Exists(path)) CheckNoReparse(path);
        }
        return path;
    }
    private void RecoverTransaction()
    {
        if (!File.Exists(JournalPath)) return;
        RequireNoGame();
        var journal = Json95.Read<Journal>(File.ReadAllText(JournalPath));
        if (journal.Changes.Length is < 2 or > 18 || journal.Changes.Select(x => x.File).Distinct(StringComparer.OrdinalIgnoreCase).Count() != journal.Changes.Length ||
            !journal.Changes.Any(x => x.File == "client.ini") || !journal.Changes.Any(x => x.File == "DisplayCompat.ini"))
            throw new LauncherFailure("transaction_invalid", "准备事务不完整，已保留现场。");
        foreach (var change in journal.Changes)
        {
            var current = Existing(Managed(change.File));
            if (!Equal(current, change.Before) && !Equal(current, change.After))
                throw new LauncherFailure("transaction_external_change", "上次准备后文件被外部修改，已保留配置与备份，请检查后重试。");
        }
        foreach (var change in journal.Changes.Reverse())
        {
            RequireNoGame();
            if (change.Before is null) { if (File.Exists(Managed(change.File))) File.Delete(Managed(change.File)); }
            else Atomic(Managed(change.File), change.Before);
        }
        File.Delete(JournalPath);
    }
    public PreparationReport Prepare(LauncherProfile profile)
    {
        CheckWorkspace(profile); Directory.CreateDirectory(StateDir);
        using var gate = new FileStream(Path.Combine(StateDir, "workspace-operation.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        RequireNoGame(); RecoverTransaction();
        using var lease = AcquireCore(profile, requirePrepared: false, gateHeld: true);
        var client = File.ReadAllText(Managed("client.ini")); var display = File.ReadAllText(Managed("DisplayCompat.ini"));
        var selected = Selection(profile, client);
        var clientAfter = Rewrite(client, "server", new() { ["address"] = profile.GameHost, ["port"] = profile.DirectoryPort.ToString(), ["web_port"] = profile.WebPort.ToString() });
        foreach (var section in new[] { "StartupPlugins", "Plugins" })
            clientAfter = RewritePluginSection(clientAfter, section, selected);
        var displayAfter = Rewrite(display, "DisplayCompat", new() { ["Enabled"] = "1", ["TrueWidescreen"] = "0", ["SwordmanModel"] = "original", ["FighterModel"] = "original", ["WorldEndpoint"] = profile.GeometryUri.TrimEnd('/'), ["ProfileIdentity"] = lease.Identity.ManifestSha256 }, ["LaunchAspect", "LauncherAspect", "LauncherAspectRevision"]);
        var changes = new[] { new Change("client.ini", Existing(Managed("client.ini")), Encoding.UTF8.GetBytes(clientAfter)), new Change("DisplayCompat.ini", Existing(Managed("DisplayCompat.ini")), Encoding.UTF8.GetBytes(displayAfter)) }
            .Concat(ConfigChanges(selected)).ToArray();
        // Persist before any target write. A crash leaves a replayable journal, not a success marker.
        Atomic(JournalPath, Encoding.UTF8.GetBytes(Json95.Serialize(new Journal(changes))));
        try
        {
            for (var i = 0; i < changes.Length; i++)
            {
                RequireNoGame(); var target = Managed(changes[i].File);
                if (!Equal(Existing(target), changes[i].Before))
                    throw new LauncherFailure("transaction_external_change", "准备期间配置被外部修改，已保留现场，请检查后重试。");
                if (changes[i].After is { } bytes) Atomic(target, bytes); else File.Delete(target);
                AfterWriteForTests?.Invoke(i);
            }
            VerifyConfiguration(profile, lease.Identity, transactionHeld: true);
            Atomic(Path.Combine(StateDir, "prepared.json"), Encoding.UTF8.GetBytes(Json95.Serialize(new { profile, profileIdentity = lease.Identity.ManifestSha256, ini = changes.ToDictionary(x => x.File, x => x.After is { } bytes ? Hash(bytes) : null) })));
            File.Delete(JournalPath);
            return new(true, "客户端副本已准备，原安装未修改。", lease.Identity.ManifestSha256);
        }
        catch { RecoverTransaction(); throw; }
    }
    public IDisplayLease95 Acquire(LauncherProfile profile, bool requirePrepared = true)
        => AcquireCore(profile, requirePrepared, gateHeld: false);
    private IDisplayLease95 AcquireCore(LauncherProfile profile, bool requirePrepared, bool gateHeld)
    {
        CheckWorkspace(profile);
        var streams = new List<FileStream>(); IDisplayLease95? display = null;
        FileStream Hold(string path)
        {
            CheckNoReparse(path); var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read); streams.Add(stream); return stream;
        }
        try
        {
            if (!gateHeld)
            {
                Directory.CreateDirectory(StateDir);
                streams.Add(new FileStream(Path.Combine(StateDir, "workspace-operation.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None));
                RequireNoGame();
            }
            // 95JP在恢复主线程后读取此列表；将所选集和实际加载配置绑定到同一租约。
            if (requirePrepared) Hold(Managed("client.ini"));
            var selected = Selection(profile, File.ReadAllText(Managed("client.ini")));
            if (selected.Any(x => !policy.BinarySha256.ContainsKey(x)))
                throw new LauncherFailure("plugin_manifest_missing", "所选插件没有匹配的二进制清单，请检查配置。");
            CheckNoReparse(Path.Combine(Root, "DisplayProfiles")); CheckNoReparse(Path.Combine(Root, "DisplayProfiles/native")); CheckNoReparse(Path.Combine(Root, "ImagePacks2"));
            foreach (var pair in policy.BinarySha256)
            {
                if (Path.GetFileName(pair.Key) != pair.Key) throw new InvalidDataException("二进制清单路径无效。");
                // 未选的可选DLL不参与本次加载；实际已选者仍核固定SHA并持Read锁。
                if (PluginSelection95.IsPlugin(pair.Key) && !selected.Contains(pair.Key)) continue;
                if (!Convert.ToHexString(SHA256.HashData(Hold(Path.Combine(Root, pair.Key)))).Equals(pair.Value, StringComparison.OrdinalIgnoreCase))
                    throw new LauncherFailure("binary_mismatch", "配套程序不匹配：" + pair.Key);
            }
            display = DisplayLease95.Acquire(Root, "native");
            using var manifest = System.Text.Json.JsonDocument.Parse(File.ReadAllBytes(Path.Combine(Root, "DisplayProfiles/native/profile.json")));
            foreach (var name in DisplayLease95.Members)
                if (!Convert.ToHexString(SHA256.HashData(Hold(Path.Combine(Root, name)))).Equals(manifest.RootElement.GetProperty("files").GetProperty(name).GetString(), StringComparison.OrdinalIgnoreCase))
                    throw new LauncherFailure("root_resource_mismatch", "显示资源与配置集不一致：" + name);
            foreach (var name in policy.DisplayNpks)
            {
                if (Path.GetFileName(name) != name) throw new InvalidDataException("NPK清单路径无效。");
                Hold(Path.Combine(Root, "ImagePacks2", name));
            }
            // Presence/readability only: no complete PVF hash runtime gate.
            using (var pvf = new FileStream(Path.Combine(Root, "Script.pvf"), FileMode.Open, FileAccess.Read, FileShare.Read))
                if (pvf.Length == 0) throw new LauncherFailure("pvf_missing", "Script.pvf为空。");
            if (requirePrepared) VerifyConfiguration(profile, display.Identity);
            return new Composite(display, streams);
        }
        catch { display?.Dispose(); foreach (var stream in streams) stream.Dispose(); throw; }
    }
    private void VerifyConfiguration(LauncherProfile profile, DisplayIdentity95 identity, bool transactionHeld = false)
    {
        if (!transactionHeld && File.Exists(JournalPath)) throw new LauncherFailure("prepare_required", "上次准备尚未完成，请重新准备。");
        var client = File.ReadAllText(Managed("client.ini")); var display = File.ReadAllText(Managed("DisplayCompat.ini"));
        var actual = ValidatePluginSections(client);
        if (profile.EnabledPlugins is { } requested && !actual.SetEquals(requested))
            throw new LauncherFailure("prepare_required", "插件选择尚未保存，请先保存并准备。");
        foreach (var section in new[] { "StartupPlugins", "Plugins" })
        {
            var expected = PluginSelection95.Catalog.Where(item => item.IniSection == section && actual.Contains(item.FileName))
                .Select(item => item.FileName);
            if (!PluginEntries(client, section).SequenceEqual(expected, StringComparer.OrdinalIgnoreCase))
                throw new LauncherFailure("prepare_required", "插件顺序尚未准备，请先保存并准备。");
        }
        foreach (var plugin in PluginSelection95.Catalog.Where(item => actual.Contains(item.FileName)))
            if (!File.Exists(Managed(ConfigName(plugin))))
                throw new LauncherFailure("prepare_required", "所选插件配置缺失，请先保存并准备。");
        if (Read(client, "server", "address") != profile.GameHost || Read(client, "server", "port") != profile.DirectoryPort.ToString() ||
            Read(display, "DisplayCompat", "WorldEndpoint") != profile.GeometryUri.TrimEnd('/') || Read(display, "DisplayCompat", "ProfileIdentity") != identity.ManifestSha256 ||
            Read(display, "DisplayCompat", "Enabled") != "1" || Read(display, "DisplayCompat", "TrueWidescreen") != "0" ||
            Read(display, "DisplayCompat", "SwordmanModel") != "original" || Read(display, "DisplayCompat", "FighterModel") != "original" ||
            Read(client, "server", "web_port") != profile.WebPort.ToString())
            throw new LauncherFailure("prepare_required", "配置与当前目标不一致，请先准备客户端。");
    }
    private static readonly Dictionary<string,string> PluginStages = PluginSelection95.Catalog
        .ToDictionary(item => item.FileName, item => item.IniSection, StringComparer.OrdinalIgnoreCase);
    private static IEnumerable<string> PluginEntries(string text, string wanted)
    {
        var section = "";
        foreach (var line in text.Replace("\r\n", "\n").Split('\n'))
        {
            var item = line.Trim();
            if (item.StartsWith('[')) { section = item.Trim('[', ']'); continue; }
            if (section == wanted && item.Contains('=') && !item.StartsWith(';') && !item.StartsWith('#'))
                yield return item[(item.IndexOf('=') + 1)..].Trim();
        }
    }
    private static HashSet<string> Selection(LauncherProfile profile, string client)
    {
        var actual = ValidatePluginSections(client);
        if (profile.EnabledPlugins is null) return actual;
        var requested = new HashSet<string>(profile.EnabledPlugins, StringComparer.OrdinalIgnoreCase);
        return PluginSelection95.Catalog.Where(item => requested.Contains(item.FileName)).Select(item => item.FileName)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
    }
    private static string RewritePluginSection(string text, string section, HashSet<string> selected)
    {
        var entries = PluginSelection95.Catalog.Where(item => item.IniSection == section && selected.Contains(item.FileName))
            .Select((item, index) => (Key: "Plugin" + index, item.FileName)).ToDictionary(item => item.Key, item => item.FileName);
        var old = new List<string>(); var current = "";
        foreach (var line in text.Replace("\r\n", "\n").Split('\n'))
        {
            var trimmed = line.Trim();
            if (trimmed.StartsWith('[')) { current = trimmed.Trim('[', ']'); continue; }
            if (current.Equals(section, StringComparison.OrdinalIgnoreCase) && trimmed.Contains('=') && !trimmed.StartsWith(';') && !trimmed.StartsWith('#'))
                old.Add(trimmed[..trimmed.IndexOf('=')].Trim());
        }
        return Rewrite(text, section, entries, old.ToArray());
    }
    private static HashSet<string> ValidatePluginSections(string text)
    {
        var section = ""; var found = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in text.Split('\n'))
        {
            var s = line.Trim(); if (s.StartsWith('[')) { section = s.Trim('[', ']'); continue; }
            if (section is not ("StartupPlugins" or "Plugins") || !s.Contains('=') || s.StartsWith(';') || s.StartsWith('#')) continue;
            var value = s[(s.IndexOf('=') + 1)..].Trim();
            // 旧包将GameNative写在Plugins；允许回读/准备迁移。VerifyConfiguration
            // 仍按新Catalog逐阶段校验，未迁移配置不能取得启动租约。
            var legacyNative = value.Equals("GameNative.dll", StringComparison.OrdinalIgnoreCase) && section == "Plugins";
            if (!PluginStages.TryGetValue(value, out var stage) || (stage != section && !legacyNative) || !found.Add(value)) throw new LauncherFailure("plugin_contract", "插件列表或加载阶段不匹配，请检查独立副本。");
        }
        if (!found.Contains("DisplayCompat.dll") || !found.Contains("GameNative.dll")) throw new LauncherFailure("plugin_contract", "缺少必要的显示兼容或原生通信插件。");
        return found;
    }
    public static string? Read(string text, string section, string key)
    {
        string current = ""; string? result = null;
        foreach (var line in text.Split('\n')) { var s = line.Trim(); if (s.StartsWith('[')) current = s.Trim('[', ']'); else if (current.Equals(section, StringComparison.OrdinalIgnoreCase) && s.Contains('=') && s[..s.IndexOf('=')].Trim().Equals(key, StringComparison.OrdinalIgnoreCase)) { if (result is not null) throw new InvalidDataException("INI重复配置键。"); result = s[(s.IndexOf('=')+1)..].Trim(); } }
        return result;
    }
    public static string Rewrite(string text, string section, Dictionary<string,string> changes, string[]? remove = null)
    {
        var lines = text.Replace("\r\n", "\n").Split('\n').ToList(); var start = lines.FindIndex(x => x.Trim().Equals("["+section+"]", StringComparison.OrdinalIgnoreCase));
        if (start < 0) { lines.Add("["+section+"]"); start = lines.Count - 1; }
        var end = start+1; while (end < lines.Count && !lines[end].TrimStart().StartsWith('[')) end++;
        var keys = changes.Keys.Concat(remove ?? []).ToHashSet(StringComparer.OrdinalIgnoreCase);
        lines.RemoveRange(start+1, end-start-1);
        var retained = text.Replace("\r\n", "\n").Split('\n').Skip(start+1).Take(end-start-1).Where(x => !x.Contains('=') || !keys.Contains(x[..x.IndexOf('=')].Trim())).ToList();
        lines.InsertRange(start+1, changes.Select(x => x.Key+"="+x.Value).Concat(retained)); return string.Join("\r\n", lines).TrimEnd()+"\r\n";
    }
    private sealed class Composite(IDisplayLease95 display, List<FileStream> streams) : IDisplayLease95
    {
        public DisplayIdentity95 Identity => display.Identity;
        public bool IsHeld => display.IsHeld;
        public void Dispose() { foreach (var stream in streams) stream.Dispose(); display.Dispose(); }
    }
}
