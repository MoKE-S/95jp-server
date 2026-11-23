using DfoServer.Game.Accounts;
using DfoServer.Game.Characters;
using DfoServer.Game.Inventory.Models;
using DfoServer.Game.Inventory.Services;
using DfoServer.Persistence;
using static DfoServer.Testing.TcpPeer;
using static DfoServer.Testing.TestCheck;

namespace DfoServer.Testing;

internal static class ItemChangeTcpTests
{
    public static async Task RunAsync(ServerOptions source, string root, TcpTestResources resources)
    {
        const int tool = 490703661, perfume = 490703655;
        var items = resources.ItemResources;
        var pool = items.Items.ItemChange(tool)?.Resolve(perfume);
        That(pool is not null && pool.TotalWeight == 100000 && pool.Select(3999) == perfume &&
            pool.Select(4000) == 490703656 && pool.Select(99999) == 490703658, "PVF 香水组的实际权重边界");
        That(items.Items.ItemChange(10159140)?.Resolve(100980030)?.Select(0) == 100980030 &&
            items.Items.ItemChange(10162692)?.Resolve(115560059)?.Select(0) == 115560058, "真实宠物和装扮对应正确转换组");

        await using var fixture = new TcpTestFixture(source, Path.Combine(root, "item-change"), resources: resources);
        var repository = new CharacterRepository(fixture.Database);
        using var owner = new AccountOwners().Acquire(fixture.Options.DevelopmentAccount, () => { });
        var prepared = CharacterCreation.Prepare("ItemChange", resources.Characters.Get(0), resources.Towns.Room,
            resources.Towns.InitialReturn, resources.Learning.Get);
        var sourceItem = Make(tool, 74);
        var targetItem = Make(perfume, 78);
        var character = repository.Create(owner, prepared with
        {
            Inventory = prepared.Inventory with { Items = [.. prepared.Inventory.Items, sourceItem, targetItem] },
            AcceptedStoryLevel = 1
        });
        await fixture.StartAsync();
        using var peer = Open(fixture);
        peer.Select(character.Slot);
        peer.Send(882, Request(perfume + 50));
        peer.Expect(1, 882, [0, 19, 0]);
        peer.Barrier();
        That(repository.LoadCharacter(owner, character.Slot).Inventory.Find(sourceItem.Position) is not null,
            "不匹配的目标模板不消耗转换道具");

        peer.Send(882, Request(perfume));
        WirePacket? response = null;
        for (int i = 0; i < 20; i++)
        {
            var packet = peer.Read();
            if (packet is { Kind: 1, Opcode: 882 }) { response = packet; break; }
            That(packet.Kind == 0, "转换应答前仅发布库存等通知");
        }
        That(response?.Body is [1, 0, _, _], "服务端返回背包产物实际位置");
        var actual = repository.LoadCharacter(owner, character.Slot).Inventory;
        int resultSlot = U16(response!.Body, 2);
        That(actual.Find(sourceItem.Position)?.Core.ItemId != tool &&
            actual.Find(new(InventoryListType.Main, checked((short)resultSlot))) is { Core: var result } &&
            pool!.Items.Contains(result.ItemId) && result.Count == 1,
            "已落库的转换道具扣除与随机产物一致");
        That(fixture.Query("SELECT count(*) FROM inventory_audit_log WHERE action_name='item_change'") is [[long writes]] && writes >= 2,
            "转换统一写入背包审计");
        peer.Barrier();

        InventoryItem Make(int id, short slot)
        {
            var template = items.Items.Get(id);
            return InventoryRewardGrantService.CreateItem(template, new(InventoryListType.Main, slot),
                InventoryRewardGrantService.Create(template));
        }

        static byte[] Request(int itemId) => Build(w =>
        {
            w.Write((byte)0); w.Write((short)78); w.Write(itemId); w.Write((short)74);
        });
    }
}
