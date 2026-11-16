// Level 1: credentials travel through a private pipe, never Host command-line or diagnostics.
using System.Text;
using Dfo95.Launcher.Engine;
Console.InputEncoding = Encoding.UTF8; Console.OutputEncoding = new UTF8Encoding(false);
if (args.Length is not (2 or 4) || args[0] != "--policy" || args.Length == 4 && args[2] != "--client-root")
{ Console.Error.WriteLine("使用登录器启动本Host。"); return 2; }
string policyPath = Path.GetFullPath(args[1]);
string clientRoot = args.Length == 4 ? Path.GetFullPath(args[3]) : AppContext.BaseDirectory;
var policy = Json95.Read<WorkspacePolicy>(File.ReadAllText(policyPath)).ResolveForHost(policyPath, clientRoot);
if (args.Length == 4 && !Dfo95.Runtime.Core.Path95.Same(policy.ClientRoot, clientRoot))
    throw new LauncherFailure("workspace_required", "所选客户端与策略目录不一致。");
return await LauncherHostLoop95.RunAsync(new LauncherEngine95(policy), Console.In, Console.Out, Console.Error);
