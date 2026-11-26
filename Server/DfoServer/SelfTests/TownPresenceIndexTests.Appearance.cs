using System.Buffers.Binary;
using DfoServer.Game.Accounts;
using DfoServer.Game.Characters;
using DfoServer.Game.Events;
using DfoServer.Game.Guild;
using DfoServer.Game.Inventory.Models;
using DfoServer.Game.Settings;
using DfoServer.GameWorld.Events;
using DfoServer.GameWorld.Items;
using DfoServer.GameWorld.Towns;
using DfoServer.Network;
using DfoServer.Network.Projection;
using static DfoServer.Testing.TestCheck;

namespace DfoServer;

internal static partial class TownPresenceIndexTests
{
    sealed class AppearanceClock(DateTimeOffset now) : TimeProvider
    {
        internal DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    internal static async Task RunAppearanceAsync(TownCatalog towns, AdventurerBenefitCatalog benefits)
    {
        int before = Count;
        var clock = new AppearanceClock(DateTimeOffset.FromUnixTimeSeconds(1800000000));
        long expiry = clock.Now.ToUnixTimeSeconds() + 1;
        var configuration = AdventurerBenefitConfiguration.Default with
        { ReturningUntil = AdventurerBenefitConfiguration.Default.ReturningUntil.Add("presence-index-701", expiry) };
        var settings = new GameDebugSettings
        { AdventurerBenefits = new(benefits, configuration, _ => { }) };
        var presence = new TownPresence(towns, clock: clock, debugSettings: settings);
        var owners = new AccountOwners();
        await using var source = new Peer(owners, presence, 701);
        await using var target = new Peer(owners, presence, 702);
        var set = new EchonSet(1, 3, 1, 2, 0, 0, 1);
        var core = new EchonEquipmentState(1, 2, 0, set.Index, set.Grade)
            .Apply(new(101, ItemKind.Equipment, 1)) with { EchonSet = set };
        var role = new Character(701, 0, "CachedActor", 1, towns.InitialReturn, null)
        {
            Guild = new(1, "CacheGuild", 1, 1, "Master", "", 0, 0) { Appearance = new(1, 2, 3) },
            Inventory = new([new(1, new(InventoryListType.Main, 0), core)])
        };
        presence.Join(source.Owner, source.Sender, role);
        presence.Join(target.Owner, target.Sender, new(702, 0, "CachePeer", 1, towns.InitialReturn, null));
        await target.Drain();
        ReadOnlyMemory<byte> Actor() => target.Sent.Single(row => row.Opcode == 2 && row.Body.Span[0] == 0).Body;
        var original = Actor();
        byte[] saved = original.ToArray();
        That(BinaryPrimitives.ReadUInt16LittleEndian(original.Span[^37..]) == 1, "缓存初始Actor保留回归身份");

        async Task<ReadOnlyMemory<byte>> UnseenMove()
        {
            // 清掉接收方known，但保留同一成员：Move必须仍能补全Actor、光环与套装。
            await target.Sender.ClearScene(SceneActorClear.Preserve);
            target.Sent.Clear();
            role = role with { Revision = role.Revision + 1, Position = role.Position with { X = (ushort)(role.Position.X + 1) } };
            presence.Move(source.Owner, source.Sender, role, 177);
            await target.Drain();
            That(target.Sent.Where(row => row.Opcode != 1347).Select(row => row.Opcode)
                .SequenceEqual(new ushort[] { 2, 2, 1282, 22 }), "移动补实体保留Actor、光环、套装、位置顺序");
            var position = target.Sent.Single(row => row.Opcode == 22).Body;
            That(BinaryPrimitives.ReadUInt16LittleEndian(position.Span[2..]) == role.Position.X &&
                BinaryPrimitives.ReadUInt16LittleEndian(position.Span[7..]) == 177 && target.Sender.PendingBytes == 0,
                "缓存不冻结坐标和速度，补实体后完整归还字节预算");
            return Actor();
        }

        for (int i = 0; i < 3; i++)
            That((await UnseenMove()).Equals(original), "同秒纯移动复用原只读Actor而非重建");
        role = role with { Emotion = 7 };
        presence.Refresh(source.Owner, source.Sender, role, adventureName: "Changed", broadcast: false);
        var refreshed = await UnseenMove();
        That(!refreshed.Equals(original) && BinaryPrimitives.ReadUInt16LittleEndian(refreshed.Span[119..]) == 7,
            "静默刷新立即失效外观缓存，下一移动补实体使用新心情与昵称");
        That((await UnseenMove()).Equals(refreshed), "刷新后的外观可继续复用");
        settings.PremiumPcRoom = true;
        var pcRoom = await UnseenMove();
        That(!pcRoom.Equals(refreshed) && !pcRoom.Span.SequenceEqual(refreshed.Span), "同秒网吧开关变化不沿用旧Actor");
        clock.Now = clock.Now.AddSeconds(1);
        var expired = await UnseenMove();
        That(BinaryPrimitives.ReadUInt16LittleEndian(expired.Span[^37..]) == 0 && !expired.Equals(pcRoom),
            "ReturningUntil精确到期秒重建Actor并清除回归身份");
        That(original.Span.SequenceEqual(saved), "更新缓存不修改已投递旧包体");
        role = role with { Emotion = 8 };
        var changedWithoutRefresh = await UnseenMove();
        That(BinaryPrimitives.ReadUInt16LittleEndian(changedWithoutRefresh.Span[119..]) == 8,
            "即使同秒未显式Refresh，Actor输入变化也会重建缓存");
        Console.WriteLine($"PASS {Count - before} 城镇移动外观缓存、首次补实体与到期边界断言");
    }
}
