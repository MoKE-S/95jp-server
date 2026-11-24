using System.Buffers.Binary;
using System.Collections.Immutable;
using System.Diagnostics;
using System.Text;
using PvfLib;
using DfoServer.Game.Characters;
using DfoServer.GameWorld.Characters;
using DfoServer.GameWorld.Items;
using DfoServer.Infrastructure;
using DfoServer.Network.Builders;
using DfoServer.Network.Projection;
using static DfoServer.Testing.TestCheck;

namespace DfoServer;

// 官方风格战斗力（cp-official/v1）：乘区公式、段位、CP_SCORE/2 合同与真实PVF词条普查。
internal static class CombatPowerTests
{
    const string Nonce = "0123456789abcdef0123456789abcdef";

    static CharacterStats Level(short strength10, short intelligence10) =>
        new(0, 0, strength10, 0, intelligence10, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0);

    public static void RunCore()
    {
        int before = Count;
        var templates = new Dictionary<int, ItemTemplate>
        {
            [1] = new(1, ItemKind.Equipment, 12, 95, 30, 1, 0, 4, 0, "[free]", ushort.MaxValue, 0, "weapon"),
            [2] = new(2, ItemKind.Equipment, 13, 95, 30, 1, 0, 2, 0, "[free]", ushort.MaxValue, 0, "title"),
        };
        var effects = new Dictionary<int, ImmutableArray<CombatEffectRow>>
        {
            [1] = [new("separate attack", "+", "", 1000), new("physical attack", "+", "", 100),
                new("unique increase damage", "%", "", 20), new("unique increase damage", "%", "", 30),
                new("add absolute damage buff", "%", "all", 20), new("add absolute damage buff", "%", "fire", 10),
                new("fire attack", "+", "", 100), new("physical critical hit", "+", "", 50),
                new("unique increase critical damage", "%", "", 50), new("add increase critical damage", "%", "", 10),
                new("skill attack bonus rate", "%", "", 10), new("all attack bonus rate", "%", "", 5)],
            [2] = [new("add increase damage", "%", "", 8), new("unique increase damage", "%", "", 15)],
        };
        using (var f = new CharacterScoreNoticeTests.Fixture())
        {
            var capture = f.Session.CaptureCharacterScoreNotice("notice", "NoticeHero");
            var snapshot = capture.Snapshot;
            CombatPowerResult Run(Func<int, ImmutableArray<CombatEffectRow>> read, CharacterStats? level) =>
                CombatPowerScore.Calculate(snapshot, level, id => templates[id], read,
                    (_, _) => throw new InvalidDataException("无附魔"), _ => null, _ => []);
            var r = Run(id => effects[id], Level(1000, 0));
            // base = (1000+1)×(1+200/250)×(1.05+0.0045×100)×(1+0.5×53%)÷1.5 = 2279.277
            // 白字 20+10×1.5=35%；黄字 max(30,15)+8=38%；爆伤 50+10=60%；装备 (1+(2.5+1+3.1(+31强化)+5)%)×1.1−1=22.76%
            That(r.BaseScore == 2279 && r.WhiteBp == 3500 && r.YellowBp == 3800 && r.CritDamageBp == 6000 && r.EquipmentBp == 2276,
                "乘区：白字累加、黄字/爆伤取最高另加追加、装备含稀有度/所攻/技攻：" + r);
            That(r.Total == 8340 && r.Grade == 1 && r.GradeName == "开拓" && !r.Partial && r.MainStat == 200 && r.Attack == 1000 &&
                r.CritRate == 53 && r.Element == 100, "总战力=基础×四乘区，段位与中间量");
            That(r.CharacterId == snapshot.Equipment.CharacterId && r.CharacterRevision == snapshot.Equipment.CharacterRevision &&
                r.ObservedAt == snapshot.Equipment.ObservedAt, "战力结果绑定快照身份");
            var reworked = CombatPowerScore.Calculate(snapshot, Level(1000, 0), id => templates[id],
                id => id == 1 ? effects[id].Add(new("physical attack", "%", "", 50, Conditional: true) { Standing = true }).Add(
                    new("skill attack bonus rate", "%", "", 500, Conditional: true)) : effects[id],
                (_, _) => [], _ => null, _ => [],
                new(_ => null, _ => null, () => [new("fire attack", "+", "", 20)]));
            That(!reworked.Partial && reworked.Rework is { EquipmentPoints: 4400, Element: 120, Strength: 300, StrengthRateBp: 5000 } &&
                reworked.Breakdown is { SkillAttackBp: 1000 },
                "重算叠加收录及常驻属性，排除未证实的触发技攻");
            var frames = new List<string>();
            CharacterScoreProjection.Send(f.Session, capture, f.Calculate, _ => null,
                (_, body, _, current) =>
                {
                    if (!current()) return false;
                    int header = BinaryPrimitives.ReadInt32LittleEndian(body);
                    frames.Add(Encoding.ASCII.GetString(body, 8 + header,
                        BinaryPrimitives.ReadInt32LittleEndian(body.AsSpan(4 + header))));
                    return true;
                }, "95c503d2" + Nonce[8..], _ => r, _ => reworked);
            That(frames.Count == 2 && frames[0].Split('|').Length == 39 &&
                frames[0].StartsWith("2r|95c503d2", StringComparison.Ordinal) &&
                frames[1].Split('|').Length == 15 && frames[1].StartsWith("2|95c503d2", StringComparison.Ordinal),
                "协商重算发送39字段，然后回兼容基础帧");
            VerifyEpicBeads(snapshot);
            // 使用真实 token 文档与 metadata 入口，覆盖普通叠加、条件阶梯和 type2 精度。
            var strings = new List<string>();
            string Resolve(int index) => strings[index];
            PvfToken Text(string value, byte type = 6)
            {
                strings.Add(value);
                return new(type, strings.Count - 1);
            }
            PvfToken Tag(string name) => Text("[" + name + "]", 3);
            PvfToken N(int value) => new(0, value);
            PvfToken F(float value) => new(2, BitConverter.SingleToInt32Bits(value));
            CombatPowerResult Parsed(params PvfToken[] tokens)
            {
                var document = new PvfTokenDocument(tokens, Resolve);
                var catalog = new CharacterInvestmentMetadataCatalog(_ => document, Resolve,
                    new Dictionary<int, string> { [1] = "test.equ" }, new Dictionary<int, string>());
                return Run(id => id == 1 ? catalog.ReadCombatEffects(id) : [], Level(1000, 0));
            }
            var ordinary = Parsed(Tag("add absolute damage buff"), N(-1), Text("all"), Text("%"), N(10),
                Tag("add absolute damage buff"), N(-1), Text("all"), Text("%"), N(20),
                Tag("stat"), Text("skill attack bonus rate"), Text("%"), N(10),
                Tag("stat"), Text("skill attack bonus rate"), Text("%"), N(20),
                Tag("stat"), Text("add increase damage"), Text("%"), N(10),
                Tag("stat"), Text("add increase damage"), Text("%"), N(20),
                Tag("stat"), Text("add increase critical damage"), Text("%"), N(10),
                Tag("stat"), Text("add increase critical damage"), Text("%"), N(20),
                Tag("physical attack"), N(10), Tag("physical attack"), N(20));
            That(!ordinary.Partial && ordinary.WhiteBp == 3000 && ordinary.YellowBp == 3000 &&
                ordinary.CritDamageBp == 3000 && ordinary.MainStat == 130 && ordinary.EquipmentBp == 4071,
                "普通白字/黄追/爆追/根声明累加，独立技攻1.1×1.2");
            var conditional = Parsed(Tag("stat by condition"), Text("skill attack bonus rate"), Text("%"), N(10),
                Tag("stat by condition"), Text("skill attack bonus rate"), Text("%"), N(20),
                Tag("if"), Tag("then"),
                Tag("add absolute damage buff"), N(-1), Text("all"), Text("%"), N(10),
                Tag("add absolute damage buff"), N(-1), Text("all"), Text("%"), N(20),
                Tag("/then"), Tag("/if"),
                Tag("add absolute damage buff"), N(-1), Text("all"), Text("%"), N(5));
            That(!conditional.Partial && conditional.WhiteBp == 2500 && conditional.EquipmentBp == 2792,
                "条件阶梯最高档与普通词条独立叠加");
            That(Parsed(Tag("add absolute damage buff"), N(-1), Text("all"), Text("%"), F(10.5f)).WhiteBp == 1050,
                "metadata type2的10.5%保留为1050bp");
            That(!Parsed(Tag("add absolute damage buff"), N(-1), Text("fire"), Text("+"), N(50000)).Partial &&
                Parsed(Tag("add absolute damage buff"), N(-1), Text("fire"), Text("+"), N(50000)).WhiteBp == 0,
                "真实PVF固定追加伤害+合法但不计百分比白字");
            var huge = Run(_ => [new("add increase damage", "%", "", int.MaxValue),
                new("unique increase damage", "%", "", int.MaxValue),
                new("add increase critical damage", "%", "", int.MaxValue),
                new("unique increase critical damage", "%", "", int.MaxValue),
                new("all attack bonus rate", "%", "", int.MaxValue)], Level(1000, 0));
            That(!huge.Partial && huge.YellowBp == int.MaxValue && huge.CritDamageBp == int.MaxValue &&
                huge.EquipmentBp == int.MaxValue && huge.Total == int.MaxValue, "跨物品超大累加最终封顶，不整数溢出");
            foreach (var tokens in new PvfToken[][]
            {
                [Tag("physical attack")],
                [Tag("physical attack"), Text("bad"), N(1)],
                [Tag("stat"), Text("skill attack bonus rate"), Text("%")],
                [Tag("stat"), Text("skill attack bonus rate"), Text("bad"), N(10)],
                [Tag("unique increase damage"), N(-1), Text("%")],
                [Tag("add absolute damage buff"), N(-1), Text("all"), Text("%"), Text("bad")],
                [Tag("add absolute damage buff"), N(-1), Text("unknown"), Text("%"), N(10)],
                [Tag("stat"), Text("all attack bonus rate"), Text("%"), F(float.NaN)],
                [Tag("stat"), Text("all attack bonus rate"), Text("%"), F(float.PositiveInfinity)]
            })
            {
                var invalid = Parsed(tokens);
                That(invalid.Partial && invalid.Notes.Any(n => n.EndsWith("/unavailable", StringComparison.Ordinal)),
                    "已识别坏词条经metadata标partial并记来源");
                byte[]? partialBody = null;
                CharacterScoreProjection.Send(f.Session, capture, f.Calculate, _ => null,
                    (_, body, _, _) => { partialBody = body; return true; }, Nonce, _ => invalid);
                That(Encoding.ASCII.GetString(partialBody!).Contains("|partial|", StringComparison.Ordinal), "坏词条真实投影回包partial");
            }
            That(!Parsed(Tag("stat"), Text("unknown stat"), Text("bad")).Partial, "未知stat名称仍忽略");
            var missing = Run(id => id == 2 ? throw new InvalidDataException("坏脚本") : effects[id], null);
            That(missing.Partial && missing.Notes.Any(n => n.Contains("/unavailable", StringComparison.Ordinal)) &&
                missing.Notes.Contains("level_stats_unavailable") && missing.YellowBp == 3000, "坏脚本/缺等级属性标记partial，不伪作完整");
            byte[]? sent = null;
            CharacterScoreProjection.Send(f.Session, capture, f.Calculate, _ => null,
                (_, body, _, _) => { sent = body; return true; }, Nonce, _ => r);
            int title = BinaryPrimitives.ReadInt32LittleEndian(sent!);
            That(Encoding.ASCII.GetString(sent!, 4, title) == "CP_SCORE/2", "版本2使用独立标题");
            string text = Encoding.ASCII.GetString(sent!, 8 + title, BinaryPrimitives.ReadInt32LittleEndian(sent.AsSpan(4 + title)));
            var fields = text.Split('|');
            That(fields.Length == 15 && fields[0] == "2" && fields[4] == "cp-official" && fields[5] == "v1" && fields[6] == "complete" &&
                fields[7] == "8340" && fields[8] == "2279" && fields[9] == "3500" && fields[13] == "1", "真实投影输出15段战力正文");
            bool rejected = false;
            try
            {
                CharacterScoreProjection.Send(f.Session, capture, f.Calculate, _ => null, (_, _, _, _) => true, Nonce,
                    _ => r with { CharacterRevision = r.CharacterRevision + 1 });
            }
            catch (InvalidDataException) { rejected = true; }
            That(rejected, "战力身份不符拒绝发送");
        }
        That(CombatPowerScore.GradeOf(0) == 0 && CombatPowerScore.GradeOf(3499) == 0 && CombatPowerScore.GradeOf(72697) == 5 && CombatPowerScore.GradeOf(85000) == 6 &&
            CombatPowerScore.GradeOf(499999) == 6 && CombatPowerScore.GradeOf(500000) == 7 && CombatPowerScore.GradeOf(1199999) == 8 &&
            CombatPowerScore.GradeOf(1200000) == 9 && CombatPowerScore.GradeNames.Length == 10, "段位门槛边界");
        string Body(byte[] body)
        {
            int t = BinaryPrimitives.ReadInt32LittleEndian(body);
            return Encoding.ASCII.GetString(body, 8 + t, BinaryPrimitives.ReadInt32LittleEndian(body.AsSpan(4 + t)));
        }
        That(Body(MachineCharacterScorePackets.BuildCombat(Nonce, 42, 7, "partial", 72697, 8764, 6900, 4000, 15405, 3800, 5, 10000)) ==
            "2|0123456789abcdef0123456789abcdef|42|7|cp-official|v1|partial|72697|8764|6900|4000|15405|3800|5|10000", "双端黄金正文v2");
        string max = Body(MachineCharacterScorePackets.BuildCombat(Nonce, ushort.MaxValue, long.MaxValue, "complete", int.MaxValue,
            int.MaxValue, int.MaxValue, int.MaxValue, int.MaxValue, int.MaxValue, 9, 10000));
        That(max.Split('|').Length == 15 && max.Length <= 600, "v2最大字段在600字节内");
        string detailed = Body(MachineCharacterScorePackets.BuildCombat("95c502d1" + Nonce[8..], 42, 7,
            "complete", 100, 50, 900, 300, 800, 700, 1, 1200,
            new CombatPowerBreakdown(200, 100, 500, 300, 600, 400), "A", 95));
        That(detailed == "2d|95c502d189abcdef0123456789abcdef|42|7|cp-official|v1|complete|100|50|900|200|500|600|1|1200|100|300|400|4100|95",
            "2d把黄追、爆追和技能攻单独编码，基础15字段仍保持原合同");
        void Reject(Action action) { bool ok = false; try { action(); } catch (InvalidDataException) { ok = true; } That(ok, "v2无效字段拒绝"); }
        Reject(() => MachineCharacterScorePackets.BuildCombat("bad", 1, 0, "complete", 0, 0, 0, 0, 0, 0, 0, 1));
        Reject(() => MachineCharacterScorePackets.BuildCombat(Nonce, 1, 0, "unrated", 0, 0, 0, 0, 0, 0, 0, 1));
        Reject(() => MachineCharacterScorePackets.BuildCombat(Nonce, 1, 0, "complete", -1, 0, 0, 0, 0, 0, 0, 1));
        Reject(() => MachineCharacterScorePackets.BuildCombat(Nonce, 1, 0, "complete", 0, 0, 0, 0, 0, 0, 10, 1));
        Reject(() => MachineCharacterScorePackets.BuildCombat(Nonce, 1, 0, "complete", 0, 0, 0, 0, 0, 0, 0, 0));
        That(SelfCharacterScoreProjection.MachineVersion(new(3, 0, 0, 0, "#cp-score/2 " + Nonce)) == 2 &&
            SelfCharacterScoreProjection.MachineNonce(new(3, 0, 0, 0, "#cp-score/2 " + Nonce)) == Nonce &&
            SelfCharacterScoreProjection.MachineVersion(new(3, 0, 0, 0, "#cp-score/1 " + Nonce)) == 1, "v2命令同nonce合同");
        That(!SelfCharacterScoreProjection.MachineNamespace(new(3, 0, 0, 0, "#cp-score/2x")) &&
            SelfCharacterScoreProjection.MachineNamespace(new(3, 0, 0, 0, "#cp-score/2 bad")) &&
            SelfCharacterScoreProjection.MachineNonce(new(3, 0, 0, 0, "#cp-score/2 bad")) is null, "v2坏语法拒绝，相似消息不劫持");
        Console.WriteLine($"CombatPowerTests: {Count - before} passed");
    }

