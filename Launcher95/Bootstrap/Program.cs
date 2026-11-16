// 定级：一级（私有缓存写入边界、在用版本保护及启动收尾）。
using System;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Forms;

static class Bootstrap
{
    static string CacheRoot { get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MoJie95", "Launcher", "cache"); } }
    static string Current { get { return Path.Combine(CacheRoot, PackageIdentity.Hash); } }
    static readonly Regex CacheName = new Regex("^[0-9a-f]{64}$");

    [STAThread]
    static int Main(string[] args)
    {
        try
        {
            Directory.CreateDirectory(CacheRoot);
            bool created;
            using (var mutex = new Mutex(false, @"Local\MoJie95LauncherCache", out created))
            {
                bool locked = false;
                try
                {
                    try { locked = mutex.WaitOne(TimeSpan.FromSeconds(45)); }
                    catch (AbandonedMutexException) { locked = true; }
                    if (!locked) throw new IOException("另一个登录器正在准备，请稍后再打开。");
                    bool extracted = Prepare();
                    using (var lease = new FileStream(Path.Combine(Current, ".lease"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.ReadWrite))
                    {
                        File.WriteAllText(Path.Combine(Current, ".last-use"), DateTime.UtcNow.ToString("O"));
                        try { Clean(); }
                        catch (Exception ex) { if (!(ex is IOException) && !(ex is UnauthorizedAccessException)) throw; }
                        mutex.ReleaseMutex(); locked = false;
                        if (args.Length == 2 && args[0] == "--prepare-only")
                        {
                            File.WriteAllText(args[1], "{\"extracted\":" + (extracted ? "true" : "false") +
                                ",\"cache\":\"" + Current.Replace("\\", "\\\\") + "\",\"package\":\"" + PackageIdentity.Hash + "\"}", new UTF8Encoding(false));
                            return 0;
                        }
                        var start = new ProcessStartInfo(Path.Combine(Current, "Dfo95.Launcher.exe"))
                        { WorkingDirectory = Current, UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden,
                            Arguments = "--launcher-origin \"" + Assembly.GetExecutingAssembly().Location + "\"" };
                        using (var process = Process.Start(start))
                        {
                            if (process == null) throw new IOException("登录器未能启动，请重试。");
                            process.WaitForExit();
                            return process.ExitCode;
                        }
                    }
                }
                finally { if (locked) mutex.ReleaseMutex(); }
            }
        }
        catch (Exception ex)
        {
            if (args.Length == 2 && args[0] == "--prepare-only") { File.WriteAllText(args[1], ex.GetType().Name + ": " + ex.Message); return 1; }
            MessageBox.Show("登录器准备未完成，可重试。\n" + ex.Message, "魔界大战", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return 1;
        }
    }
    static bool Ready()
    {
        string marker = Path.Combine(Current, ".complete");
        string files = Path.Combine(Current, ".payload-files");
        if (!File.Exists(marker) || File.ReadAllText(marker) != PackageIdentity.Hash || !File.Exists(files)) return false;
        foreach (string member in File.ReadAllLines(files))
        {
            string path = Path.GetFullPath(Path.Combine(Current, member));
            if (!path.StartsWith(Current + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) || !File.Exists(path)) return false;
        }
        return File.Exists(Path.Combine(Current, "Dfo95.Launcher.exe")) && File.Exists(Path.Combine(Current, "Dfo95.Launcher.Host.exe"));
    }
    static bool Prepare()
    {
        if (Ready()) return false;
        if (Directory.Exists(Current))
        {
            if (InUse(Current)) throw new IOException("当前版本仍在使用，请先正常退出登录器后重试。");
            SafeDelete(Current);
        }
        string stage = Path.Combine(CacheRoot, PackageIdentity.Hash + ".partial-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(stage);
        try
        {
            using (var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("LauncherPayload.zip"))
            using (var zip = new ZipArchive(stream, ZipArchiveMode.Read))
            {
                var files = new System.Collections.Generic.List<string>();
                foreach (var entry in zip.Entries)
                {
                    string target = Path.GetFullPath(Path.Combine(stage, entry.FullName));
                    if (!target.StartsWith(stage + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException("程序包成员路径无效。");
                    if (entry.FullName.EndsWith("/")) { Directory.CreateDirectory(target); continue; }
                    Directory.CreateDirectory(Path.GetDirectoryName(target));
                    using (var input = entry.Open())
                    using (var output = File.Create(target)) input.CopyTo(output);
                    files.Add(entry.FullName);
                }
                File.WriteAllLines(Path.Combine(stage, ".payload-files"), files.ToArray());
            }
            File.WriteAllText(Path.Combine(stage, ".complete"), PackageIdentity.Hash);
            Directory.Move(stage, Current);
            return true;
        }
        finally { if (Directory.Exists(stage)) SafeDelete(stage); }
    }
    static bool InUse(string directory)
    {
        try { using (var lease = new FileStream(Path.Combine(directory, ".lease"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None)) { } }
        catch (IOException) { return true; }
        // WPF异常退出时Host可继续保护游戏，不把外层退出误认为所有子进程退出。
        foreach (string name in new[] { "Dfo95.Launcher", "Dfo95.Launcher.Host" })
            foreach (var process in Process.GetProcessesByName(name))
                using (process)
                {
                    try
                    {
                        var module = process.MainModule;
                        if (module == null) return true;
                        string executable = module.FileName;
                        if (executable.StartsWith(directory + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) return true;
                    }
                    catch (Exception ex)
                    { if (ex is System.ComponentModel.Win32Exception || ex is InvalidOperationException) return true; throw; }
                }
        return false;
    }
    static void Clean()
    {
        var versions = new DirectoryInfo(CacheRoot).GetDirectories()
            .Where(x => CacheName.IsMatch(x.Name) && File.Exists(Path.Combine(x.FullName, ".complete")))
            .OrderByDescending(x => File.Exists(Path.Combine(x.FullName, ".last-use")) ? File.GetLastWriteTimeUtc(Path.Combine(x.FullName, ".last-use")) : x.LastWriteTimeUtc).ToArray();
        int retained = 0;
        foreach (var folder in versions)
        {
            if (folder.FullName.Equals(Current, StringComparison.OrdinalIgnoreCase)) continue;
            if (retained++ == 0) continue;
            try { if (!InUse(folder.FullName)) SafeDelete(folder.FullName); }
            catch (Exception ex) { if (!(ex is IOException) && !(ex is UnauthorizedAccessException)) throw; }
        }
        foreach (var folder in new DirectoryInfo(CacheRoot).GetDirectories())
            if (Regex.IsMatch(folder.Name, "^[0-9a-f]{64}\\.partial-[0-9a-f]{32}$"))
                try { SafeDelete(folder.FullName); } catch (Exception ex) { if (!(ex is IOException) && !(ex is UnauthorizedAccessException)) throw; }
    }
    static void SafeDelete(string directory)
    {
        string root = Path.GetFullPath(CacheRoot).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        string target = Path.GetFullPath(directory);
        if (!target.StartsWith(root, StringComparison.OrdinalIgnoreCase) || Directory.GetParent(target).FullName + Path.DirectorySeparatorChar != root)
            throw new InvalidDataException("缓存清理范围无效。");
        if ((File.GetAttributes(target) & FileAttributes.ReparsePoint) != 0) throw new IOException("缓存目录需要检查，请重新选择普通目录。");
        Directory.Delete(target, true);
    }
}
