// Level 1: captured handles, suspended launch, explicit desktop environment and private job lifecycle.
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using Dfo95.Runtime.Core;
using Microsoft.Win32.SafeHandles;

[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("Dfo95.Runtime.Windows.Tests")]
namespace Dfo95.Runtime.Windows;

internal enum LaunchStage95 { Captured, Assigned, IdentityCaptured, BeforeResume }
public sealed record WindowsLaunchReceipt95(string Api, bool SameUser, uint DesktopSessionId, string DesktopUserSidSha256,
    uint Flags, bool JobAssigned, int? Pid, string? FailureStage, int? Win32Error);

public sealed class WindowsProcessBoundary95 : IProcessBoundary95
{
    private readonly string _executable, _directory;
    private readonly string[] _arguments;
    private readonly int? _webPort;
    private readonly bool _hideConsole;
    internal Action<LaunchStage95>? Fault;
    internal bool ForceTokenApiForTests;
    public WindowsLaunchReceipt95? LastReceipt { get; private set; }
    public IChild95? LastCreatedChild { get; private set; }
    public WindowsProcessBoundary95(string executable, string directory, IEnumerable<string> arguments, int? webPort = null, bool hideConsole = false)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        _executable = Path95.Canonical(executable); _directory = Path95.Canonical(directory); _arguments = arguments.ToArray();
        if (_arguments.Any(x => x is null || x.Contains('\0')) || webPort is < 1 or > 65535) throw new ArgumentException("launch_plan_invalid");
        (_webPort, _hideConsole) = (webPort, hideConsole);
    }
    public static string Quote(string value)
    {
        if (value.Contains('\0')) throw new ArgumentException("argument_contains_nul");
        var text = new StringBuilder("\""); var slash = 0;
        foreach (var c in value)
        {
            if (c == '\\') { slash++; continue; }
            if (c == '"') { text.Append('\\', slash * 2 + 1).Append(c); slash = 0; continue; }
            text.Append('\\', slash).Append(c); slash = 0;
        }
        return text.Append('\\', slash * 2).Append('"').ToString();
    }
    internal static KernelHandle95 NewJob()
    {
        var job = Native95.CreateJobObject(0, null);
        if (job.IsInvalid) { var code = Marshal.GetLastWin32Error(); job.Dispose(); throw new Win32Exception(code); }
        var limits = new Native95.ExtendedLimits { Basic = new() { Flags = 0x2000 } };
        if (!Native95.SetInformationJobObject(job, 9, ref limits, (uint)Marshal.SizeOf<Native95.ExtendedLimits>()))
        { var code = Marshal.GetLastWin32Error(); job.Dispose(); throw new Win32Exception(code); }
        return job;
    }
    public Spawn95 CreateSuspended(SpawnSpec95 spec)
    {
        LastCreatedChild = null; LastReceipt = null;
        if (!Path95.Same(spec.ExecutablePath, _executable) || !Path95.Same(spec.Display.ClientDirectory, _directory)) return new(null, "launch_plan_mismatch");
        WindowsChild95? child = null; KernelHandle95? job = null;
        nint environment = 0; string stage = "desktop";
        try
        {
            if (!File.Exists(_executable) || !Directory.Exists(_directory)) return new(null, "launch_input_missing");
            using var desktop = DesktopEnvironment95.Capture();
            var tokenApi = !desktop.SameUser || ForceTokenApiForTests;
            var flags = Native95.SuspendedUnicode | (_hideConsole ? Native95.NoWindow : 0);
            LastReceipt = new(tokenApi ? "CreateProcessWithTokenW" : "CreateProcessW", desktop.SameUser, desktop.SessionId,
                desktop.UserSidSha256, flags, false, null, null, null);
            environment = Marshal.StringToHGlobalUni(desktop.BuildBlock(spec.NativeSessionMarker, _webPort));
            stage = "create-job"; job = NewJob();
            var startup = new Native95.StartupInfo { Size = (uint)Marshal.SizeOf<Native95.StartupInfo>(), Desktop = "winsta0\\default", Flags = _hideConsole ? 1u : 0u, Show = 0 };
            var command = new StringBuilder(string.Join(' ', new[] { _executable }.Concat(_arguments).Select(Quote)));
            stage = "create-suspended";
            var created = tokenApi
                ? Native95.CreateProcessWithToken(desktop.Token, 0, _executable, command, flags, environment, _directory, ref startup, out var pi)
                : Native95.CreateProcess(_executable, command, 0, 0, false, flags, environment, _directory, ref startup, out pi);
            if (!created) throw new Win32Exception(Marshal.GetLastWin32Error());
            // Capture both returned handles before ANY post-creation operation which may fail.
            child = new(new SafeProcessHandle(pi.Process, true), new KernelHandle95(pi.Thread), job, Fault);
            job = null; LastCreatedChild = child;
            LastReceipt = LastReceipt with { Pid = checked((int)pi.Pid) };
            stage = "captured"; Fault?.Invoke(LaunchStage95.Captured);
            stage = "assign-job"; child.AssignJob();
            LastReceipt = LastReceipt with { JobAssigned = true };
            Fault?.Invoke(LaunchStage95.Assigned);
            stage = "capture-identity"; var identity = child.Identity;
            if (!Path95.Same(identity.ExePath, _executable)) throw new InvalidOperationException("created_image_mismatch");
            if (!Native95.ProcessIdToSessionId((uint)identity.Pid, out var session) || session != desktop.SessionId ||
                child.UserSidHash() != desktop.UserSidSha256) throw new InvalidOperationException("created_desktop_identity_mismatch");
            Fault?.Invoke(LaunchStage95.IdentityCaptured);
            return new(child);
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            if (LastReceipt is not null) LastReceipt = LastReceipt with { FailureStage = stage, Win32Error = e is Win32Exception w ? w.NativeErrorCode : null };
            return new(child, "windows_launch_failed:" + stage);
        }
        finally { if (environment != 0) Marshal.FreeHGlobal(environment); job?.Dispose(); }
    }
    public static ProcessIdentity95 CurrentIdentity()
    {
        using var handle = Native95.OpenProcess(Native95.Query | Native95.Sync, false, (uint)Environment.ProcessId);
        if (handle.IsInvalid) throw new Win32Exception(Marshal.GetLastWin32Error());
        return ReadIdentity(handle);
    }
    internal static ProcessIdentity95 ReadIdentity(SafeProcessHandle process)
    {
        var pid = Native95.GetProcessId(process);
        if (pid == 0 || !Native95.GetProcessTimes(process, out var created, out _, out _, out _)) throw new Win32Exception(Marshal.GetLastWin32Error());
        var text = new StringBuilder(32768); uint length = 32768;
        if (!Native95.QueryFullProcessImageName(process, 0, text, ref length)) throw new Win32Exception(Marshal.GetLastWin32Error());
        return new(checked((int)pid), DateTime.FromFileTimeUtc(created).Ticks, Path95.Canonical(text.ToString()));
    }
    public Presence95 Observe(ProcessIdentity95 expected)
    {
        if (!expected.IsValid) return Presence95.Unknown;
        using var handle = Native95.OpenProcess(Native95.Query | Native95.Sync, false, (uint)expected.Pid);
        if (handle.IsInvalid) return Marshal.GetLastWin32Error() == 87 ? Presence95.Gone : Presence95.Unknown;
        var wait = Native95.WaitForSingleObject(handle, 0);
        if (wait == 0) return Presence95.Gone;
        if (wait != 258) return Presence95.Unknown;
        try { return ReadIdentity(handle).Same(expected) ? Presence95.MatchingAlive : Presence95.DifferentIdentity; }
        catch (Exception e) when (e is Win32Exception or ArgumentException) { return Presence95.Unknown; }
    }
    public IChild95? AttachExact(ProcessIdentity95 expected)
    {
        if (!expected.IsValid) return null;
        var process = Native95.OpenProcess(Native95.Query | Native95.Sync | Native95.Terminate | Native95.SetQuota, false, (uint)expected.Pid);
        KernelHandle95? job = null; WindowsChild95? child = null;
        try
        {
            if (process.IsInvalid || Native95.WaitForSingleObject(process, 0) != 258 || !ReadIdentity(process).Same(expected)) return null;
            job = NewJob(); child = new(process, null, job, Fault); job = null;
            child.AssignJob(); return child;
        }
        catch (Exception e) when (e is not OutOfMemoryException) { return null; }
        finally
        {
            if (child is null) { process.Dispose(); job?.Dispose(); }
            else if (!child.Assigned) child.ReleaseUnassigned();
        }
    }
}

