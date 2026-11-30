using System.Globalization;
using PvfLib;
using static DfoServer.GameWorld.Dungeons.DungeonLostLandWarpRules;

namespace DfoServer.GameWorld.Dungeons;

internal static class DungeonLostLandGuardianGate
{
    const int GateId = 18185;
    const string MonsterRoot = "monster/newmonsters/event/lost_land/etc/kahil/";
    const string GateRoot = "passiveobject/actionobject/map/lostland/movemap/";
    const string GateObject = GateRoot + "move_gate.obj";
    const string BasicAction = GateRoot + "action/move_gate_basic.act";
    const string OpenAction = GateRoot + "action/gate_on.act";
    const string MoveAction = GateRoot + "action/gate_on_01.act";

    public static DungeonLostLandWarp? Read(DungeonRoomDefinition room, IReadOnlyDictionary<int, string> objects,
        Func<string, IReadOnlyList<PvfToken>> read, Func<int, string> resolve)
    {
        int guardian = (room.Map.Id, room.Map.Position.X, room.Map.Position.Y) switch
        {
            (11219, 7, 8) => 1,
            (38045, 2, 9) => 2,
            (38000, 6, 1) => 3,
            (38062, 1, 2) => 4,
            (11232, 1, 1) => 5,
            (38047, 6, 9) => 6,
            _ => 0
        };
        if (guardian == 0 || objects.GetValueOrDefault(GateId) != GateObject) return null;
        int monsterId = guardian == 6 ? 69708 : 69699 + guardian;
        string suffix = guardian == 1 ? "" : (guardian - 1).ToString(CultureInfo.InvariantCulture);
        string monsterPath = MonsterRoot + "kahil" + suffix + ".mob";
        string deathPath = MonsterRoot + "action/die" + suffix + ".act";
        if (room.Monsters.Count(monster => monster.MonsterId == monsterId && monster.Path == monsterPath) != 1 ||
            !DeclaresDeathAction(read(monsterPath), resolve, "Action/Die" + suffix + ".act") ||
            !Match(read(deathPath), resolve,
                "[motion]", "[base ani]", null, "[/motion]",
                "[trigger]", "[frame]", 0, 0, "[do behavior]", "[me]", 0, "[/trigger]",
                "[behavior]", "[dungeon symbol set]", "LAST_TELEPORT", guardian,
                "[dungeon symbol set]", "LAST_KEY6", 1, "[/behavior]",
                "[trigger]", "[limit]", 1, "[frame]", 3, 3, "[do behavior]", "[me]", 1, "[/trigger]",
                "[behavior]", "[create passiveobject]", "[index]", GateId, "[particle filename]", null,
                "[level]", 1, "[pos]", 60, 0, 50, "[use my basepos]", "[/create passiveobject]", "[/behavior]"))
            return null;

        var gate = read(GateObject);
        if (Action(GateObject, DungeonCinematicLayerReturnRules.BasicAction(gate, resolve)) != BasicAction ||
            DungeonScriptedLayerReturnRules.OtherActions(gate, resolve) is not [var opening, var movement] ||
            Action(GateObject, opening) != OpenAction || Action(GateObject, movement) != MoveAction ||
            !Match(read(BasicAction), resolve, "[motion]", "[base ani]", null, "[/motion]",
                "[trigger]", "[which]", "[me]", "[checkup]", "[zpos]", "[<=]", 10, "[/checkup]",
                "[do behavior]", "[me]", 0, "[/trigger]",
                "[behavior]", "[set action]", "[custom]", 0, "[now]", "[/behavior]") ||
            !Match(read(OpenAction), resolve, "[motion]", "[base ani]", null, "[sub ani]", null, 0, 1, "[/sub ani]",
                "[sound]", "POTAL_OPEN", 5, "[/sound]", "[/motion]",
                "[trigger]", "[frame]", 10, 10, "[do behavior]", "[me]", 0, "[/trigger]",
                "[behavior]", "[set action]", "[custom]", 1, "[now]", "[/behavior]"))
            return null;

        var move = read(MoveAction);
        if (move.Count != 51 ||
            move[44] is not { Type: 0, Value: >= 0 and <= byte.MaxValue } mapX ||
            move[45] is not { Type: 0, Value: >= 0 and <= byte.MaxValue } mapY ||
            move[46] is not { Type: 0, Value: >= 0 and <= ushort.MaxValue } playerX ||
            move[47] is not { Type: 0, Value: >= 0 and <= ushort.MaxValue } playerY ||
            !Match(move, resolve,
                "[motion]", "[base ani]", null, "[sub ani]", null, 0, -1, null, 0, 1, "[/sub ani]",
                "[sound]", "OB_WHIRLPOOL", 0, "[/sound]", "[/motion]",
                "[trigger]", "[which]", "[player]", "[checkup]", "[is in area]", "[pos]", 0, 0, 0,
                "[range]", 40, 40, 0, "[coordinate]", "RELATIVE", "[/is in area]", "[/checkup]",
                "[checked no]", "[>=]", 1, "[do behavior]", "[checkup object]", 0, "[/trigger]",
                "[behavior]", "[play sound]", "POTAL_MOVE", "[move map]", mapX.Value, mapY.Value,
                playerX.Value, playerY.Value, 0, "[/move map]", "[/behavior]"))
            return null;

        return new(-1, GateId, GateObject, MoveAction, new(mapX.Value, mapY.Value), playerX.Value, playerY.Value)
        {
            RequiredDeadMonsterId = monsterId,
            SourceChain = Array.AsReadOnly(new[] { monsterPath, deathPath, GateObject, BasicAction, OpenAction, MoveAction })
        };
    }

    static bool DeclaresDeathAction(IReadOnlyList<PvfToken> tokens, Func<int, string> resolve, string action)
    {
        int matches = 0;
        for (int index = 0; index < tokens.Count; index++)
        {
            if (tokens[index].Type != 3 || !resolve(tokens[index].Value).Equals("[last action]", StringComparison.OrdinalIgnoreCase))
                continue;
            if (index + 1 >= tokens.Count || tokens[index + 1].Type != 6 ||
                !resolve(tokens[index + 1].Value).Equals(action, StringComparison.OrdinalIgnoreCase))
                return false;
            matches++;
        }
        return matches == 1;
    }
}
