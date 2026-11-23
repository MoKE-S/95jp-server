using PvfLib;

namespace DfoServer.GameWorld.Dungeons;

internal static class DungeonLostLandLabGate
{
    const int SecretGuardian = 69660;

    public static DungeonLostLandWarp? Read(int ordinal, DungeonRoomDefinition room, IReadOnlyDictionary<int, string> objects,
        Func<string, IReadOnlyList<PvfToken>> read, Func<int, string> resolve)
    {
        if ((uint)ordinal >= room.PassiveObjects.Count) return null;
        int id = room.PassiveObjects[ordinal].ObjectId;
        if (id is not (37066 or 37250) || Unique(id) is not { } root) return null;
        var files = new List<string>();
        var action = Basic(root, Load(root));
        if (action is null || action == root) return null;
        if (id == 37250)
        {
            var tokens = Load(action);
            if (Coordinates(tokens, 87, 32) is not { } target ||
                !SecretMove(tokens, resolve, target.Point.X, target.Point.Y, target.X, target.Y, SecretGuardian) ||
                !room.Monsters.Any(monster => monster.MonsterId == SecretGuardian))
                return null;
            return new(ordinal, id, root, action, target.Point, target.X, target.Y)
            {
                RequiredDeadMonsterId = SecretGuardian, SourceChain = files.AsReadOnly()
            };
        }

        var travel = Load(action);
        if (Coordinates(travel, 66, 27) is not { } destination ||
            !DoorMove(travel, resolve, destination.Point.X, destination.Point.Y, destination.X, destination.Y) ||
            Unique(37207) is not { } door || Unique(37208) is not { } first ||
            Unique(37209) is not { } second || Unique(37210) is not { } third ||
            new[] { root, door, first, second, third }.Distinct(StringComparer.Ordinal).Count() != 5 ||
            Load(first).Count == 0 || Load(second).Count == 0 || Load(third).Count == 0)
            return null;
        var doorTokens = Load(door);
        if (Basic(door, doorTokens) is not { } basic ||
            DungeonScriptedLayerReturnRules.OtherActions(doorTokens, resolve) is not [var openName, var closeName, var openedName] ||
            DungeonLostLandWarpRules.Action(door, openName) is not { } open ||
            DungeonLostLandWarpRules.Action(door, closeName) is not { } close ||
            DungeonLostLandWarpRules.Action(door, openedName) is not { } opened ||
            new[] { action, basic, open, close, opened }.Distinct(StringComparer.Ordinal).Count() != 5 ||
            !GateBasic(Load(basic), resolve) || !GateOpen(Load(open), resolve) ||
            !GateClose(Load(close), resolve) || !GateOpened(Load(opened), resolve))
            return null;
        return new(ordinal, id, root, action, destination.Point, destination.X, destination.Y)
        {
            SourceChain = files.Distinct(StringComparer.Ordinal).ToArray()
        };

        string? Basic(string path, IReadOnlyList<PvfToken> tokens) => DungeonLostLandWarpRules.Action(path,
            DungeonCinematicLayerReturnRules.BasicAction(tokens, resolve));
        IReadOnlyList<PvfToken> Load(string path) { files.Add(path); return read(path); }
        string? Unique(int objectId)
        {
            var matches = room.PassiveObjects.Where(item => item.ObjectId == objectId).ToArray();
            return matches is [{ RawValues.Count: 4, Path: { Length: > 0 } path }] &&
                path == objects.GetValueOrDefault(objectId) ? path : null;
        }
    }

    static (DungeonPoint Point, int X, int Y)? Coordinates(IReadOnlyList<PvfToken> tokens, int count, int start) =>
        tokens.Count == count &&
        tokens[start] is { Type: 0, Value: >= 0 and <= byte.MaxValue } x &&
        tokens[start + 1] is { Type: 0, Value: >= 0 and <= byte.MaxValue } y &&
        tokens[start + 2] is { Type: 0, Value: >= 0 and <= ushort.MaxValue } playerX &&
        tokens[start + 3] is { Type: 0, Value: >= 0 and <= ushort.MaxValue } playerY ?
            (new(x.Value, y.Value), playerX.Value, playerY.Value) : null;