    static void VerifyEpicBeads(CharacterInvestmentSnapshot snapshot)
    {
        That(EpicBeadCombatSources.ByCard.Count == 133 && EpicBeadCombatSources.RequiredPieces.Count == 19,
            "史诗宝珠登记与发行包目录一致");
        var worn = snapshot.Worn.First(item => item.Position.Index == 12);
        CombatPowerResult Score(IEnumerable<DfoServer.Game.Inventory.Models.InventoryItem> equipment) =>
            CombatPowerScore.Calculate(snapshot with { Worn = [..equipment] }, Level(1000, 0), id =>
                new(id, ItemKind.Equipment, 12, 95, 30, 1, 0, 4, 0, "[free]", ushort.MaxValue, 0, "weapon"),
                id => id == 101000747
                    ? [new("physical attack", "%", "", 10), new("physical attack", "+", "", 500)]
                    : [], (id, _) => id == 490015001
                    ? [new("physical attack", "%", "", 10), new("all attack bonus rate", "%", "", 5)]
                    : [], _ => null, id => id == 11468 ? [new(5, [new("physical attack", "%", "", 20)])] : []);
        var valid = worn with { Core = worn.Core with { EnchantCardId = 490015001 } };
        var wrong = valid with { Position = valid.Position with { Index = 19 } };
        That(Score([valid]).MainStat == 110 && Score([wrong]).MainStat == 100,
            "宝珠正确槽位只采用一次百分比词条，丢弃固定数值");
        var set = Enumerable.Range(490016001, 5).Select(id => worn with
        {
            Core = worn.Core with { EnchantCardId = id },
            Position = worn.Position with { Index = EpicBeadCombatSources.ByCard[id].Slot }
        }).ToArray();
        That(Score(set.Take(4)).MainStat == 100 && Score(set).MainStat == 120,
            "只有凑齐五个不同的原套装槽位才追加套装战斗力");
    }