internal sealed class WindowsChild95(SafeProcessHandle process, KernelHandle95? thread, KernelHandle95 job, Action<LaunchStage95>? fault) : IChild95
{
    private readonly object _gate = new();
    private ProcessIdentity95? _identity;
    private KernelHandle95? _thread = thread;
    private bool _resumeAttempted, _disposed;
    internal bool Assigned { get; private set; }
    public ProcessIdentity95 Identity { get { lock (_gate) return _identity ??= WindowsProcessBoundary95.ReadIdentity(process); } }
    internal void AssignJob()
    {
        if (!Native95.AssignProcessToJobObject(job, process)) throw new Win32Exception(Marshal.GetLastWin32Error());
        Assigned = true;
    }
    internal bool ConfirmJobMembership() => Native95.IsProcessInJob(process, job, out var member) && member;
    internal string UserSidHash()
    {
        if (!Native95.OpenProcessToken(process.DangerousGetHandle(), 8, out var token)) throw new Win32Exception(Marshal.GetLastWin32Error());
        using (token) using (var user = new WindowsIdentity(token.DangerousGetHandle()))
            return DesktopEnvironment95.SidHash(user.User?.Value ?? throw new InvalidOperationException("child_user_unknown"));
    }
    internal bool JobEmpty() => Native95.QueryInformationJobObject(job, 1, out var accounting, (uint)Marshal.SizeOf<Native95.Accounting>(), 0)
        ? accounting.Active == 0 : throw new Win32Exception(Marshal.GetLastWin32Error());
    public ChildState95 Probe()
    {
        lock (_gate)
        {
            if (_disposed) return ChildState95.Unknown;
            var wait = Native95.WaitForSingleObject(process, 0);
            if (wait == 258) return ChildState95.Alive;
            if (wait != 0) return ChildState95.Unknown;
            try { return !Assigned || JobEmpty() ? ChildState95.Exited : ChildState95.Alive; }
            catch (Win32Exception) { return ChildState95.Unknown; }
        }
    }
    public Resume95 Resume()
    {
        lock (_gate)
        {
            if (_disposed || _resumeAttempted || _thread is null) return Resume95.Failed;
            _resumeAttempted = true; fault?.Invoke(LaunchStage95.BeforeResume);
            var count = Native95.ResumeThread(_thread);
            if (count != 1) return count == uint.MaxValue ? Resume95.Failed : Resume95.Unknown;
            _thread.Dispose(); _thread = null;
            return Resume95.Resumed;
        }
    }
    public bool TerminateAndConfirmExit()
    {
        lock (_gate)
        {
            if (_disposed) return false;
            if (Probe() == ChildState95.Exited) return true;
            if (Assigned) Native95.TerminateJobObject(job, 1); else Native95.TerminateProcess(process, 1);
            var watch = Stopwatch.StartNew();
            while (watch.ElapsedMilliseconds < 15000)
            {
                if (Probe() == ChildState95.Exited) return true;
                Thread.Sleep(20);
            }
            return false;
        }
    }
    internal void ReleaseUnassigned()
    {
        // Attach failed before owning a job: close lookup handles without terminating the foreign process.
        if (Assigned) throw new InvalidOperationException("assigned_child_requires_exit_confirmation");
        _thread?.Dispose(); process.Dispose(); job.Dispose(); _disposed = true;
    }
    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            if (Probe() != ChildState95.Exited) throw new InvalidOperationException("live_child_handles_retained");
            _thread?.Dispose(); process.Dispose(); job.Dispose(); _disposed = true;
        }
    }
}
