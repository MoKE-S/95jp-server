using System.Diagnostics;
using System.Buffers.Binary;
using DfoServer.GameWorld.Towns;
using DfoServer.GameWorld.Dungeons;
using Microsoft.Data.Sqlite;
using DfoServer.Game.Guild;
using DfoServer.Game.Session;
using DfoServer.Network.Handlers;
using DfoServer.Network.Builders;
using DfoServer.Game.Dungeons;
using static DfoServer.Testing.TcpPeer;
using static DfoServer.Testing.TestCheck;

namespace DfoServer.Testing;

internal static partial class PartyDungeonTcpTests
{
    sealed class WaveAuthority : DungeonCombatAuthority { }

    static void CheckWaveBoundary()
    {
        var identity = new DungeonRunIdentity(4, 0, 1, Guid.NewGuid(), 1);
        var death = ConfirmedDungeonMonsterDeath.Issue(new WaveAuthority(), identity, Guid.NewGuid(), 2, 1);
        var map = new DungeonMap("map", new(1, 2), 3, "fixture/empty.map");
        var empty = new GrowthWaveStep(new("fixture", "wire", 1, 1, 0), null);
        var gold = new DungeonGroundObject(death.EventId, identity, new(2, 11, map, 0, 0, 1), new DungeonGroundContent(null, 90));
        var equipment = new DungeonGroundObject(death.EventId, identity, new(2, 12, map, 0, 0, 2),
            new DfoServer.Game.Inventory.Models.ItemCore(3145, DfoServer.GameWorld.Items.ItemKind.Equipment, 0));
        var frozen = new FrozenDungeonGroundDeath(death, identity, map, [gold, equipment], "fixture");
        var mixed = empty with { Loot = frozen };
        var miss = empty with { Loot = new FrozenDungeonGroundDeath(death, identity, map, [], "fixture") };
        That(GameSession.EmptyDeathPrefix([empty, miss, empty], false) == 3, "无预留与已确定空集合均可提前发布");
        That(GameSession.EmptyDeathPrefix([empty, mixed, empty], false) == 1 &&
            GameSession.EmptyDeathPrefix([mixed, empty], false) == 0, "有掉落时不可越过它发布后项");
        That(GameSession.EmptyDeathPrefix([empty, null!, miss], false) == 1 &&
            GameSession.EmptyDeathPrefix([empty, miss], true) == 0, "延迟抽样和任务材料不确定性截断前缀");
        var full = DungeonHandler.VisibleWaveDrops(frozen.Grounds, null);
        var partial = DungeonHandler.VisibleWaveDrops(frozen.Grounds, [11]);
        That(full.Count == 2 && full[0].GoldAmount == 90 && full[1].ObjectKey == 12 &&
            partial.Count == 1 && partial[0].ObjectKey == 12 && ReferenceEquals(partial[0].Core, equipment.Core),
            "背包拒收、部分入包时保留未拾物品原核心和地面键");
        That(DungeonHandler.VisibleWaveDrops(frozen.Grounds, [11, 12]).Count == 0 &&
            DungeonHandler.VisibleWaveDrops(frozen.Grounds, [13]).Count == 2, "只按本次真实键过滤");
        foreach (ushort key in new ushort[] { 1, 255, 256, 65535 })
            That(DungeonPackets.MonsterDeath(key, []).SequenceEqual(new byte[] { (byte)key, (byte)(key >> 8), 0, 0, 0, 0, 255, 0, 0 }),
                "空行快速编码保持小端怪物键、零行和原尾字节");
    }

