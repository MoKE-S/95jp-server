using DfoServer.Game.Characters;
using DfoServer.Game.Skills;

namespace DfoServer.Game.Session;

internal sealed partial class GameSession
{
    static DungeonSkillSwitchInput? CaptureDungeonSkillSwitchInput(Character character, FormalDungeon dungeon, long enteredAt) =>
        dungeon.Entry.IsClassExperience ? null : DungeonSkillSwitchInput.Capture(character, dungeon.Run.Snapshot.Identity.InstanceId, enteredAt);

    public (DungeonSkillSwitchInput? Primary, DungeonSkillSwitchInput? Standby) ReadDungeonSkillSwitchInputs(ushort characterId) =>
        owner.Execute(() =>
        {
            if (!Ready || Phase is not (SessionPhase.Loading or SessionPhase.Dungeon or SessionPhase.Settlement) ||
                formalDungeon is not { } dungeon || Selected?.Id != characterId || dungeon.Entry.CharacterId != characterId ||
                !IsCurrentRaidDungeon(dungeon.Entry)) return ((DungeonSkillSwitchInput?, DungeonSkillSwitchInput?))default;
            var instance = dungeon.Run.Snapshot.Identity.InstanceId;
            return (dungeon.SkillSwitchInput is { } primary && primary.InstanceId == instance && primary.CharacterId == characterId ? primary : null,
                dungeon.StandbySkillSwitchInput is { } standby && standby.InstanceId == instance ? standby : null);
        });
}
