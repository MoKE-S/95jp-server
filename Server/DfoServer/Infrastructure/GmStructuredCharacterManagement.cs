// 定级：一级（离线账号owner、角色ID及存储事务）。占用拒绝不接管在线会话，可退出后重试。
using DfoServer.Game.Accounts;
using DfoServer.Game.Characters;
using DfoServer.Game.Dungeons;
using DfoServer.Persistence;

namespace DfoServer.Infrastructure;
internal sealed class GmStructuredCharacterManagement(CharacterRepository repository, AccountOwners owners,
    CharacterProgressReset? progress, TimeProvider clock)
{
    internal object Write(string operation, string account, string name, int characterId, long value)
    {
        if (operation is not ("contract" or "gold-card" or "sync-skills") || value < 0 ||
            operation == "contract" && value > int.MaxValue || operation == "gold-card" && value > 3650 ||
            operation == "sync-skills" && value != 0) throw new ArgumentException("角色管理动作或参数无效");
        if (!owners.TryAcquire(account, static () => { }, DuplicateLoginPolicy.Reject, out var acquired, out _))
            throw new InvalidOperationException("账号正在使用，请退出账号后重试");
        using var owner = acquired!;
        return owner.Execute(() =>
        {
            var role = repository.ListRoster(owner).SingleOrDefault(row => row.Id == characterId && row.Name == name)
                ?? throw new InvalidOperationException("角色身份已变化，请重新读取");
            var character = repository.LoadCharacter(owner, role.Slot);
            if (operation == "gold-card")
            {
                long expires = value == 0 ? 0 : clock.GetUtcNow().AddDays(value).ToUnixTimeSeconds();
                var actual = repository.SetCardMembership(owner, name, CardMembershipKind.GoldCard, expires);
                return (object)new { account, name, characterId, expires, actual.GoldCardUsed };
            }
            var updated = operation == "contract"
                ? repository.UpdateProgress(owner, new(CharacterProgressField.ExpertContract, account, name, checked((int)value), 0))
                : repository.ResetProgress(owner, (progress ?? throw new InvalidOperationException("技能资源未装配")).Prepare(character,
                    new(CharacterProgressField.Grow, account, name, character.GrowType, 0)));
            return (object)new { account, name, characterId = updated.Id, revision = updated.Revision, operation };
        });
    }
}
