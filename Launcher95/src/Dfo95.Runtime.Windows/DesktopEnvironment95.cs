// Level 1: preserve the original desktop user's environment and select the explicit native launch API.
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Dfo95.Runtime.Windows;

public sealed class DesktopEnvironment95 : IDisposable
{
    internal SafeAccessTokenHandle Token { get; }
    private readonly nint _original;
    private bool _disposed;
    public bool SameUser { get; }
    public uint SessionId { get; }
    public string UserSidSha256 { get; }
    private DesktopEnvironment95(SafeAccessTokenHandle token, nint original, bool sameUser, uint sessionId, string userHash)
        => (Token, _original, SameUser, SessionId, UserSidSha256) = (token, original, sameUser, sessionId, userHash);
    internal static string SidHash(string sid) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sid)));
    public static DesktopEnvironment95 Capture()
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        var window = Native95.GetShellWindow();
        if (window == 0 || Native95.GetWindowThreadProcessId(window, out var shellPid) == 0) throw new InvalidOperationException("desktop_shell_unavailable");
        using var shell = Native95.OpenProcess(Native95.Query, false, shellPid);
        if (shell.IsInvalid) throw new Win32Exception(Marshal.GetLastWin32Error());
        if (!Native95.ProcessIdToSessionId(shellPid, out var session) || session != (uint)Process.GetCurrentProcess().SessionId)
            throw new InvalidOperationException("desktop_session_mismatch");
        if (!Native95.OpenProcessToken(shell.DangerousGetHandle(), 0xA, out var source)) throw new Win32Exception(Marshal.GetLastWin32Error());
        using (source)
        {
            if (!Native95.DuplicateTokenEx(source, 0xB, 0, 2, 1, out var token)) throw new Win32Exception(Marshal.GetLastWin32Error());
            nint environment = 0;
            try
            {
                using var desktop = new WindowsIdentity(token.DangerousGetHandle());
                using var current = WindowsIdentity.GetCurrent();
                if (desktop.User is null || current.User is null) throw new InvalidOperationException("desktop_user_unknown");
                if (!Native95.CreateEnvironmentBlock(out environment, token, false)) throw new Win32Exception(Marshal.GetLastWin32Error());
                return new(token, environment, desktop.User.Equals(current.User), session, SidHash(desktop.User.Value));
            }
            catch { if (environment != 0) Native95.DestroyEnvironmentBlock(environment); token.Dispose(); throw; }
        }
    }
    internal SortedDictionary<string, string> Entries()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var entries = new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (var cursor = _original; Marshal.ReadInt16(cursor) != 0;)
        {
            var entry = Marshal.PtrToStringUni(cursor)!;
            var separator = entry.IndexOf('=', entry[0] == '=' ? 1 : 0);
            if (separator < 1) throw new InvalidDataException("desktop_environment_invalid");
            entries[entry[..separator]] = entry[(separator + 1)..];
            cursor += (entry.Length + 1) * 2;
        }
        return entries;
    }
    public string BuildBlock(string session, int? webPort = null, bool maintenance = false) =>
        BuildBlock(Entries(), session, webPort, maintenance);
    public static string BuildBlock(IEnumerable<KeyValuePair<string, string>> desktopEntries, string session, int? webPort = null, bool maintenance = false)
    {
        if (!Guid.TryParseExact(session, "N", out _) || webPort is < 1 or > 65535) throw new ArgumentException("launch_environment_invalid");
        var entries = new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in desktopEntries)
        {
            if (string.IsNullOrEmpty(item.Key) || item.Key.Contains('\0') || item.Value.Contains('\0')) throw new ArgumentException("environment_entry_invalid");
            entries[item.Key] = item.Value;
        }
        foreach (var key in new[] { "S5A9_LAUNCHER_SESSION", "S5A9_ALLOW_DIRECT_LAUNCH", "S5A9_MAINTENANCE_PLUGINS", "S5A9_CLIENT_WEB_PORT" }) entries.Remove(key);
        entries["S5A9_LAUNCHER_SESSION"] = session;
        entries["S5A9_MAINTENANCE_PLUGINS"] = maintenance ? "1" : "0";
        if (webPort is { } port) entries["S5A9_CLIENT_WEB_PORT"] = port.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return string.Join('\0', entries.Select(x => x.Key + "=" + x.Value)) + "\0\0";
    }
    public void Dispose() { if (_disposed) return; Native95.DestroyEnvironmentBlock(_original); Token.Dispose(); _disposed = true; }
}
