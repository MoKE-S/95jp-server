using System.Globalization;
using DfoServer.Game.Accounts;
using DfoServer.Game.Characters;
using DfoServer.Game.Session;
using DfoServer.GameWorld.Characters;

namespace DfoServer.Development;

internal static partial class DevelopmentGm
{
    static string ExecuteProficiency(ICharacterRepository repository, AccountOwners owners, GameSession? live, DevelopmentRequest request)
    {
        if (request.Args.Length is not (1 or 2) ||
            !ushort.TryParse(request.Args[0], NumberStyles.None, CultureInfo.InvariantCulture, out ushort id) || id == 0)
            throw new InvalidDataException("用法：proficiency <角色名> <角色ID> [等级0–289]");
        uint level = 0;
        bool write = request.Args.Length == 2;
        if (write && (!uint.TryParse(request.Args[1], NumberStyles.None, CultureInfo.InvariantCulture, out level) || level > ProficiencyCatalog.MaximumLevel))
            throw new InvalidDataException("荣誉等级范围0–289");
        return Target(live, owners, repository, request, write, (owner, before) =>
        {
            if (before.Id != id)
                throw new InvalidOperationException("角色身份已变化，请刷新后重试");
            var after = write
                ? (repository as ICharacterProficiencyEditor ?? throw new InvalidOperationException("当前存档不支持荣誉等级编辑")).SetProficiency(owner, before, level)
                : before;
            var state = after.DungeonState ?? throw new InvalidOperationException("角色副本状态缺失，无法确认荣誉等级");
            return Ok(new { id = after.Id, name = after.Name, rev = after.Revision,
                level = state.ProficiencyLevel, experience = state.ProficiencyExperience,
                maximum = ProficiencyCatalog.MaximumLevel, changed = after.Revision != before.Revision });
        });
    }
}
