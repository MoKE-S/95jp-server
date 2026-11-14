using DfoServer.Game.Accounts;

namespace DfoServer.Game.Characters;

// 管理端熟练度编辑：由实际账号owner提交，不提供独立SQLite写入口。
internal interface ICharacterProficiencyEditor
{
    Character SetProficiency(AccountOwners.Lease owner, Character expected, uint level);
}
