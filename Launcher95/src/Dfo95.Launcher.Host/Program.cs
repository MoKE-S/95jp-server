// Level 1: credentials travel through a private pipe, never Host command-line or diagnostics.
using System.Text;
using Dfo95.Launcher.Engine;
Console.InputEncoding = Encoding.UTF8; Console.OutputEncoding = new UTF8Encoding(false);
if (args.Length != 2 || args[0] != "--policy") { Console.Error.WriteLine("使用登录器启动本Host。"); return 2; }
var policy = Json95.Read<WorkspacePolicy>(File.ReadAllText(Path.GetFullPath(args[1])));
return await LauncherHostLoop95.RunAsync(new LauncherEngine95(policy), Console.In, Console.Out, Console.Error);