    internal static async Task RunGrowthWaveAsync(ServerOptions source, string root, TcpTestResources resources)
    {
        CheckWaveBoundary();
        var rooms = DungeonRoomCatalog.Load(resources.Archive, resources.Towns.Geometry);
        rooms.TestRoomTransform = room =>
        {
            if (room.Monsters.FirstOrDefault(monster => monster.RankKind == "[normal]") is not { } normal) return room;
            // 合成普通怪仅进入本轮测试目录，保持原生入场、地图、掉落与队伍链路。
            const int extra = 18;
            var monsters = room.Monsters.Concat(Enumerable.Repeat(normal with { Team = 100 }, extra)).ToArray();
            var teams = room.MonsterTeams is not { } original ? null : room.Monsters.Select((monster, index) =>
                index < original.Count ? original[index] : monster.Team ?? 100).Concat(Enumerable.Repeat(100, extra)).ToArray();
            return room with { Monsters = monsters, MonsterTeams = teams };
        };
        const int kills = 16;
        var serial = await MeasureAsync(false);
        var wave = await MeasureAsync(true);
        foreach (int size in new[] { 1, 2 })
        {
            await GuildWaveAsync(size, true);
            await GuildWaveAsync(size, false);
            await GuildWaveAsync(size, true, "valid");
            await GuildWaveAsync(size, true, "expired");
            await GuildWaveAsync(size, true, "left");
            await GuildWaveAsync(size, true, "pickup");
        }
        await GuildWaveAsync(2, true, "mixed");
        await GuildWaveAsync(1, true, "rollback");
        Console.WriteLine($"DEATH_WAVE_WIRE deaths={kills} members=2 baseline_first_ms={serial.First:F3} baseline_last_ms={serial.Last:F3} wave_first_ms={wave.First:F3} wave_last_ms={wave.Last:F3}");

        async Task GuildWaveAsync(int size, bool batch, string mode = "plain")
        {
            int expected = batch ? kills : 1;
            // 仅本轮按怪物键交替分配空计划与必掉一堆金币；实际击杀顺序在读到地图后固定。
            bool mixed = mode == "mixed";
            static DungeonDropGenerationPlan FixedDrops(DungeonPlannedMonster monster) =>
                (monster.ObjectKey & 1) == 0 ? new("fixture/empty", []) :
                new("fixture/gold", [new(1, null, 1, 1, new DungeonDropGoldReference(94, 100, 0), ProbabilityDenominator: 1)]);
            await using var fixture = new TcpTestFixture(source with { DungeonKillWaveEnabled = batch },
                Path.Combine(root, (batch ? "guild-wave-" : "guild-serial-") + size + mode), resources: resources)
                { DungeonRooms = rooms, MonsterDrops = mixed ? FixedDrops : null };
            var frozen = new TaskCompletionSource<GameSession>(TaskCreationOptions.RunContinuationsAsynchronously);
            var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            GameSession.DungeonDeathWave[]? observed = null;
            DungeonHandler.KillInterleave.Value = (session, waves) =>
            {
                observed = waves;
                frozen.TrySetResult(session);
                return resume.Task.WaitAsync(timeout.Token);
            };
            try { await fixture.StartAsync(); }
            finally { DungeonHandler.KillInterleave.Value = null; }
            using var master = Open(fixture, "gwmaster");
            master.Create("WaveMaster");
            fixture.Sql("""
                INSERT INTO guilds(guild_id,name,address,master_character_id,created_at_unix) VALUES(71,'波次','wave-guild',$p0,1000);
                INSERT INTO guild_members(guild_id,character_id,grade,joined_at_unix) VALUES(71,$p0,1,1000);
                """, master.Id);
            if (mode != "plain") fixture.Sql("INSERT INTO guild_benefits(guild_id,type,value,expires_unix) VALUES(71,1,50,$p0)", DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 600);
            using var party = new Coop(fixture, resources, "gw" + size, new Location(38, 2, 1085, 249), [3145], 94, size,
                beforeSelect: id => fixture.Sql("INSERT INTO guild_members(guild_id,character_id,grade,joined_at_unix,contribution) VALUES(71,$p0,4,1000,50)", id));
            if (mode is "pickup" or "rollback" or "mixed") foreach (var peer in party.Peers)
            {
                string nonce = new('a', 32);
                peer.Send(870, System.Text.Encoding.ASCII.GetBytes($"95_HELPER_CAPS/2 {nonce} {peer.Id}"));
                peer.Expect(0, 1709);
                var text = System.Text.Encoding.ASCII.GetBytes($"#95-helper/1 {nonce} {peer.Id} pickup 1");
                var body = new byte[11 + text.Length];
                body[0] = 3;
                BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(7), (uint)text.Length);
                text.CopyTo(body, 11);
                peer.Send(17, body);
                That(System.Text.Encoding.UTF8.GetString(peer.Expect(0, 1709).Body).Contains("|ok|1"), "真实助手直拾开启");
            }
            if (size > 1) party.Join();
            if (size == 1)
            {
                party.Peers[0].Send(15, new byte[4]); party.All();
                party.Peers[0].Send(16, Coop.Selection(3,0)); party.ReadEntry(party.All());
            }
            else party.Enter(3, 0);
            party.Load();
            var leader = party.Peers[0];
            var map = party.Map;
            var offsets = Enumerable.Range(0, map[18]).Select(i => 19 + i * 22)
                .Where(i => map[i + 13] <= 1 && map[i + 14] == 0).Take(expected).ToArray();
            if (mixed)
            {
                var empty = offsets.Where(i => (U16(map, i + 6) & 1) == 0).ToArray();
                var gold = offsets.Except(empty).ToArray();
                That(empty.Length >= 3 && gold.Length > 0, "固定序列必须包含前缀空怪、金币怪与后续空怪");
                offsets = [.. empty.Take(2), .. gold, .. empty.Skip(2)];
            }
            var keys = offsets.Select(i => U16(map, i + 6)).ToArray();
            var contribution = party.Peers.ToDictionary(p => p.Id, p => Convert.ToInt64(fixture.Query(
                "SELECT contribution FROM guild_members WHERE character_id=$p0", p.Id)[0][0]));
            leader.SendDeathBurst(offsets.Select(i => FormalDungeonTcpTests.Death(U16(map, i + 6), leader.Id, map[i + 12])));
            GameSession[] members;
            int prefix = 0;
            try
            {
                var owner = await frozen.Task.WaitAsync(timeout.Token);
                if (batch) That(fixture.Query("SELECT count(*) FROM character_dungeon_growth_receipts") is [[0L]], $"批次屏障前不能已有逐怪提交 {size}/{mode}");
                if (batch)
                {
                    That(observed is not null && observed.Length == size, "屏障携带每个成员独立的冻结结果");
                    prefix = observed!.Min(w => w.Inputs.TakeWhile(step => step is not null && (step.Loot is null || step.Loot.Grounds.IsEmpty)).Count());
                    That(observed!.All(w => w.PrefixCount == prefix), "无任务夹具只取全队连续空前缀");
                    if (mixed)
                    {
                        That(prefix > 0 && prefix < expected && prefix == 2 && observed!.All(w =>
                            w.Direct && w.Deferred && w.Inputs.Length == expected && w.Inputs.Select((step, i) =>
                                (keys[i] & 1) == 0 ? step is { Loot.Grounds.IsEmpty: true } :
                                step?.Loot?.Grounds is [{ GoldAmount: 100 }]).All(ok => ok)),
                            "两人冻结实测必须为两只空怪、固定金币、后续空怪，且仅前两帧提前发布");
                    }
                    foreach (var peer in party.Peers)
                        foreach (var key in keys.Take(prefix))
                        {
                            var frame = peer.Expect(0, 38);
                            That(frame.Body.SequenceEqual(new byte[] { (byte)key, (byte)(key >> 8), 0, 0, 0, 0, 255, 0, 0 }),
                                "写入前只允许原字节的空死亡通知");
                        }
                    foreach (var peer in party.Peers)
                        peer.NoFrame(20, "冻结屏障前无后缀、经验或入包帧", (0, 38), (0, 37), (0, 14));
                }
                members = owner.PartyDungeon?.Members.Select(m => m.Actor.Session).ToArray() ?? [owner];
                That(members.Length == size, "原单人或双人实例");
                That(members.All(m => m.Selected?.Guild is { Id: 71, Grade: 4 }), "进图前全员属于原公会");
                if (mode == "rollback")
                {
                    // 冻结后制造真实 revision 冲突；没有任何资产提交可供后缀发布。
                    fixture.Sql("UPDATE characters SET revision=revision+1 WHERE id=$p0", leader.Id);
                    resume.TrySetResult();
                    leader.Closed();
                    That(fixture.Query("SELECT count(*) FROM character_dungeon_growth_receipts") is [[0L]] &&
                        fixture.Query("SELECT count(*) FROM character_dungeon_drop_pickups") is [[0L]],
                        "基准冲突回滚后无成长或直拾回执，也未向连接补发后缀");
                    return;
                }
                fixture.Sql("UPDATE guild_members SET grade=3,contribution=contribution+10 WHERE guild_id=71 AND grade=4");
                foreach (var member in members)
                {
                    var prior = member.Selected!;
                    That(member.TryDeliverGuildManagement(prior.Id, new(GuildManagementNoticeKind.Progress, 71)) &&
                        ReferenceEquals(member.Selected, prior), "波次冻结后进度刷新不替换角色");
                    That(member.TryDeliverGuildManagement(prior.Id, new(GuildManagementNoticeKind.Refresh, 71)) &&
                        member.Selected?.Guild?.Grade == 3 && member.Selected == prior with { Guild = member.Selected.Guild },
                        "波次冻结后仅会籍投影变化");
                }
                if (mode == "expired") fixture.Sql("UPDATE guild_benefits SET expires_unix=1");
                if (mode == "left") fixture.Sql("DELETE FROM guild_members WHERE grade=3");
                if (batch) That(fixture.Query("SELECT count(*) FROM character_dungeon_growth_receipts") is [[0L]], "公会刷新完成后才放行成长提交");
            }
            finally { resume.TrySetResult(); }
            foreach (var peer in party.Peers)
            {
                peer.SendBarrier();
                int growth = 0, grades = 0, visuals = prefix;
                bool barrier = false;
                for (int n = 0; n < 100; n++)
                {
                    var frame = peer.Read();
                    if (frame is { Kind: 1, Opcode: 1347 }) { barrier = true; break; }
                    if (frame is { Kind: 0, Opcode: 127 } && frame.Body is [3]) grades++;
                    if (frame is { Kind: 0, Opcode: 37 }) growth++;
                    if (frame is { Kind: 0, Opcode: 38 })
                        That(growth == 0 && visuals < keys.Length && U16(frame.Body, 0) == keys[visuals++], "死亡按序且先于经验");
                }
                long? credited = null;
                if (mode != "plain")
                {
                    var receipts = fixture.Query("SELECT bonuses FROM guild_experience_receipts WHERE character_id=$p0", peer.Id);
                    var bonuses = receipts.Select(row => System.Text.Json.JsonSerializer.Deserialize<DfoServer.Game.Characters.ExperienceBonuses>((string)row[0]!)!).ToArray();
                    That(bonuses.Length == kills && bonuses.All(value =>
                        (value.Amount(DfoServer.GameWorld.Characters.ExperienceBonusSource.Guild) > 0) == (mode is "valid" or "pickup" or "mixed")), $"每一只按真实权益提交 {mode}");
                    credited = bonuses.Sum(value => (long)value.Total);
                }
                if (mode == "left") That(barrier && members.Single(m => m.Selected?.Id == peer.Id).Selected?.Guild is null, "波尾保留退会结果");
                else That(barrier && grades == 1 && members.Single(m => m.Selected?.Id == peer.Id).Selected?.Guild?.Grade == 3 &&
                    fixture.Query("SELECT grade,contribution FROM guild_members WHERE character_id=$p0", peer.Id) is [[3L, long after]] && after == contribution[peer.Id] + 10,
                    $"成长不回滚会籍，职位通知恰一次且屏障可达 size={size} batch={batch} grades={grades} barrier={barrier}");
                That(growth == 1 && fixture.Query("""
                    SELECT count(*),sum(amount),max(after_experience)-min(before_experience)
                    FROM character_dungeon_growth_receipts WHERE character_id=$p0
                    """, peer.Id) is [[long count, long amount, long delta]] && count == expected && amount > 0 && (credited ?? amount) == delta && visuals == expected,
                    $"交错后每人一次经验且逐怪回执完整 mode={mode} size={size} batch={batch} growth={growth} visuals={visuals}");
            }
        }

