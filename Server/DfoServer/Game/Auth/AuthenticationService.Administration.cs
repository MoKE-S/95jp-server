// 定级：一级（账号离线owner、凭据版本与提交结果）。
using DfoServer.Game.Accounts;

namespace DfoServer.Game.Auth;

internal enum AccountAdministrationStatus { Updated, Invalid, NotFound, Conflict, Online }
internal sealed record AccountAdministrationResult(AccountAdministrationStatus Status, AccountCredentialState? State = null);

public sealed partial class AuthenticationService
{
    internal AccountAdministrationResult UpdateNativeAccount(AccountOwners owners, string accountId, long expectedRevision,
        string? digest, bool? disabled)
    {
        if (!LoginCredentials.IsAccount(accountId) || expectedRevision < 0 || expectedRevision == long.MaxValue ||
            (digest is null) == (disabled is null) || digest is not null && !LoginCredentials.IsDigest(digest))
            return new(AccountAdministrationStatus.Invalid);
        string account = Normalize(accountId);
        var before = store.Find(account);
        if (before is null) return new(AccountAdministrationStatus.NotFound);
        if (before.Revision != expectedRevision) return new(AccountAdministrationStatus.Conflict);

        // 派生不占账号锁或SQLite writer；随后仍须在事务内CAS，不能用此快照覆盖新版本。
        var password = digest is null ? null : Derive(digest.ToLowerInvariant());
        if (!owners.TryAcquire(account, () => { }, DuplicateLoginPolicy.Reject, out var acquired, out _))
            return new(AccountAdministrationStatus.Online);
        using var owner = acquired!;
        try
        {
            return owner.Execute(() => store.TryUpdate(account, expectedRevision, password, disabled) is { } committed
                ? new AccountAdministrationResult(AccountAdministrationStatus.Updated, committed)
                : new AccountAdministrationResult(AccountAdministrationStatus.Conflict));
        }
        catch (InvalidOperationException) when (!owner.IsCurrent)
        {
            // 登录可能在取得离线lease后接管；只拒绝本次，不能改用后来者的owner提交。
            return new(AccountAdministrationStatus.Online);
        }
    }
}
