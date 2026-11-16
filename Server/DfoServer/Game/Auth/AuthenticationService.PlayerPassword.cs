// 定级：一级（玩家原密码证明、离线owner与凭据版本CAS）。
using System.Security.Cryptography;
using DfoServer.Game.Accounts;

namespace DfoServer.Game.Auth;

internal enum PlayerPasswordChangeStatus { Changed, InvalidCredentials, Disabled, Online, Conflict }

public sealed partial class AuthenticationService
{
    internal PlayerPasswordChangeStatus ChangeNativePassword(AccountOwners owners, string accountId,
        string currentDigest, string newDigest)
    {
        if (!LoginCredentials.IsAccount(accountId) || !LoginCredentials.IsDigest(currentDigest) ||
            !LoginCredentials.IsDigest(newDigest)) return PlayerPasswordChangeStatus.InvalidCredentials;
        string account = Normalize(accountId);
        var before = store.Find(account);
        if (before is null || !CryptographicOperations.FixedTimeEquals(before.Password.Hash.AsSpan(),
            Hash(currentDigest.ToLowerInvariant(), before.Password.Salt.AsSpan(), before.Password.Iterations)))
            return PlayerPasswordChangeStatus.InvalidCredentials;
        if (before.Disabled) return PlayerPasswordChangeStatus.Disabled;
        // 耗时派生在owner锁/数据库writer外；随后必须CAS同一原凭据快照。
        var next = Derive(newDigest.ToLowerInvariant());
        if (!owners.TryAcquire(account, () => { }, DuplicateLoginPolicy.Reject, out var acquired, out _))
            return PlayerPasswordChangeStatus.Online;
        using var owner = acquired!;
        try
        {
            return owner.Execute(() => store.TryUpdate(account, before.Revision, next, null) is not null
                ? PlayerPasswordChangeStatus.Changed : PlayerPasswordChangeStatus.Conflict);
        }
        catch (InvalidOperationException) when (!owner.IsCurrent)
        { return PlayerPasswordChangeStatus.Online; }
    }
}
