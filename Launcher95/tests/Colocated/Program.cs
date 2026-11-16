// 定级：一级（同目录模式的边界解析/标记归属）；只用新临时目录，不运行游戏。
using Dfo95.Launcher.Engine;
using Dfo95.Runtime.Core;

string root = Path.Combine(Path.GetTempPath(), "l95-colocated-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(root);
int checks = 0;
void Check(bool condition) { ++checks; if (!condition) throw new Exception("同目录断言 " + checks); }
void Refused(Action action)
{
    bool refused = false;
    try { action(); } catch (Exception e) when (e is ArgumentException or LauncherFailure) { refused = true; }
    Check(refused);
}
try
{
    var binary = new Dictionary<string, string> { ["ARAD.exe"] = new('0', 64), ["95JP.dll"] = new('0', 64),
        ["DisplayCompat.dll"] = new('0', 64), ["GameNative.dll"] = new('0', 64) };
    var dot = new WorkspacePolicy(".", "package-id", binary, [], true);
    string path = Path.Combine(root, "workspace-policy.json");
    var resolved = dot.ResolveForHost(path, root);
    Check(Path95.Same(resolved.ClientRoot, root) && resolved.ColocatedClient);
    Refused(() => dot.ResolveForHost(Path.Combine(root, "other", "workspace-policy.json"), root));
    Refused(() => (dot with { ClientRoot = ".." }).ResolveForHost(path, root));
    Refused(() => (dot with { ClientRoot = root }).ResolveForHost(path, root));
    Refused(() => Path95.Canonical("."));
    var absolute = new WorkspacePolicy(root, "package-id", binary, []);
    Check(ReferenceEquals(absolute.ResolveForHost(path, root), absolute));
    var profile = new LauncherProfile(root, "127.0.0.1", 23100, 23120, 23104, "http://127.0.0.1:23104/client/displaycompat-world");
    string markerPath = Path.Combine(root, ".95-rebuild-workspace.json");
    void Marker(string id, string client, string? source, int schema = 1) => File.WriteAllText(markerPath, Json95.Serialize(new { workspaceId = id, clientRoot = client, sourceRoot = source, schema }));
    Marker("package-id", ".", null, 2);
    new Preparation95(resolved).CheckWorkspace(profile); Check(true);
    Refused(() => new Preparation95(absolute).CheckWorkspace(profile));
    Marker("wrong-id", ".", null, 2);
    Refused(() => new Preparation95(resolved).CheckWorkspace(profile));
    Marker("package-id", ".", root, 2);
    Refused(() => new Preparation95(resolved).CheckWorkspace(profile));
    Marker("package-id", ".", null, 2);
    new Preparation95(resolved).CheckWorkspace(profile); Check(true);
    Marker("package-id", root, root + "-source");
    new Preparation95(absolute).CheckWorkspace(profile); Check(true);
    Marker("package-id", root, root);
    Refused(() => new Preparation95(absolute).CheckWorkspace(profile));
    Marker("package-id", ".", null, 3);
    Refused(() => new Preparation95(resolved).CheckWorkspace(profile));
    Console.WriteLine($"PASS colocated workspace ({checks} checks), game_started=false");
}
finally { Directory.Delete(root, true); }