    static bool DoorMove(IReadOnlyList<PvfToken> tokens, Func<int, string> resolve, int value2, int value3, int value4, int value5) =>
        DungeonLostLandWarpRules.Match(tokens, resolve,
            "[motion]", "[base ani]", null, "[/motion]", "[trigger]", "[which]", "[player]", "[checkup]",
            "[is in area]", "[pos]", 0, 0, 0, "[range]", 40, 40, 0, "[coordinate]", "RELATIVE",
            "[/is in area]", "[/checkup]", "[do behavior]", "[me]", 0, "[/trigger]", "[behavior]",
            "[move map]", value2, value3, value4, value5, 0, "[/move map]", "[/behavior]", "[trigger]",
            "[check time]", 500, "[dungeon symbol compare]", "lab_door_close", "[=]", 0, "[do behavior]",
            "[me]", 1, "[/trigger]", "[behavior]", "[trigger]", 0, "[on]", "[/behavior]", "[trigger]",
            "[check time]", 500, "[dungeon symbol compare]", "lab_door_close", "[=]", 1, "[do behavior]",
            "[me]", 2, "[/trigger]", "[behavior]", "[trigger]", 0, "[off]", "[/behavior]");

    static bool SecretMove(IReadOnlyList<PvfToken> tokens, Func<int, string> resolve, int value2, int value3, int value4, int value5, int value6) =>
        DungeonLostLandWarpRules.Match(tokens, resolve,
            "[motion]", "[base ani]", null, "[sub ani]", null, 0, 1, "[/sub ani]", "[/motion]", "[trigger]",
            "[which]", "[player]", "[checkup]", "[is in area]", "[pos]", 0, 0, 0, "[range]", 40, 40, 0,
            "[coordinate]", "RELATIVE", "[/is in area]", "[/checkup]", "[do behavior]", "[me]", 0,
            "[/trigger]", "[behavior]", "[move map]", value2, value3, value4, value5, 0, "[/move map]",
            "[/behavior]", "[trigger]", "[check time]", 100, "[which]", "[monster]", "[checkup]",
            "[is index]", value6, "[/is index]", "[checked no]", "[>]", 0, "[/checkup]", "[do behavior]",
            "[me]", 1, "[/trigger]", "[behavior]", "[set visiblity]", 0, "[trigger]", 0, "[off]",
            "[/behavior]", "[trigger]", "[check time]", 100, "[which]", "[monster]", "[checkup]",
            "[is index]", value6, "[/is index]", "[checked no]", "[=]", 0, "[/checkup]", "[do behavior]",
            "[me]", 2, "[/trigger]", "[behavior]", "[set visiblity]", 1, "[trigger]", 0, "[on]",
            "[/behavior]");