        async Task<(double First, double Last)> MeasureAsync(bool coalesce)
        {
            await using var fixture = new TcpTestFixture(source with { DungeonKillWaveEnabled = coalesce },
                Path.Combine(root, coalesce ? "party-wave" : "party-serial"), resources: resources) { DungeonRooms = rooms };
            var tailReady = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            bool observeTail = false;
            DungeonHandler.KillInterleave.Value = (_, waves) =>
            {
                if (Volatile.Read(ref observeTail)) tailReady.TrySetResult(waves![0].PrefixCount);
                return Task.CompletedTask;
            };
            try { await fixture.StartAsync(); }
            finally { DungeonHandler.KillInterleave.Value = null; }
            using var party = new Coop(fixture, resources, coalesce ? "wave" : "serial", new Location(38, 2, 1085, 249), [3145], 94, 2);
            party.Join();
            party.Enter(3, 0);
            party.Load();
            var map = party.Map;
            int[] offsets = Enumerable.Range(0, map[18]).Select(i => 19 + i * 22)
                .Where(i => map[i + 13] <= 1 && map[i + 14] == 0).Take(kills + 5).ToArray();
            That(offsets.Length >= kills + 2, "夹具包含足够普通怪供波次与断线用例");
            var leader = party.Peers[0];
            byte[] Report(int offset) => FormalDungeonTcpTests.Death(U16(map, offset + 6), leader.Id, map[offset + 12]);
            var expected = offsets.Take(kills).Select(offset => U16(map, offset + 6)).ToArray();
            long started = Stopwatch.GetTimestamp();
            leader.SendDeathBurst(offsets.Take(kills).Select(Report));
            var leaderDeaths = ReadVisuals(leader, expected, started, out var expDuringVisuals);
            _ = ReadVisuals(party.Peers[1], expected, started, out _);
            var replies = party.All();
            That(replies[0].Count(packet => packet is { Kind: 0, Opcode: 37 }) + expDuringVisuals == (coalesce ? 1 : kills),
                "逐只模式逐怪同步经验，合批模式只同步一次");
            That(CountReceipts() == 2L * kills, "每个队员持有逐怪成长回执");

            if (coalesce)
            {
                using var held = new SqliteConnection($"Data Source={fixture.Database};Pooling=False");
                held.Open();
                var tail = offsets.Skip(kills).Take(2).ToArray();
                var tailKeys = tail.Select(offset => U16(map, offset + 6)).ToArray();
                int early;
                using (var blocker = held.BeginTransaction(deferred: false))
                {
                    Volatile.Write(ref observeTail, true);
                    leader.SendDeathBurst(tail.Select(Report));
                    early = await tailReady.Task.WaitAsync(TimeSpan.FromSeconds(5));
                    foreach (var peer in party.Peers)
                        ReadVisuals(peer, tailKeys[..early], started, out _);
                    That(CountReceipts() == 2L * kills, "写锁未释放时双方已收到全部确定空前缀，数据库未新增回执");
                    // 另一队员断线， leader 同时送入取物、进门和结果请求。
                    var pickupBody = new byte[20];
                    BinaryPrimitives.WriteUInt32LittleEndian(pickupBody, uint.MaxValue);
                    leader.Send(43, pickupBody);
                    leader.Send(45, new byte[100]);
                    leader.Send(46, DungeonSettlementProtocolTests.Report((leader.Id, 20), (party.Peers[1].Id, 20)));
                    party.Peers[1].Dispose();
                    blocker.Rollback();
                }
                var after = Drain(leader);
                That(after.Where(p => p is { Kind: 0, Opcode: 38 }).Select(p => U16(p.Body, 0)).SequenceEqual(tailKeys.Skip(early)),
                    "解除写锁后只发未发布的后缀，不重发连续空前缀");
                That(CountReceipts() == 2L * (kills + tail.Length), "断线及后继命令前，两名成员的波尾全部持久化");
                var exp = Array.FindIndex(after, packet => packet is { Kind: 0, Opcode: 37 });
                var pickup = Array.FindIndex(after, packet => packet is { Kind: 1, Opcode: 43 });
                var move = Array.FindIndex(after, packet => packet is { Kind: 1, Opcode: 45 });
                That(exp >= 0 && pickup > exp && move > exp, "波尾经验同步先于取物与进门应答");
            }
            return leaderDeaths;

            long CountReceipts() => Convert.ToInt64(fixture.Query("SELECT COUNT(*) FROM character_dungeon_growth_receipts")[0][0]);
        }

        static (double First, double Last) ReadVisuals(TcpPeer peer, ushort[] keys, long started, out int growth)
        {
            double first = 0;
            int next = 0;
            growth = 0;
            while (next < keys.Length)
            {
                var packet = peer.Read();
                if (packet is { Kind: 0, Opcode: 37 }) growth++;
                if (packet is not { Kind: 0, Opcode: 38 }) continue;
                That(U16(packet.Body, 0) == keys[next], "连续死亡按客户端发送顺序确认");
                if (next++ == 0) first = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            }
            return (first, Stopwatch.GetElapsedTime(started).TotalMilliseconds);
        }
    }
}
