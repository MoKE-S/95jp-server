using System.Buffers.Binary;
using DfoServer.Game.Characters;
using DfoServer.Game.Inventory.Models;
using DfoServer.Game.Inventory.Services;
using DfoServer.Game.Skills;
using DfoServer.GameWorld.Items;
using DfoServer.Network.Builders.Inventory;
using static DfoServer.Testing.TestCheck;

namespace DfoServer.Testing;

internal static class Update225Tests
{
    internal static void Run(TcpTestResources resources)
    {
        int checks = Count;
        var boundary = new DateTimeOffset(2027, 1, 1, 6, 0, 0, TimeSpan.FromHours(8));
        var expiration = new ItemExpiration(Days: 2);
        foreach (var now in new[] { boundary.AddSeconds(-1), boundary, boundary.AddSeconds(1) })
        {
            var expected = (now < boundary ? boundary : boundary.AddDays(1)).AddDays(2);
            That(expiration.Resolve(now, stackable: true) == expected.ToUnixTimeSeconds(), "堆叠期限按下一六点日界冻结");
            That(expiration.Resolve(now) == now.AddDays(2).ToUnixTimeSeconds(), "非堆叠物品保持相对时长");
        }
        That(new ItemExpiration(Days: 2, DailyDelete: 1).Resolve(boundary, stackable: true) ==
            boundary.AddDays(1).ToUnixTimeSeconds(), "每日删除仍取更早截止");

        var catalog = resources.ItemResources.Items;
        var template = catalog.Get(3037);
        var core = InventoryRewardGrantService.Create(template, 1, boundary) with { ExpireTime = 12345 };
        var first = new InventoryItem(101, new(InventoryListType.Main, 121), core with { Value = 2 });
        var second = new InventoryItem(102, new(InventoryListType.Main, 130), core with { Value = 3 });
        var otherExpiry = new InventoryItem(103, new(InventoryListType.Main, 131), core with { Value = 4, ExpireTime = 12346 });
        var locked = new InventoryItem(104, new(InventoryListType.Main, 132), core with { Value = 5, SortLockFlag = 1 });
        var before = new InventorySnapshot([first, second, otherExpiry, locked]);
        var sorted = InventorySortService.Plan(before, ItemKind.Material, 0, catalog, 0).Plan!.After;
        That(sorted.Items.Length == 3 && sorted.Items.Single(item => item.Uid == 101).Core.Count == 5 &&
            sorted.Items.All(item => item.Uid != 102) && sorted.Items.Single(item => item.Uid == 103).Core.Count == 4 &&
            sorted.Find(locked.Position) == locked, "整理合并同属性堆，保留目标UID、不同期限和排序锁");
        That(sorted.Items.Sum(item => item.Core.Count) == before.Items.Sum(item => item.Core.Count), "整理保全数量");
        var again = InventorySortService.Plan(sorted, ItemKind.Material, 0, catalog, 0).Plan!.After;
        That(again.Items.SequenceEqual(sorted.Items), "重复整理保持相同实例和位置");

        const long enteredAt = 1_800_000_000;
        var worn = new InventoryItem(201, new(InventoryListType.Equipment, 12), new(18400, ItemKind.Equipment, 0));
        var registered = new InventoryItem(202, new(InventoryListType.Main, 9), new(18400, ItemKind.Equipment, 0));
        var expired = new InventoryItem(203, new(InventoryListType.Equipment, 13),
            new(100, ItemKind.Equipment, 0) { ExpireTime = (int)enteredAt });
        var character = new Character(1, 0, "Snapshot", 1, new(38, 1, 450, 234, 0), null)
        {
            Skills = [new(77, 20)],
            SkillSwitchInventory = new(77, [new(12, registered.Uid, registered.Core.ItemId)]),
            Inventory = new([worn, registered, expired])
        };
        var instance = Guid.NewGuid();
        var frozen = DungeonSkillSwitchInput.Capture(character, instance, enteredAt)!;
        var changed = character with { Skills = [new(77, 1)], Inventory = new([]) };
        var next = DungeonSkillSwitchInput.Capture(changed, Guid.NewGuid(), enteredAt + 1)!;
        That(frozen.WornEquipment.SequenceEqual([worn]) && frozen.RegisteredEquipment.Single().Item == registered &&
            frozen.LearnedSkills.Single().Level == 20 && next.WornEquipment.IsEmpty && next.RegisteredEquipment.IsEmpty &&
            next.LearnedSkills.Single().Level == 1, "原实例冻结入场登记和技能，新实例重算并排除到期装备");
        byte[] body = SkillSwitchInventoryPackets.DungeonEntry(frozen, 37);
        That(body.AsSpan(0, 4).SequenceEqual("DSW1"u8) && BinaryPrimitives.ReadUInt16LittleEndian(body.AsSpan(4)) == 1 &&
            BinaryPrimitives.ReadUInt16LittleEndian(body.AsSpan(6)) == 77 && new Guid(body.AsSpan(8, 16)) == instance &&
            BinaryPrimitives.ReadInt64LittleEndian(body.AsSpan(24)) == enteredAt &&
            body.AsSpan(45, 5).SequenceEqual(new byte[] { 1, 1, 1, 0, 0 }) &&
            BinaryPrimitives.ReadUInt64LittleEndian(body.AsSpan(50)) == 37 && body.Length == 58 + 3 + 2 * 134,
            "DSW1固定字段、nonce、五类计数和标准物品行长度匹配发行合同");
        var restriction = resources.ItemResources.CashShop.BuyRestrictions[105679];
        That(restriction is { RestrictId: 130, PeriodCode: 0, Maximum: 1, AccountWide: true }, "实际候选恢复飞跃礼包账号累计一次");
        DfoServer.Testing.Inventory.IndependentAttributePairTests.RunResources(resources.ItemResources);
        Console.WriteLine($"PASS {Count - checks} 2.2.5定向期限、合堆、入场快照和资源断言");
    }
}
