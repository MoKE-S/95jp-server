using System.Buffers.Binary;
using DfoServer.Game.Accounts;
using DfoServer.Game.Characters;
using DfoServer.Game.Inventory.Services;
using DfoServer.Game.Inventory.Models;
using DfoServer.GameWorld.Items;
using DfoServer.Persistence;
using static DfoServer.Testing.TcpPeer;
using static DfoServer.Testing.TestCheck;

namespace DfoServer.Testing;

internal static partial class CollectBoxTcpTests
{
    public static async Task RunAsync(ServerOptions source, string root, TcpTestResources resources)
    {
        var itemResources = resources.ItemResources;
        if (itemResources.EpicCollection is not null)
        {
            await RunEpicAsync(source, root, resources);
            return;
        }
        var box = itemResources.CollectBoxes.Entries.FirstOrDefault(entry =>
            entry.BaseExpiration is { } baseline &&
            (entry.MaximumExpiration is null || entry.MaximumExpiration > baseline) &&
            entry.Slots.Any(slot => slot.ItemId > 0 &&
                entry.Extensions.Any(extension => extension.ItemId != slot.ItemId)));
        if (box is null)
        {
            await RunPermanentAsync(source, root, resources);
            return;
        }
        var slot = box.Slots.First(row => row.ItemId > 0 &&
            box.Extensions.Any(extension => extension.ItemId != row.ItemId));
        var extension = box.Extensions.First(row => row.ItemId != slot.ItemId);
        var collectedTemplate = itemResources.Items.Get(slot.ItemId);
        var extensionTemplate = itemResources.Items.Get(extension.ItemId);
        var spring = itemResources.CollectBoxes.Get(8);
        var springSlot = spring.Slots.Single(row => row.PhysicalSlot == 0 && row.ItemId == 490705309 && row.Metadata == 6);
        var springTemplate = itemResources.Items.Get(springSlot.ItemId);
        long springHistoricalExpiry = spring.MaximumExpiration!.Value - 1;
        var now = DateTimeOffset.FromUnixTimeSeconds(Math.Max(1, box.BaseExpiration!.Value - 3600));
        var clock = new FixedClock(now);
        await using var fixture = new TcpTestFixture(source, Path.Combine(root, "collectbox"), resources: resources, clock: clock);

        var draft = new Character(1, 0, "CollectTcpDraft", 0, resources.Towns.Room, resources.Towns.InitialReturn);
        draft = Grant(draft, collectedTemplate, Math.Min(2, collectedTemplate.StackLimit), now, itemResources.EpicPieces);
        draft = Grant(draft, extensionTemplate, extension.RequiredCount, now, itemResources.EpicPieces);
        draft = Grant(draft, springTemplate, Math.Min(2, springTemplate.StackLimit), now, itemResources.EpicPieces);
        var repository = new CharacterRepository(fixture.Database);
        Character created;
        var owners = new AccountOwners();
        using (var owner = owners.Acquire(fixture.Options.DevelopmentAccount, () => { }))
            created = repository.Create(owner, new("CollectTcp", resources.Towns.Room, resources.Towns.InitialReturn)
            {
                Inventory = draft.Inventory,
                AcceptedStoryLevel = 1
            });
        fixture.Sql("INSERT INTO character_collectbox_expirations(character_id,account,box_index,expires_at) VALUES($p0,$p1,$p2,$p3)",
            created.Id, fixture.Options.DevelopmentAccount, spring.Index, springHistoricalExpiry);
        var springItem = created.Inventory.Items.Single(item => item.Core.ItemId == springSlot.ItemId);
        ushort springSourceSlot = checked((ushort)springItem.Position.Index);
        int springCount = springItem.Core.Count;
        var sourceItem = created.Inventory.Items.Single(item => item.Core.ItemId == slot.ItemId);
        var ticket = created.Inventory.Items.Single(item => item.Core.ItemId == extension.ItemId);
        ushort sourceSlot = checked((ushort)sourceItem.Position.Index);
        ushort ticketSlot = checked((ushort)ticket.Position.Index);
        int sourceCount = sourceItem.Core.Count;
        long expectedExpiry = Math.Min(box.BaseExpiration.Value + 86400, box.MaximumExpiration ?? long.MaxValue);
        long historicalDeadline = box.MaximumExpiration ?? box.BaseExpiration.Value;

        await fixture.StartAsync();
        using (var peer = Open(fixture))
        {
            peer.Send(1023, [box.Index]);
            peer.Expect(1, 1023, [0, 0x5F, 0]);
            peer.Select();
            var initial = Box(peer, box.Index);
            That(U32(initial.Body, 2) == 3600 && initial.Body[7] == 0,
                "进城按PVF基础期限初始化全部空箱");

            peer.Send(1024, Add(box.Index, sourceSlot, slot.ItemId, reserved: 1));
            peer.Expect(1, 1024, [0, 0x12, 0]);
            peer.Send(1023, [box.Index]);
            peer.Expect(1, 1023, [box.Index, box.Index]);
            That(fixture.Query("SELECT selected_box FROM character_collectbox_state WHERE character_id=$p0", created.Id)
                is [[long selected]] && selected == box.Index, "SELECT提交角色级选中箱");

            clock.Now = DateTimeOffset.FromUnixTimeSeconds(checked(historicalDeadline + 1));
            peer.ExpectUnusedDailyBoosterReset();
            peer.Send(1024, Add(box.Index, sourceSlot, slot.ItemId));
            Delta(peer, sourceSlot, slot.ItemId, sourceCount - 1);
            var state = peer.Expect(0, 1030);
            ValidateState(state, box.Index, slot.ItemId, selected: true);
            That(U32(state.Body, 2) == uint.MaxValue, "历史活动期限保持过期显示但不阻断宝珠放入");
            peer.Expect(1, 1024, [1]);
            // 收集箱请求尾部完成后才回拨，已公布的新服务日不因回拨再次清零。
            peer.Barrier();
            clock.Now = now;
            peer.Send(1024, Add(box.Index, sourceSlot, slot.ItemId));
            peer.Expect(1, 1024, [0, 0x17, 0]);
            peer.Send(1025, Remove(box.Index, int.MaxValue));
            peer.Expect(1, 1025, [0, 4, 0]);
            peer.Barrier();

            peer.Send(1025, Remove(box.Index, slot.ItemId));
            Delta(peer, sourceSlot, slot.ItemId, sourceCount);
            state = peer.Expect(0, 1030);
            That(state.Body[7] == 0, "REMOVE通知清除已收藏模板");
            peer.Expect(1, 1025, [1]);

            peer.Send(1024, Add(box.Index, sourceSlot, slot.ItemId));
            Delta(peer, sourceSlot, slot.ItemId, sourceCount - 1);
            ValidateState(peer.Expect(0, 1030), box.Index, slot.ItemId, selected: true);
            peer.Expect(1, 1024, [1]);

            peer.Send(1026, Add(box.Index, ticketSlot, extension.ItemId));
            Delta(peer, ticketSlot, -1, 0);
            state = peer.Expect(0, 1030);
            ValidateState(state, box.Index, slot.ItemId, selected: true);
            That(U32(state.Body, 2) == expectedExpiry - now.ToUnixTimeSeconds(),
                "EXTEND通知使用提交后的绝对期限换算剩余秒");
            peer.Expect(1, 1026, Build(writer =>
            {
                writer.Write((byte)1);
                writer.Write(box.Index);
                writer.Write(extension.ItemId);
            }));
            peer.Send(1026, [box.Index, 0]);
            peer.Expect(1, 1026, [0, 0x12, 0]);
            peer.Barrier();
        }

        using (var peer = Open(fixture))
        {
            peer.Select();
            var restored = Box(peer, box.Index);
            ValidateState(restored, box.Index, slot.ItemId, selected: true);
            That(U32(restored.Body, 2) == expectedExpiry - now.ToUnixTimeSeconds() &&
                fixture.Query("SELECT expires_at FROM character_collectbox_expirations WHERE character_id=$p0 AND box_index=$p1",
                    created.Id, box.Index) is [[long expiry]] && expiry == expectedExpiry,
                "重连恢复选择、收藏模板和v52期限");

            string before = Snapshot();
            fixture.Sql("CREATE TRIGGER fail_collectbox_tcp BEFORE INSERT ON character_collectbox_state BEGIN SELECT RAISE(ABORT,'collectbox tcp rollback'); END");
            peer.Send(1025, Remove(box.Index, slot.ItemId));
            peer.Closed();
            That(Snapshot() == before, "晚期收集箱写失败不先成功，背包、审计、revision与模板槽整笔回滚");
            fixture.Sql("DROP TRIGGER fail_collectbox_tcp");
        }

        using (var peer = Open(fixture))
        {
            peer.Select();
            ValidateState(Box(peer, box.Index), box.Index, slot.ItemId, selected: true);
            peer.Send(1025, Remove(box.Index, slot.ItemId));
            Delta(peer, sourceSlot, slot.ItemId, sourceCount);
            var state = peer.Expect(0, 1030);
            That(state.Body[7] == 0 && U32(state.Body, 2) == expectedExpiry - now.ToUnixTimeSeconds(),
                "失败后重连仍可取出，期限与模板槽独立");
            peer.Expect(1, 1025, [1]);
            peer.Barrier();
        }
        // 同一角色和数据库保留原续期箱覆盖，再核历史过期的原2020春节九珠箱。
        clock.Now = DateTimeOffset.FromUnixTimeSeconds(Math.Max(now.ToUnixTimeSeconds(), spring.MaximumExpiration.Value + 1));
        byte[] springReplay;
        using (var peer = Open(fixture))
        {
            peer.Select();
            var initialSpring = Box(peer, spring.Index);
            That(initialSpring.Body.Length == 8 && initialSpring.Body[1] == 0 && initialSpring.Body[6] == 1 &&
                initialSpring.Body[7] == 0 && U32(initialSpring.Body, 2) == 0 &&
                fixture.Query("SELECT expires_at FROM character_collectbox_expirations WHERE character_id=$p0 AND box_index=$p1",
                    created.Id, spring.Index) is [[long savedSpringExpiry]] && savedSpringExpiry == springHistoricalExpiry,
                "九珠历史过期库进城仍发永久位1剩余0，历史记录不被重写");

            peer.Send(1024, Add(spring.Index, springSourceSlot, springSlot.ItemId));
            Delta(peer, springSourceSlot, springCount == 1 ? -1 : springSlot.ItemId, springCount - 1);
            ValidateState(peer.Expect(0, 1030), spring.Index, springSlot.ItemId, selected: false, permanent: true);
            peer.Expect(1, 1024, [1]);
            peer.Send(1025, Remove(spring.Index, springSlot.ItemId));
            Delta(peer, springSourceSlot, springSlot.ItemId, springCount);
            var removedSpring = peer.Expect(0, 1030);
            That(removedSpring.Body.Length == 8 && removedSpring.Body[7] == 0 && removedSpring.Body[6] == 1 &&
                U32(removedSpring.Body, 2) == 0, "九珠取下发布空列表并保持常驻期限");
            peer.Expect(1, 1025, [1]);
            peer.Send(1024, Add(spring.Index, springSourceSlot, springSlot.ItemId));
            Delta(peer, springSourceSlot, springCount == 1 ? -1 : springSlot.ItemId, springCount - 1);
            var readdedSpring = peer.Expect(0, 1030);
            ValidateState(readdedSpring, spring.Index, springSlot.ItemId, selected: false, permanent: true);
            springReplay = readdedSpring.Body;
            peer.Expect(1, 1024, [1]);
            peer.Barrier();
        }
        using (var peer = Open(fixture))
        {
            peer.Select();
            Bytes(Box(peer, spring.Index).Body, springReplay, "九珠正常重连从真实库回放相同永久位和珠列表");
            peer.Send(1025, Remove(spring.Index, springSlot.ItemId));
            Delta(peer, springSourceSlot, springSlot.ItemId, springCount);
            var removedSpring = peer.Expect(0, 1030);
            That(removedSpring.Body[7] == 0 && removedSpring.Body[6] == 1 && U32(removedSpring.Body, 2) == 0 &&
                fixture.Query("SELECT expires_at FROM character_collectbox_expirations WHERE character_id=$p0 AND box_index=$p1",
                    created.Id, spring.Index) is [[long savedSpringExpiry]] && savedSpringExpiry == springHistoricalExpiry,
                "九珠重连后正常取回，历史期限仍独立保存");
            peer.Expect(1, 1025, [1]);
            peer.Barrier();
        }
        That(fixture.Query("SELECT count(*) FROM character_collectbox_slots WHERE character_id=$p0", created.Id) is [[0L]] &&
            fixture.Query("SELECT selected_box FROM character_collectbox_state WHERE character_id=$p0", created.Id)
                is [[long persistedSelection]] && persistedSelection == box.Index &&
            fixture.Query("PRAGMA integrity_check") is [["ok"]] && fixture.Query("PRAGMA foreign_key_check").Length == 0,
            "完整链路最终状态、选择和数据库外键一致");

        string Snapshot() =>
            fixture.Snapshot("SELECT id,revision FROM characters WHERE id=$p0", created.Id) +
            fixture.Snapshot("SELECT * FROM character_collectbox_state WHERE character_id=$p0", created.Id) +
            fixture.Snapshot("SELECT * FROM character_collectbox_slots WHERE character_id=$p0 ORDER BY box_index,slot_index", created.Id) +
            fixture.Snapshot("SELECT * FROM character_collectbox_expirations WHERE character_id=$p0 ORDER BY box_index", created.Id) +
            fixture.Snapshot("SELECT item_uid,item_core FROM character_inventory_items WHERE character_id=$p0 ORDER BY item_uid", created.Id) +
            fixture.Snapshot("SELECT list_type,slot_index,item_uid FROM character_inventory_slots WHERE character_id=$p0 ORDER BY list_type,slot_index", created.Id) +
            fixture.Snapshot("SELECT action_name,list_type,slot_index,count_before,count_after FROM inventory_audit_log WHERE character_id=$p0 ORDER BY audit_id", created.Id);
    }

