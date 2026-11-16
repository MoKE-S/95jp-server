// Level 1: process identity, owner and attempt boundaries; no native launch adapter is supplied.
namespace Dfo95.Runtime.Core;

public sealed record ProcessIdentity95(int Pid, long CreatedUtcTicks, string ExePath)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsValid => Pid > 0 && CreatedUtcTicks > 0 && CreatedUtcTicks <= DateTime.MaxValue.Ticks &&
                           !string.IsNullOrWhiteSpace(ExePath) && Path.IsPathFullyQualified(ExePath);
    public bool Same(ProcessIdentity95 other) => Pid == other.Pid && CreatedUtcTicks == other.CreatedUtcTicks && Path95.Same(ExePath, other.ExePath);
}
public sealed record Claim95(int Schema, Guid Attempt, ProcessIdentity95 Child, ProcessIdentity95 Owner, DisplayIdentity95 Display)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsValid => Schema == 1 && Attempt != Guid.Empty && Child is { IsValid: true } && Owner is { IsValid: true } &&
        Display is not null && !string.IsNullOrWhiteSpace(Display.ClientDirectory) && Path.IsPathFullyQualified(Display.ClientDirectory) &&
        Display.Mode is ("native" or "wide") && Path95.Hex64(Display.ManifestSha256);
    public bool Same(Claim95 other) => Schema == other.Schema && Attempt == other.Attempt && Child.Same(other.Child) &&
        Owner.Same(other.Owner) && Path95.SameDisplay(Display, other.Display);
}

public enum Presence95 { MatchingAlive, Gone, DifferentIdentity, Unknown }
public enum ChildState95 { Alive, Exited, Unknown }
public enum Resume95 { Resumed, Failed, Unknown }
public enum ReadKind95 { Missing, Found, Unreadable }
public sealed record ClaimRead95(ReadKind95 Kind, Claim95? Record = null);

public interface ISessionScope95 : IDisposable
{
    ClaimRead95 Read();
    // Caller holds the exclusive scope. A false result may have written bytes: it is not proof of absence.
    bool ReplaceAndConfirm(Claim95? expected, Claim95 next);
    bool ClearIfSame(Claim95 expected);
}
public interface ISessionStore95
{
    string ClientDirectory { get; }
    ISessionScope95 OpenScope();
}
public interface IChild95 : IDisposable
{
    ProcessIdentity95 Identity { get; }
    ChildState95 Probe();
    Resume95 Resume();
    // Must operate on this captured process handle, never on a fresh PID lookup.
    bool TerminateAndConfirmExit();
}
public sealed class SpawnSpec95(DisplayIdentity95 display, Guid attempt, string executablePath)
{
    public DisplayIdentity95 Display { get; } = display;
    public Guid Attempt { get; } = attempt;
    public string ExecutablePath { get; } = executablePath;
    public string NativeSessionMarker => Attempt.ToString("N");
    public override string ToString() => "SpawnSpec95(<private-session>)";
}
// If creation succeeded before a later operation failed, Child MUST be returned with Error set.
// Throw/no-child means the adapter guarantees no process was created. The future Win32 adapter must honor this.
public sealed record Spawn95(IChild95? Child, string? Error = null);
public interface IProcessBoundary95
{
    Spawn95 CreateSuspended(SpawnSpec95 spec);
    Presence95 Observe(ProcessIdentity95 expected);
    IChild95? AttachExact(ProcessIdentity95 expected);
}
public enum SessionState95 { Idle, Starting, Claimed, Resumed, RecoveredPhaseUnknown, RecoveryClaimPending, CleanupPending, RecordCleanupPending }
public sealed record SessionResult95(bool Ok, string Code, SessionState95 State);
