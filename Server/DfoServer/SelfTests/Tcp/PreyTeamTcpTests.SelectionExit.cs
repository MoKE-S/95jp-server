using DfoServer.GameWorld.Raids;
using DfoServer.GameWorld.Towns;
using static DfoServer.Testing.TestCheck;
using static DfoServer.Testing.TcpPeer;

namespace DfoServer.Testing;

internal static partial class PreyTeamTcpTests
{
    static async Task SelectionExitAsync(TcpTestFixture fixture, TcpPeer[] peers, RaidResources resources, TownCatalog towns,
        LukeRaidClockTests.Clock clock)
    {
        var (a, b, c) = (peers[0], peers[1], peers[2]);
        var catalog = resources.EntryCatalog!;
        // A、B 各清一次庭院和一次圣地，C 清两次圣地，三人均满足原阶段资格。
        var gardens = resources.Script.Phases[0].Dungeons.Where(row => row.Declarations.Any(field =>
            field.Tag == "[type]" && field.Values is [{ Text: "garden" }])).Select(row => row.Id).ToArray();
        foreach (var (peer, dungeon) in new[] { (a, gardens[0]), (b, gardens[1]), (a, 4995), (b, 4996), (c, 4998) })
        {
            Board(fixture, peer, towns, 4);
            AntonTcpProbe.Enter(peer, catalog, dungeon, new(), clear: true);
            foreach (var participant in peers) Read(participant, "first phase clear");
        }

        Cross(fixture, a, towns, 4);
        ushort party = BoardingParty(Cross(fixture, b, towns, 4), 0, (0, a.Id), (1, b.Id));
        string Attempts() => fixture.Snapshot("SELECT character_id,last_attempt FROM character_dungeon_state WHERE character_id IN ($p0,$p1) ORDER BY character_id", a.Id, b.Id);
        string before = Attempts();
        a.Send(15, Build(writer => writer.Write(4997u)));
        Ack(Read(a, "select last sanctuary only"), 15, [1], "队长选中4997，不发送16");
        That(Read(b, "member selection").Any(row => row is { Kind: 0, Opcode: 27 }), "队员也在选图界面");
        Cross(fixture, c, towns, 4);
        var invalid = (byte[])AntonTcpProbe.LiveSelect210.Clone();
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(invalid, 4997);
        invalid[4] = 1;
        b.Send(16, invalid);
        Read(b, "non-leader failed entry");
        c.Send(15, Build(writer => writer.Write(4997u)));
        var busy = Read(c, "occupied sanctuary");
        Ack(busy, 15, [0, 1, 0], "同一圣地已被另一支队伍选中，明确拒绝");
        That(busy.All(row => row.Opcode is not (27 or 28 or 29)), "争抢者未进入选图或Run");
        a.Send(16, invalid);
        That(Read(a, "leader failed entry").Any(row => row is { Kind: 1, Opcode: 16, Body: [0, ..] }),
            "队长入场参数被拒绝后释放原选择");
        c.Send(15, Build(writer => writer.Write(4997u)));
        Ack(Read(c, "released after rejected entry"), 15, [1], "队长16失败后另一队立即可选");
        c.Send(132);
        That(Read(c, "return solo selection").Any(row => row is { Kind: 0, Opcode: 24, Body: [59, 3, ..] }),
            "单人132释放圣地并回甲板");
        a.Send(15, Build(writer => writer.Write(4997u)));
        Ack(Read(a, "reselect after solo cancellation"), 15, [1], "单人取消后原队再次选中");
        a.Send(132);
        foreach (var peer in new[] { a, b })
            That(Read(peer, "release sanctuary").Any(row => row is { Kind: 0, Opcode: 24, Body: [59, 3, ..] }),
                "取消选图后立即释放圣地并退出旧队");
        Cross(fixture, a, towns, 4);
        party = BoardingParty(Cross(fixture, b, towns, 4), 0, (0, a.Id), (1, b.Id));
        int tower = resources.Script.Phases[0].Dungeons.First(row => row.Declarations.Any(field =>
            field.Tag == "[type]" && field.Values is [{ Text: "magic tower" }])).Id;
        a.Send(15, Build(writer => writer.Write(tower)));
        Ack(Read(a, "other selection"), 15, [1], "改选魔塔保留无Run跨阶段自动返场场景");
        Read(b, "other selection member");
        Cross(fixture, c, towns, 4);
        AntonTcpProbe.Enter(c, catalog, 4997, new(), clear: true, leave: false, allowPhaseReward: true);

        var frames = peers.Select(_ => new List<WirePacket>()).ToArray();
        for (int tick = 0; tick < 10; tick++)
        {
            clock.Advance(1);
            await Task.Delay(25);
            for (int i = 0; i < peers.Length; i++) frames[i].AddRange(Read(peers[i], "selection phase exit"));
            if (frames.All(rows => rows.Any(row => row is { Kind: 0, Opcode: 587, Body: [2, 1] }))) break;
        }
        That(before == Attempts() && frames.Take(2).All(rows =>
            rows.Any(row => row is { Kind: 0, Opcode: 24, Body: [59, 3, ..] }) &&
            rows.Any(row => row is { Kind: 0, Opcode: 587, Body: [2, 1] })) &&
            peers.All(peer => Position(fixture, peer).Area == 3), "无Run选图双人自动返甲板后进入二阶段");

        var side = Cross(fixture, a, towns, 4);
        var second = resources.Script.Phases[1];
        int preparation = second.Rules.SelectMany(rule => rule.Behavior).Single(action =>
            action.Tag == "[set timer]" && action.Timer == new RaidTimer(2, 1001)).RawIntegers[2];
        clock.Advance(preparation);
        var firstStop = Read(a, "first garden stop");
        ReadNaturalRun(a, firstStop, 5002);
        That(frames.Take(2).All(rows => rows.Any(row => row is { Kind: 0, Opcode: 9, Body.Length: 11 } &&
                U16(row.Body, 4) == party && row.Body[9] == 3)) && Position(fixture, b).Area == 3 &&
            Read(b, "member stays on deck").All(row => row is not { Kind: 0, Opcode: 28 }),
            "旧队两端均解除，仅A在首站317进入大庭院");
        That(side.Any(row => row is { Kind: 1, Opcode: 1361, Body: [1, 2, ..] } &&
            RosterLocations(row.Body) is var positions && positions[a.Id] == 4 && positions[b.Id] == 3),
            "A重新进入原侧区即收到1361 mode=2，本人位置4、留守成员位置3");
    }
}