    static async Task RunEpicAsync(ServerOptions source, string root, TcpTestResources resources)
    {
        var items = resources.ItemResources;
        var box = items.CollectBoxes.Get(3);
        var templates = box.Slots.Where(slot => slot.ItemId > 0).Take(3).Select(slot => items.Items.Get(slot.ItemId)).ToArray();
        var now = DateTimeOffset.UtcNow;
        await using var fixture = new TcpTestFixture(source, Path.Combine(root, "epic-collection"), resources: resources);
        var old = new CharacterRepository(fixture.Database);
        var updated = new CharacterRepository(fixture.Database, epicCollection: items.EpicCollection);
        ushort slot;
        var owners = new AccountOwners();
        using (var owner = owners.Acquire(fixture.Options.DevelopmentAccount, () => { }))
        {
            var character = old.Create(owner, new("EpicCollect", resources.Towns.Room, resources.Towns.InitialReturn) { AcceptedStoryLevel = 1 });
            slot = character.Slot;
            var alt = old.Create(owner, new("EpicOther", resources.Towns.Room, resources.Towns.InitialReturn));
            var stock = alt.Inventory with
            {
                AccountCargo = alt.Inventory.AccountCargo with { Capacity = 8 },
                Items = alt.Inventory.Items.AddRange(new InventoryItem[]
                {
                    new(0, new(InventoryListType.PersonalCargo, 0), InventoryRewardGrantService.Create(templates[0], 1, now, 0, 0)),
                    new(0, new(InventoryListType.AccountCargo, 0), InventoryRewardGrantService.Create(templates[1], 1, now, 0, 0))
                })
            };
            old.CommitInventory(owner, alt, new(alt.Inventory, stock, "legacy_warehouse_fixture"));
            character = Award(old, owner, old.LoadCharacter(owner, slot), templates[0]);
            That(updated.BackfillEpicCollection() == 1 && updated.BackfillEpicCollection() == 0,
                "首次补录实际取得史诗，重复启动不再写");
            fixture.Sql("""
                CREATE TRIGGER epic_warehouse_marker_failure BEFORE INSERT ON schema_metadata
                WHEN NEW.key LIKE 'epic_collection_owned_opening_v2:%'
                BEGIN SELECT RAISE(ABORT,'warehouse rollback'); END
                """);
            Reject<Microsoft.Data.Sqlite.SqliteException>(() => updated.BackfillEpicWarehouseCollection(),
                "仓库完成标记失败时回滚当次史诗收录");
            That(updated.LoadCharacter(owner, slot).Inventory.EpicCollection.SetEquals([templates[0].Id]),
                "仓库补录失败保留旧收录，未留下部分补录");
            fixture.Sql("DROP TRIGGER epic_warehouse_marker_failure");
            That(updated.BackfillEpicWarehouseCollection() == 1 && updated.BackfillEpicWarehouseCollection() == 0,
                "两类仓库按账号补录并去重，重复启动不再写");
            character = updated.LoadCharacter(owner, slot);
            character = Award(updated, owner, character, templates[1]);
            int[] expected = [templates[0].Id, templates[1].Id];
            That(character.Inventory.EpicCollection.SetEquals(expected) &&
                updated.LoadCharacter(owner, alt.Slot).Inventory.EpicCollection.SetEquals(expected), "收录即时生效且账号内跨角色共享");
            fixture.Sql("CREATE TRIGGER epic_history_test BEFORE INSERT ON account_epic_collection BEGIN SELECT RAISE(ABORT, 'test rollback'); END");
            Reject<Microsoft.Data.Sqlite.SqliteException>(() => Award(updated, owner, character, templates[2]), "收录失败回滚原背包写入");
            fixture.Sql("DROP TRIGGER epic_history_test");
            That(updated.LoadCharacter(owner, slot).Inventory.Items.All(item => item.Core.ItemId != templates[2].Id),
                "回滚没有留下未收录的装备");
        }
        using (var other = owners.Acquire("epic-unrelated", () => { }))
        {
            var character = old.Create(other, new("EpicStranger", resources.Towns.Room, resources.Towns.InitialReturn));
            That(updated.LoadCharacter(other, character.Slot).Inventory.EpicCollection.IsEmpty, "其它账号未获收录");
            const int oldBead = 490705309;
            fixture.Sql("INSERT INTO character_collectbox_slots(character_id,account,box_index,slot_index,item_id) VALUES($p0,$p1,8,0,$p2)",
                character.Id, other.Account, oldBead);
            That(updated.ReturnLegacyCollectBoxes(items.Items, now) == 1 &&
                updated.ReturnLegacyCollectBoxes(items.Items, now) == 0, "旧宝珠返还仅执行一次");
            That(fixture.Query("""
                SELECT json_extract(i.item_core,'$.ItemId') FROM mailbox_messages m
                JOIN mailbox_attachments a ON a.mail_id=m.mail_id JOIN character_inventory_items i ON i.item_uid=a.item_uid
                WHERE m.recipient_id=$p0 AND m.recipient_account=$p1
                """, character.Id, other.Account) is [[long itemId]] && itemId == oldBead &&
                fixture.Query("SELECT count(*) FROM character_collectbox_slots") is [[0L]], "旧槽与返还邮件在同一事务提交");
        }
        await fixture.StartAsync();
        using var peer = Open(fixture);
        peer.Select(slot);
        var displayed = Box(peer, box.Index).Body;
        That(displayed[7] == 2 && U32(displayed, 8) == templates[0].Id && U32(displayed, 12) == templates[1].Id,
            "选择角色时原生收集箱显示两件史诗");
        peer.Send(1023, [box.Index]);
        peer.Expect(1, 1023, [box.Index, box.Index]);
        That(peer.Expect(0, 1030).Body[7] == 2, "选择史诗箱展示已收录装备");
        peer.Send(1024, Add(box.Index, 0, templates[0].Id));
        peer.Expect(1, 1024, [0, 95, 0]);
        peer.Barrier();

        Character Award(CharacterRepository repository, AccountOwners.Lease owner, Character before, ItemTemplate template)
        {
            var result = InventoryRewardGrantService.TryGrantBatch(before, [new(template.Id, 1)], items.Items,
                items.GoldLimits, items.EpicPieces, now);
            return repository.CommitInventory(owner, before, result.Plan ?? throw new InvalidDataException("史诗收集测试发奖失败"));
        }
    }