    internal static void RunReworkResource(ItemResources resources)
    {
        var boxes = resources.CollectBoxes;
        int[] rewards = boxes.Entries.Where(EpicCollectionCatalog.IsDisplayBox)
            .SelectMany(box => box.Slots).Where(slot => slot.ItemId > 0)
            .Select(slot => slot.Metadata).Distinct().Order().ToArray();
        if (rewards.Length == 0)
            rewards = resources.EpicCollection?.NativeBox?.Slots.Select(slot => slot.Metadata).ToArray() ?? [];
        That(rewards.Length > 0, "载入发行资源的史诗展示箱");
        foreach (int reward in rewards)
            That(!resources.CharacterInvestmentMetadata.ReadCombatCollectBox(reward).IsEmpty,
                "新版战力从真实 PVF 读取每种展示箱实际属性");
    }

    // 真实PVF普查：全部装备脚本可读率与主要伤害词条覆盖，证明标签映射对当前资源有效。
    public static void RunResource(ItemResources resources)
    {
        int before = Count;
        var metadata = resources.CharacterInvestmentMetadata;
        var watch = Stopwatch.StartNew();
        int total = 0, failed = 0, setFailed = 0, sets = 0;
        var stats = new Dictionary<string, int>(StringComparer.Ordinal);
        var failures = new Dictionary<string, int>(StringComparer.Ordinal);
        var setIds = new HashSet<int>();
        foreach (int id in metadata.CombatEquipmentIds.OrderBy(i => i))
        {
            total++;
            try
            {
                foreach (var row in metadata.ReadCombatEffects(id).DistinctBy(r => r.Stat))
                    stats[row.Stat] = stats.GetValueOrDefault(row.Stat) + 1;
                if (metadata.ReadCombatSetId(id) is { } set) setIds.Add(set);
            }
            catch (Exception error) when (error is InvalidDataException or KeyNotFoundException or FileNotFoundException or FormatException)
            { failed++; failures[error.Message] = failures.GetValueOrDefault(error.Message) + 1; }
        }
        foreach (int set in setIds)
        {
            try { if (metadata.ReadCombatSetTiers(set).Length > 0) sets++; }
            catch (Exception error) when (error is InvalidDataException or KeyNotFoundException or FileNotFoundException or FormatException)
            { setFailed++; failures[error.Message] = failures.GetValueOrDefault(error.Message) + 1; }
        }
        Console.WriteLine($"CombatPowerTests.Resource: equipment={total} failed={failed} sets={setIds.Count} tiered={sets} setFailed={setFailed} " +
            string.Join(' ', stats.OrderBy(p => p.Key).Select(p => $"[{p.Key}]={p.Value}")) + $" elapsed={watch.ElapsedMilliseconds}ms");
        foreach (var failure in failures.OrderByDescending(p => p.Value))
            Console.WriteLine($"CombatPowerTests.Resource.Partial: count={failure.Value} reason={failure.Key}");
        That(total > 1000 && failed * 50 < total, "真实装备脚本可读率>98%");
        foreach (string stat in new[] { "unique increase damage", "unique increase critical damage", "add absolute damage buff",
            "equipment physical attack", "physical attack", "add increase damage" })
            That(stats.GetValueOrDefault(stat) > 0, "真实PVF存在词条：" + stat);
        That(sets > 0 && setFailed * 10 <= setIds.Count, "真实套装阶梯可读");
        Console.WriteLine($"CombatPowerTests.Resource: {Count - before} passed");
    }
}
