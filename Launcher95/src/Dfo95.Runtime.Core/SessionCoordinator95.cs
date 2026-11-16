// Level 1: serialized ownership transitions. Public operations consume incoming leases.
namespace Dfo95.Runtime.Core;

/// <summary>
/// One instance for one client directory. No timer unlock and no implicit Dispose of a live session.
/// Adapters execute synchronously; process notifications are hints, never proof of exit.
/// </summary>
public sealed class SessionCoordinator95
{
    private sealed class Active(Claim95 record, IChild95 child, IDisplayLease95 lease, bool created)
    {
        public Claim95 Record = record;
        public readonly List<Claim95> KnownRecords = [record];
        public readonly IChild95 Child = child;
        public readonly IDisplayLease95 Lease = lease;
        public readonly bool CreatedByUs = created;
        public bool ExitConfirmed;
        public bool Released;
    }
    private readonly object _gate = new();
    private readonly ISessionStore95 _store;
    private readonly IProcessBoundary95 _processes;
    private readonly ProcessIdentity95 _owner;
    private readonly string _executablePath;
    private readonly Action<string> _log;
    private Active? _active;
    private SessionState95 _state;
    public SessionCoordinator95(ISessionStore95 store, IProcessBoundary95 processes, ProcessIdentity95 owner, string executablePath, Action<string>? log = null)
    {
        if (!owner.IsValid) throw new ArgumentException("owner_identity_invalid");
        (_store, _processes, _owner, _log) = (store, processes, owner, log ?? (_ => { }));
        _executablePath = Path95.Canonical(executablePath);
    }
    public SessionState95 State { get { lock (_gate) return _state; } }
    public Guid? CurrentAttempt { get { lock (_gate) return _active?.Record.Attempt; } }
    private SessionResult95 Result(bool ok, string code)
    {
        try { _log(code); } catch (Exception e) when (e is not OutOfMemoryException) { /* logging cannot change ownership */ }
        return new(ok, code, _state);
    }
    private static ChildState95 Probe(IChild95 child)
    {
        try { return child.Probe(); } catch (Exception e) when (e is not OutOfMemoryException) { return ChildState95.Unknown; }
    }
    private Presence95 Observe(ProcessIdentity95 identity)
    {
        try { return _processes.Observe(identity); } catch (Exception e) when (e is not OutOfMemoryException) { return Presence95.Unknown; }
    }
    private bool Compatible(IDisplayLease95 lease) => lease.IsHeld && lease.Identity.Mode is ("native" or "wide") &&
        Path95.Hex64(lease.Identity.ManifestSha256) && Path95.Same(lease.Identity.ClientDirectory, _store.ClientDirectory);