    static WirePacket Box(TcpPeer peer, byte box) => peer.CollectBoxes.Single(packet => packet.Body[0] == box);

    static void ValidateState(WirePacket packet, byte box, int itemId, bool selected, bool permanent = false)
    {
        That(packet.Kind == 0 && packet.Opcode == 1030 && packet.Body.Length == 12 &&
            packet.Body[0] == box && packet.Body[1] == (selected ? 1 : 0) && packet.Body[6] == (permanent ? 1 : 0) &&
            (!permanent || U32(packet.Body, 2) == 0) && packet.Body[7] == 1 && BinaryPrimitives.ReadInt32LittleEndian(packet.Body.AsSpan(8)) == itemId,
            "COLLECT_BOX变更通知包含精确箱、选择、期限与物品序列");
    }

    static void Delta(TcpPeer peer, ushort slot, int itemId, int count)
    {
        var body = peer.Expect(0, 14).Body;
        That(body.Length == 126 && body[0] == 0 && U16(body, 1) == 1 && U16(body, 3) == slot &&
            BinaryPrimitives.ReadInt32LittleEndian(body.AsSpan(5)) == itemId &&
            (itemId == -1 || BinaryPrimitives.ReadInt32LittleEndian(body.AsSpan(9)) == count),
            "收集箱只发布真实主背包差量");
    }

    static byte[] Add(byte box, ushort slot, int itemId, byte reserved = 0) => Build(writer =>
    {
        writer.Write(box);
        writer.Write(reserved);
        writer.Write(slot);
        writer.Write(itemId);
    });

    static byte[] Remove(byte box, int itemId) => Build(writer =>
    {
        writer.Write(box);
        writer.Write(itemId);
    });

    static Character Grant(Character character, ItemTemplate template, int count, DateTimeOffset now, EpicPieceCatalog pieces)
    {
        var result = InventoryRewardGrantService.TryGrantCore(character,
            InventoryRewardGrantService.Create(template, count, now, shopExpiration: true), template, pieces, now);
        if (!result.Accepted)
            throw new InvalidDataException("TCP收集箱物品无法进入普通背包: " + template.Id);
        return character with { Inventory = result.Plan!.After };
    }

    sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }
}