    static bool GateBasic(IReadOnlyList<PvfToken> tokens, Func<int, string> resolve) =>
        DungeonLostLandWarpRules.Match(tokens, resolve,
            "[motion]", "[base ani]", null, "[/motion]", "[trigger]", "[check time]", 100,
            "[dungeon symbol compare]", "password trap1", "[=]", "password1", "[dungeon symbol compare]",
            "password trap2", "[=]", "password2", "[dungeon symbol compare]", "password trap3", "[=]",
            "password3", "[do behavior]", "[me]", 0, "[/trigger]", "[behavior]", "[set action]", "[custom]",
            0, "[now]", "[notice]", null, 255, 255, 255, "None", 1000, 0, "[/notice]", "[/behavior]",
            "[trigger]", "[on set action]", "[which]", "[passive]", "[checkup]", "[is index]", 37066,
            "[/is index]", "[/checkup]", "[do behavior]", "[checkup object]", 1, "[/trigger]", "[trigger]",
            "[check time]", 100, "[which]", "[passive]", "[checkup]", "[is index]", 37066, "[/is index]",
            "[/checkup]", "[do behavior]", "[checkup object]", 1, "[/trigger]", "[behavior]",
            "[dungeon symbol set]", "lab_door_close", 1, "[set visiblity]", 0, "[/behavior]", "[trigger]",
            "[check time]", 100, "[dungeon symbol compare]", "password trap1", "[!=]", "password1",
            "[dungeon symbol compare]", "hit password trap", "[=]", 1, "[do behavior]", "[me]", 2,
            "[/trigger]", "[behavior]", "[dungeon symbol set]", "hit password trap", 0, "[notice]", null,
            255, 255, 255, "None", 1000, 0, "[/notice]", "[/behavior]", "[trigger]", "[check time]", 100,
            "[dungeon symbol compare]", "password trap2", "[!=]", "password2", "[dungeon symbol compare]",
            "hit password trap", "[=]", 1, "[do behavior]", "[me]", 3, "[/trigger]", "[behavior]",
            "[dungeon symbol set]", "hit password trap", 0, "[notice]", null, 255, 255, 255, "None", 1000, 0,
            "[/notice]", "[/behavior]", "[trigger]", "[check time]", 100, "[dungeon symbol compare]",
            "password trap3", "[!=]", "password3", "[dungeon symbol compare]", "hit password trap", "[=]", 1,
            "[do behavior]", "[me]", 4, "[/trigger]", "[behavior]", "[dungeon symbol set]",
            "hit password trap", 0, "[notice]", null, 255, 255, 255, "None", 1000, 0, "[/notice]",
            "[/behavior]");

    static bool GateOpen(IReadOnlyList<PvfToken> tokens, Func<int, string> resolve) =>
        DungeonLostLandWarpRules.Match(tokens, resolve,
            "[motion]", "[base ani]", null, "[/motion]", "[trigger]", "[frame]", 1, 1, "[do behavior]",
            "[me]", 0, "[/trigger]", "[behavior]", "[set action]", "[custom]", 2, "[end]", "[/behavior]");

    static bool GateClose(IReadOnlyList<PvfToken> tokens, Func<int, string> resolve) =>
        DungeonLostLandWarpRules.Match(tokens, resolve,
            "[motion]", "[base ani]", null, "[/motion]", "[trigger]", "[frame]", 0, 0, "[do behavior]",
            "[me]", 0, "[/trigger]", "[behavior]", "[set action]", "[stand]", "[end]", "[/behavior]");

    static bool GateOpened(IReadOnlyList<PvfToken> tokens, Func<int, string> resolve) =>
        DungeonLostLandWarpRules.Match(tokens, resolve,
            "[motion]", "[base ani]", null, "[/motion]", "[trigger]", "[dungeon symbol compare]",
            "password trap1", "[!=]", "password1", "[do behavior]", "[me]", 0, "[/trigger]", "[behavior]",
            "[set action]", "[custom]", 1, "[now]", "[/behavior]", "[trigger]", "[dungeon symbol compare]",
            "password trap2", "[!=]", "password2", "[do behavior]", "[me]", 1, "[/trigger]", "[behavior]",
            "[set action]", "[custom]", 1, "[now]", "[/behavior]", "[trigger]", "[dungeon symbol compare]",
            "password trap3", "[!=]", "password3", "[do behavior]", "[me]", 2, "[/trigger]", "[behavior]",
            "[set action]", "[custom]", 1, "[now]", "[/behavior]", "[trigger]", "[on set action]", "[which]",
            "[passive]", "[checkup]", "[is index]", 37066, "[/is index]", "[/checkup]", "[do behavior]",
            "[checkup object]", 3, "[/trigger]", "[behavior]", "[dungeon symbol set]", "lab_door_close", 0,
            "[set visiblity]", 1, "[/behavior]");
}