    public SessionResult95 Start(IDisplayLease95 lease)
    {
        lock (_gate)
        {
            if (_active is not null)
            {
                // Reusing our active lease is an API mistake; never dispose it as a rejected new request.
                if (!ReferenceEquals(_active.Lease, lease)) lease.Dispose();
                return Result(false, "session_in_progress");
            }
            try
            {
                if (!Compatible(lease)) { lease.Dispose(); return Result(false, "display_lease_invalid"); }
                using var scope = _store.OpenScope();
                var existing = scope.Read();
                if (existing.Kind == ReadKind95.Unreadable) { lease.Dispose(); return Result(false, "claim_unreadable_retry"); }
                if (existing.Kind == ReadKind95.Found)
                {
                    var presence = Observe(existing.Record!.Child);
                    if (presence is not (Presence95.Gone or Presence95.DifferentIdentity))
                    {
                        lease.Dispose();
                        return Result(false, presence == Presence95.Unknown ? "existing_child_unknown" : "existing_child_requires_reconcile");
                    }
                    if (!scope.ClearIfSame(existing.Record)) { lease.Dispose(); return Result(false, "stale_claim_cleanup_retry"); }
                }
                _state = SessionState95.Starting;
                var attempt = Guid.NewGuid();
                Spawn95 spawn;
                try { spawn = _processes.CreateSuspended(new(lease.Identity, attempt, _executablePath)); }
                catch (Exception e) when (e is not OutOfMemoryException)
                {
                    // Interface contract: throwing without a returned child guarantees no created process.
                    lease.Dispose(); _state = SessionState95.Idle;
                    return Result(false, "create_failed_no_child");
                }
                if (spawn.Child is null)
                {
                    lease.Dispose(); _state = SessionState95.Idle;
                    return Result(false, "create_failed_no_child");
                }
                // Retain the captured handle BEFORE querying identity: a query error must not leak a child.
                var active = new Active(new(1, attempt, new(0, 0, _executablePath), _owner, lease.Identity), spawn.Child, lease, created: true);
                _active = active;
                var claim = new Claim95(1, attempt, spawn.Child.Identity, _owner, lease.Identity);
                active.Record = claim; active.KnownRecords.Clear(); active.KnownRecords.Add(claim);
                if (!claim.IsValid || !Path95.Same(claim.Child.ExePath, _executablePath) || spawn.Error is not null)
                    return Cleanup(active, scope, "create_after_child_failed");
                if (Probe(active.Child) != ChildState95.Alive) return Cleanup(active, scope, "child_not_alive_before_claim");
                if (!scope.ReplaceAndConfirm(null, claim)) return Cleanup(active, scope, "claim_not_confirmed");
                _state = SessionState95.Claimed;
                if (Probe(active.Child) != ChildState95.Alive) return Cleanup(active, scope, "child_not_alive_before_resume");
                Resume95 resumed;
                try { resumed = active.Child.Resume(); }
                catch (Exception e) when (e is not OutOfMemoryException) { resumed = Resume95.Unknown; }
                if (resumed != Resume95.Resumed) return Cleanup(active, scope, "resume_failed");
                if (Probe(active.Child) == ChildState95.Exited) return Cleanup(active, scope, "child_exited_during_launch");
                _state = SessionState95.Resumed;
                return Result(true, "main_thread_resumed_only");
            }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                if (_active is not null)
                {
                    // Scope/readback error after creation is never equivalent to no child.
                    _state = SessionState95.CleanupPending;
                    return Result(false, "post_create_error_cleanup_pending");
                }
                lease.Dispose(); _state = SessionState95.Idle;
                return Result(false, "pre_create_error_retry");
            }
        }
    }

    private SessionResult95 Cleanup(Active active, ISessionScope95 scope, string reason)
    {
        _state = SessionState95.CleanupPending;
        if (!active.ExitConfirmed)
        {
            if (Probe(active.Child) == ChildState95.Exited) active.ExitConfirmed = true;
            else
            {
                // Freshly created handles prove our child even if its claim write failed.
                // For an adopted child, retain it on a conflicting/unreadable ownership record.
                if (!active.CreatedByUs)
                {
                    var read = scope.Read();
                    if (read.Kind != ReadKind95.Found || !active.KnownRecords.Any(x => x.Same(read.Record!)))
                        return Result(false, "recovery_ownership_unknown");
                }
                try { active.ExitConfirmed = active.Child.TerminateAndConfirmExit(); }
                catch (Exception e) when (e is not OutOfMemoryException) { active.ExitConfirmed = false; }
            }
        }
        return active.ExitConfirmed ? FinishExit(active, scope, reason) : Result(false, "exit_unconfirmed_retain_lease");
    }
    private SessionResult95 FinishExit(Active active, ISessionScope95 scope, string reason)
    {
        // Reached only with captured-handle exit confirmation, never just a timeout or notification.
        bool cleared;
        try
        {
            var read = scope.Read();
            cleared = read.Kind == ReadKind95.Missing ||
                (read.Kind == ReadKind95.Found &&
                 (active.KnownRecords.FirstOrDefault(x => x.Same(read.Record!)) is { } expected
                     ? scope.ClearIfSame(expected)
                     : true)); // A foreign record is preserved, not deleted as our cleanup.
        }
        catch (Exception e) when (e is not OutOfMemoryException) { cleared = false; }
        if (!active.Released)
        {
            active.Lease.Dispose(); active.Child.Dispose(); active.Released = true;
        }
        if (!cleared)
        {
            _state = SessionState95.RecordCleanupPending;
            return Result(false, "exited_record_cleanup_retry");
        }
        _active = null; _state = SessionState95.Idle;
        return Result(false, reason);
    }
    public SessionResult95 Stop()
    {
        lock (_gate)
        {
            if (_active is null) return Result(true, "no_owned_child");
            try
            {
                using var scope = _store.OpenScope();
                var result = Cleanup(_active, scope, "owned_child_exited");
                return _active is null ? Result(true, "owned_child_exited") : result;
            }
            catch (Exception e) when (e is not OutOfMemoryException) { return Result(false, "cleanup_retry"); }
        }
    }
    public SessionResult95 NotifyExited(Guid attempt, IChild95 process)
    {
        lock (_gate)
        {
            if (_active is null || _active.Record.Attempt != attempt || !ReferenceEquals(process, _active.Child))
                return Result(false, "stale_exit_hint_ignored");
            if (_state is SessionState95.Starting or SessionState95.Claimed)
                return Result(false, "exit_hint_deferred_to_start_probe");
            if (Probe(process) != ChildState95.Exited) return Result(false, "exit_hint_not_confirmed");
            _active.ExitConfirmed = true;
            return Reconcile();
        }
    }
    public SessionResult95 Reconcile()
    {
        lock (_gate)
        {
            try
            {
                using var scope = _store.OpenScope();
                if (_active is { } active)
                {
                    if (!active.ExitConfirmed && Probe(active.Child) == ChildState95.Exited) active.ExitConfirmed = true;
                    if (active.ExitConfirmed) return FinishExit(active, scope, "exit_reconciled");
                    if (_state == SessionState95.RecoveryClaimPending)
                    {
                        var read = scope.Read();
                        if (read.Kind == ReadKind95.Found && active.KnownRecords.FirstOrDefault(x => x.Same(read.Record!)) is { } old &&
                            scope.ReplaceAndConfirm(old, active.Record))
                        { _state = SessionState95.RecoveredPhaseUnknown; return Result(true, "recovered_phase_unknown"); }
                    }
                    return Result(false, "owned_child_retained");
                }
                var current = scope.Read();
                if (current.Kind == ReadKind95.Missing) return Result(true, "no_claim");
                if (current.Kind == ReadKind95.Unreadable) return Result(false, "claim_unreadable_retry");
                var found = current.Record!;
                var child = Observe(found.Child);
                if (child is Presence95.Gone or Presence95.DifferentIdentity)
                    return Result(scope.ClearIfSame(found), "stale_claim_checked");
                if (child == Presence95.Unknown) return Result(false, "existing_child_unknown");
                var owner = Observe(found.Owner);
                return Result(false, owner switch {
                    Presence95.MatchingAlive => "foreign_owner_alive",
                    Presence95.Unknown => "owner_unknown",
                    _ => "orphan_requires_matching_lease" });
            }
            catch (Exception e) when (e is not OutOfMemoryException) { return Result(false, "reconcile_retry"); }
        }
    }

    public SessionResult95 Recover(IDisplayLease95 lease)
    {
        lock (_gate)
        {
            if (_active is not null)
            {
                if (!ReferenceEquals(_active.Lease, lease)) lease.Dispose();
                return Result(false, "session_in_progress");
            }
            try
            {
                if (!Compatible(lease)) { lease.Dispose(); return Result(false, "display_lease_invalid"); }
                using var scope = _store.OpenScope();
                var read = scope.Read();
                if (read.Kind != ReadKind95.Found) { lease.Dispose(); return Result(false, "recovery_record_unavailable"); }
                var old = read.Record!;
                if (!Path95.Same(old.Child.ExePath, _executablePath))
                { lease.Dispose(); return Result(false, "recovery_executable_mismatch"); }
                if (!Path95.SameDisplay(old.Display, lease.Identity)) { lease.Dispose(); return Result(false, "recovery_display_mismatch"); }
                var child = Observe(old.Child);
                var owner = Observe(old.Owner);
                if (child != Presence95.MatchingAlive || owner is Presence95.MatchingAlive or Presence95.Unknown)
                { lease.Dispose(); return Result(false, "recovery_identity_unconfirmed"); }
                var handle = _processes.AttachExact(old.Child);
                if (handle is null) { lease.Dispose(); return Result(false, "recovery_attach_retry"); }
                bool identityMatches;
                try { identityMatches = handle.Identity.Same(old.Child); }
                catch (Exception e) when (e is not OutOfMemoryException) { identityMatches = false; }
                if (!identityMatches)
                { handle.Dispose(); lease.Dispose(); return Result(false, "recovery_handle_mismatch"); }
                var claim = old with { Owner = _owner };
                var active = new Active(claim, handle, lease, created: false);
                active.KnownRecords.Add(old);
                _active = active; _state = SessionState95.RecoveryClaimPending;
                if (Probe(handle) == ChildState95.Exited)
                { active.ExitConfirmed = true; return FinishExit(active, scope, "recovery_child_exited"); }
                if (!scope.ReplaceAndConfirm(old, claim)) return Result(false, "recovery_claim_retry_retain_lease");
                _state = SessionState95.RecoveredPhaseUnknown;
                return Result(true, "recovered_phase_unknown");
            }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                if (_active is not null) return Result(false, "recovery_claim_retry_retain_lease");
                lease.Dispose(); return Result(false, "recovery_retry");
            }
        }
    }
}
