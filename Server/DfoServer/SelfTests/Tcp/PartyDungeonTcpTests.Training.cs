using DfoServer.GameWorld.Towns;
using static DfoServer.Testing.TestCheck;
using static DfoServer.Testing.TcpPeer;

namespace DfoServer.Testing;

internal static partial class PartyDungeonTcpTests
{
    internal static void VerifyTrainingPartyEntry(TcpTestFixture fixture, TcpTestResources resources)
    {
        // 使用真实39/0→102→5000入口，不能注入选图列表绕过原来可达的组队15路径。
        var area = resources.Towns.Areas[(39, 0)];
        That(area.DungeonWorldMap == 102 && resources.Towns.DungeonMaps[102] is { Error: null } map &&
            map.Options.Any(option => option.DungeonId == 5000 && option.QuestId == -1),
            "真实赫顿玛尔区域保留修炼场5000的指定副本入口");
        var done = area.Quests.Concat(area.AnyQuests.Take(1)).Append(3156).ToHashSet();
        var bounds = area.Map(done).Bounds.First(row => row.Conditions.Length == 0 && row.Quests.All(done.Contains)).Bounds;
        var position = new Location(39, 0, checked((ushort)(bounds.X + bounds.Width / 2)),
            checked((ushort)(bounds.Y + bounds.Height / 2)));
        That(resources.Towns.SelectionReturn(position, done) is not null,
            "真实39/0位置具有合法选图返回点，拒绝不能由缺少入口资格造成");
        byte[] request = Convert.FromHexString("881300000000000001FFFF0000000000000000000000000000");

        foreach (int count in new[] { 2, 3, 4 })
        {
            using var group = new Coop(fixture, resources, "train" + count, position, done.ToArray(), 95, count);
            group.Join();
            string before = State();
            group.Peers[1].Send(15, Convert.FromHexString("88130000"));
            That(group.All(group.Peers[1]).All(rows => rows.All(packet => packet.Opcode is not (15 or 27 or 28 or 29))) && State() == before,
                "非队长训练15静默Handled，队伍仍在城镇且无资产变动");
            var leader = group.Peers[0];
            string fatigue = fixture.Snapshot("SELECT * FROM character_fatigue ORDER BY character_id");
            string assets = fixture.Snapshot("SELECT * FROM character_inventory_items ORDER BY item_uid");
            leader.Send(15, Convert.FromHexString("88130000"));
            var selected = group.All();
            That(selected[0].Any(packet => packet is { Kind: 1, Opcode: 15, Body: [1] }) &&
                selected.All(rows => rows.All(packet => packet.Opcode is not (27 or 28 or 29))) &&
                selected.Skip(1).All(rows => rows.All(packet => packet is not { Kind: 0, Opcode: 3, Body: [_, _, _, 1] })),
                "队长训练15只打开本人锚点，队员留城等待16，不提前切空场景");
            leader.Send(16, request);
            var entered = group.All();
            That(entered.All(rows => rows.Where(packet => packet.Opcode is 27 or 28 or 29).Select(packet => packet.Opcode)
                .SequenceEqual(new ushort[] { 27, 28, 29 })), "2/3/4人训练直入各补一次27，再统一28/29");
            group.ReadEntry(entered);
            That(U32(group.Information) == 5000 && U32(group.Map, 14) == 36250, "真实训练资源及共享物理地图36250");
            group.Load();
            That(fixture.Snapshot("SELECT * FROM character_fatigue ORDER BY character_id") == fatigue &&
                fixture.Snapshot("SELECT * FROM character_inventory_items ORDER BY item_uid") == assets,
                "多人训练入场及加载免疲劳，不修改原UID资产");
            foreach (var peer in group.Peers) { peer.Send(42); group.All(peer); }
            foreach (var peer in group.Peers)
                That(peer.SavedTownPosition() == position, "训练成员手动42保存本人原安全返回点");
        }
        using (var group = new Coop(fixture, resources, "trainone", position, done.ToArray(), 95, 1))
        {
            group.Join();
            var peer = group.Peers[0];
            peer.Send(12, Convert.FromHexString("000304000000000500000000000007"));
            var created = group.All()[0].Single(packet => packet is { Kind: 0, Opcode: 9 }).Body;
            That(created.Length == 56 && created[37] == 1 && U16(created, 39) == peer.Id,
                "单成员边界通过真实12建立Party，不能拿未组队独行替代");
            string fatigue = fixture.Snapshot("SELECT * FROM character_fatigue WHERE character_id=$p0", peer.Id);
            string assets = fixture.Snapshot("SELECT item_uid,item_core FROM character_inventory_items WHERE character_id=$p0 ORDER BY item_uid", peer.Id);
            peer.Send(15, Convert.FromHexString("88130000"));
            peer.Send(16, request);
            var entered = group.All()[0];
            That(entered.Where(packet => packet.Opcode is 15 or 27 or 28 or 29)
                    .Select(packet => (packet.Kind, packet.Opcode))
                    .SequenceEqual(new (byte, ushort)[] { (1, 15), (0, 27), (0, 28), (0, 29) }) &&
                entered.Single(packet => packet is { Kind: 1, Opcode: 15 }).Body.SequenceEqual(new byte[] { 1 }) &&
                entered.Single(packet => packet is { Kind: 0, Opcode: 27 }).Body.SequenceEqual(new byte[42]) &&
                U32(entered.Single(packet => packet is { Kind: 0, Opcode: 28 }).Body) == 5000 &&
                U32(entered.Single(packet => packet is { Kind: 0, Opcode: 29 }).Body, 14) == 36250,
                "真单成员Party保留15成功及27→28→29实际修炼场，不被多人拒绝规则误伤");
            group.Load();
            peer.Send(37, new byte[8]);
            group.All();
            That(fixture.Query("SELECT last_attempt,next_object_key FROM character_dungeon_state WHERE character_id=$p0", peer.Id) is [[1L, 256L]] &&
                fixture.Query("SELECT count(*) FROM character_dungeon_fatigue_receipts WHERE character_id=$p0", peer.Id) is [[0L]],
                "单成员Party加载和重报只安装一份尝试，不扣训练疲劳");
            peer.Send(42);
            var returned = group.All()[0];
            That(returned.Any(packet => packet is { Kind: 1, Opcode: 42, Body: [1] }) &&
                returned.Any(packet => packet is { Kind: 0, Opcode: 24 }) &&
                fixture.Query("SELECT town,area,x,y FROM characters WHERE id=$p0", peer.Id) is
                    [[39L, 0L, long x, long y]] && x == position.X && y == position.Y &&
                fixture.Snapshot("SELECT * FROM character_fatigue WHERE character_id=$p0", peer.Id) == fatigue &&
                fixture.Snapshot("SELECT item_uid,item_core FROM character_inventory_items WHERE character_id=$p0 ORDER BY item_uid", peer.Id) == assets,
                "单成员Party修炼返回真实入口，保留疲劳与原UID资产");
        }
        Console.WriteLine("PASS 多人修炼场2/3/4人共享入场、队员边界及单成员Party成功TCP");

        string State() => fixture.Snapshot() +
            fixture.Snapshot("SELECT * FROM character_dungeon_state ORDER BY character_id") +
            fixture.Snapshot("SELECT * FROM character_fatigue ORDER BY character_id") +
            fixture.Snapshot("SELECT * FROM character_inventory_items ORDER BY item_uid");
    }
}
