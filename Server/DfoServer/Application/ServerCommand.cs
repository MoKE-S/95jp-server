using System.Globalization;
using DfoServer.Testing;

namespace DfoServer.Application;

internal enum ServerCommandKind
{
    Serve,
    Help,
    PvfList,
    PvfLocalizationTest,
    PvfText,
    InspectTowns,
    InspectDungeon,
    ScanDungeons,
    ScanQuests,
    InspectPreparation,
    SelfTest,
    SelfTestCore,
    GmMailRewardTest,
    AccountStorageTest,
    CharacterDirectoryTest,
    CharacterProgressTest,
    CharacterReadTest,
    CharacterWriteTest,
    CharacterGrowthTest,
    CharacterTransferTest,
    GuildStorageTest,
    SpecialStorageTest,
    CharacterManagementTest,
    PeripheralStorageTest,
    AccountProgressionTest,
    SocialPvpStorageTest,
    EntryActivityStorageTest,
    CommerceActivityStorageTest,
    StorageSourceCopy,
    TcpTest,
    TcpTestList,
    Gm,
    PrepareCharacter,
    PrepareBookCharacter,
    ImportCharacters,
    AntonProbe,
    HostedEligibilityFakeHost,
    MapGeometryGolden,
    MapGeometryInterop
}

internal sealed record ServerCommand(ServerCommandKind Kind, string[] Arguments, bool PacketCapture = false)
{
    public IReadOnlyDictionary<string, string> Options { get; init; } = new Dictionary<string, string>();

    public const string Usage = """
        用法：DfoServer [运行参数] [命令及参数]
          --server-ip <IPv4|auto|connection> 返回服务端地址；connection 按连接选址，默认 127.0.0.1
          --listen-ip <IPv4>         监听地址；指定非回环 server-ip 时默认 0.0.0.0
          --channel-port <端口>      频道端口，默认 23100
          --max-game-connections <数量> 游戏连接总额，默认 1024，范围 1..2048
          --game-port <端口>         游戏端口，默认 23101
          --native-port <端口>       Native 独立传输端口，默认 0（自动分配）
          --channel-entry-port-base <端口> 分类入口连续端口起点，默认 0（自动分配）
          --gm-port <端口>           本机 GM 端口，默认 0（关闭）
          --gm-web-port <端口>       GM网页端口，使用服务端监听地址，默认0（关闭）
          --recharge-web-port <端口> 客户端网页及充值端口，默认23104；绑定失败不阻止游戏启动
          --packet-http-port <端口>  本机只读包记录 HTTP 端口，默认 0（关闭）
          --pvf-server-salt <64字符Hex> PVF客户端下发密钥，默认关闭
          --pvf-allow-plaintext <On|Off> PVF客户端明文回退，默认 Off
          --pvf-path <文件>          资源文件，默认 Data/Pvf/Script.pvf
          --data-dir <目录>          存档目录，默认 Data，数据库名为 game.db
          --display-world-path <文件> 独立显示几何资源；默认 Data/DisplayCompat.world.json，不改变存档目录
          --log-dir <目录>           日志及就绪/停止文件目录，默认 Logs
          --file-logs <Off|On>       服务与GM文件日志，默认 Off；保留就绪/停止会话文件
          --resources-dir <目录>     频道等外置资源目录，默认 Resources
          --launcher-session <标识>  启动器宿主代次（N 格式 GUID），须与 logical-root 配套
          --logical-root <目录>      启动器宿主的逻辑服务端根目录
          --session-ttl <秒>         认证元数据有效期，默认 300
          --party-relay <Off|Auto|On>    默认 Off，Auto 按对选择组队 UDP 路线
          --party-relay-ip <IPv4>    UDP 通告地址，默认沿用 server-ip
          --party-relay-ports <池>    4..16 个 UDP 端口，区间、逗号列表或回环测试 auto
          --party-loading-timeout-ms <毫秒>  组队房间加载时限，默认 90000
          --native-pump-diagnostics <On|Off>  Native 写泵聚合诊断，默认 Off
          --promotion-page <Off|On>  自制累计赠礼页面协议，默认 Off；独立于活动购买开关
          --epic-road-2019 <Off|On>  星河裂缝活动入口和准入，默认 Off
          --epic-road-2019-simulated-drops <Off|On>  本服模拟末房一件95史诗，默认 Off，须同时开启活动
          --hosted-dungeon-eligibility <Off|On>  普通副本加载后只读资格探测，默认 Off；不切换战斗权威
          --hosted-dungeon-eligibility-host <文件>  可选独立宿主可执行文件；未配置时 On 仅进程内拒绝缺失 CombatProfile
          --hosted-eligibility-fake-host <scenario>  测试用假宿主：读 stdin JSON 写 stdout，不加载资源
          --battle-pass-season <标识>  启用指定稳定赛季的等级奖励领取；不配置则关闭该模块
          --battle-pass-start <时刻>  显式含时区的任务赛季起点，须为周四06:00(+08:00)
          --recharge-web-port <端口>  充值网页监听端口，默认23104，不受GM网页开关控制
          --dungeon-entry-probe <模式>  独立开发诊断，默认 Disabled
          --auction-probe <参数>     拍卖行应答记录布局探针，默认关闭（关闭时走真实挂牌数据）
          --auction-seed <条数>      开发用拍卖行种子条数，默认 0（不种子）；表内已有挂牌时不写入
          --teleport-potion-gates <Open|Pvf> 瞬间移动药剂地下城入口限制，默认 Open（全部开放）
          --adventure-weekly <Off|Slots|Full> 每周地下城信息下发，默认 Slots（721/720），Full 另发719
          --packet-capture [目录]    启动并记录应用层帧
          --selftest-core            基础自测，无需 PVF
          --storage-source-copy <私有JSON>  从固定214或215冻结源生成219副本，无监听/PVF
          --selftest-character-progress [私有MariaDB测试JSON]  定向角色任务/技能存储回归，无PVF/游戏监听
          --selftest-character-read <私有JSON>  完整角色读取及物品存储参与者，无PVF/游戏监听
          --selftest-character-write [私有JSON]  建角/保存/库存事务参与者，无PVF/游戏监听
          --selftest-character-growth <私有JSON> 成长/任务/回执事务，需只读资源，无游戏监听
          --selftest-character-transfer [私有JSON] 邮件/拍卖/双方交易事务，无游戏监听
          --selftest-guild-storage [私有JSON] 公会共享状态与事务，无游戏监听
          --selftest-special-storage [私有JSON] 特殊玩法/卷轴/退票/配额事务，无游戏监听
          --selftest-character-management [私有JSON] 角色复制/改名/删角事务，无游戏监听
          --selftest-peripheral-storage [私有JSON] 设置/活动/冒险团事务，无游戏监听
          --selftest-account-progression <私有JSON> 战令/冒险团开启/商店/胶囊事务，无游戏监听
          --selftest-social-pvp-storage [私有JSON] 社交/决斗/拍卖目录事务，无游戏监听
          --selftest-entry-activity-storage [私有JSON] 入场/次数/票券/签到事务，无游戏监听
          --selftest-commerce-activity-storage [私有JSON] 促销/副职业/活动恢复事务，无游戏监听
          --selftest-character-directory [私有MariaDB测试JSON]  定向角色目录存储回归，无PVF/游戏监听
          --selftest-account-storage [私有MariaDB测试JSON]  定向账号存储回归，无PVF/游戏监听
          --selftest-map-geometry-golden <world> <PVF> <向量文件> 离线导出完整副本几何闭包，不访问数据库或监听
          --selftest-map-geometry-interop <world> <PVF> <自测EXE> <向量文件> 隔离HTTP与客户端几何交叉自测
          --selftest                 完整服务端自测
          --selftest-tcp [测试组]    隔离 TCP 回归
          --selftest-tcp-list-json   只读导出测试组，不加载资源或创建数据库
          --anton-probe [参数]       TCP 假客户端：默认不连接。见 Docs/开发/安徒恩TCP探针.md
          --scan-quests              只读任务覆盖与依赖检查，输出JSON
          --gm [命令]               开发管理命令
          --prepare-book <职业> <分支> <角色名> <审计目录> [账号]  开发用：创建指定职业分支的95级二觉角色
          --help                    显示帮助，不读取资源或创建数据库
        默认及相对路径以服务端程序所在目录为基准；运行参数放在命令之前。
        日志默认在程序目录的 Logs，可用 --log-dir 显式指定；切换存档目录不自动搬迁数据。
        重复登录固定替换旧连接，不限制客户端来源 IP；Serve 默认SQLite，可由Data/database.json显式选择MariaDB。
        """;

    public static ServerCommand Parse(string[] args)
    {
        if (args.Length != 0 && args[0] == "--storage-source-copy")
        {
            if (args.Length != 2 || string.IsNullOrWhiteSpace(args[1])) throw new InvalidDataException("用法：DfoServer --storage-source-copy <私有JSON>");
            return new(ServerCommandKind.StorageSourceCopy, args[1..]);
        }
        if (args.Length != 0 && args[0] == "--selftest-commerce-activity-storage")
        {
            if (args.Length > 2 || args.Length == 2 && string.IsNullOrWhiteSpace(args[1])) throw new InvalidDataException("用法：DfoServer --selftest-commerce-activity-storage [私有JSON]");
            return new(ServerCommandKind.CommerceActivityStorageTest, args[1..]);
        }
        if (args.Length != 0 && args[0] == "--selftest-entry-activity-storage")
        {
            if (args.Length > 2 || args.Length == 2 && string.IsNullOrWhiteSpace(args[1])) throw new InvalidDataException("用法：DfoServer --selftest-entry-activity-storage [私有JSON]");
            return new(ServerCommandKind.EntryActivityStorageTest, args[1..]);
        }
        if (args.Length != 0 && args[0] == "--selftest-social-pvp-storage")
        {
            if (args.Length > 2 || args.Length == 2 && string.IsNullOrWhiteSpace(args[1])) throw new InvalidDataException("用法：DfoServer --selftest-social-pvp-storage [私有JSON]");
            return new(ServerCommandKind.SocialPvpStorageTest, args[1..]);
        }
        if (args.Length != 0 && args[0] == "--selftest-account-progression")
        {
            if (args.Length != 2 || string.IsNullOrWhiteSpace(args[1])) throw new InvalidDataException("用法：DfoServer --selftest-account-progression <私有JSON>");
            return new(ServerCommandKind.AccountProgressionTest, args[1..]);
        }
        if (args.Length != 0 && args[0] == "--selftest-peripheral-storage")
        {
            if (args.Length > 2 || args.Length == 2 && string.IsNullOrWhiteSpace(args[1])) throw new InvalidDataException("用法：DfoServer --selftest-peripheral-storage [私有JSON]");
            return new(ServerCommandKind.PeripheralStorageTest, args[1..]);
        }
        if (args.Length != 0 && args[0] == "--selftest-character-management")
        {
            if (args.Length > 2 || args.Length == 2 && string.IsNullOrWhiteSpace(args[1])) throw new InvalidDataException("用法：DfoServer --selftest-character-management [私有JSON]");
            return new(ServerCommandKind.CharacterManagementTest, args[1..]);
        }
        if (args.Length != 0 && args[0] == "--selftest-special-storage")
        {
            if (args.Length > 2 || args.Length == 2 && string.IsNullOrWhiteSpace(args[1])) throw new InvalidDataException("用法：DfoServer --selftest-special-storage [私有JSON]");
            return new(ServerCommandKind.SpecialStorageTest, args[1..]);
        }
        if (args.Length != 0 && args[0] == "--selftest-guild-storage")
        {
            if (args.Length > 2 || args.Length == 2 && string.IsNullOrWhiteSpace(args[1])) throw new InvalidDataException("用法：DfoServer --selftest-guild-storage [私有JSON]");
            return new(ServerCommandKind.GuildStorageTest, args[1..]);
        }
        if (args.Length == 2 && args[0] == "--selftest-gm-mail-rewards")
            return new(ServerCommandKind.GmMailRewardTest, args[1..]);
        if (args.Length != 0 && args[0] == "--selftest-character-transfer")
        {
            if (args.Length > 2 || args.Length == 2 && string.IsNullOrWhiteSpace(args[1])) throw new InvalidDataException("用法：DfoServer --selftest-character-transfer [私有JSON]");
            return new(ServerCommandKind.CharacterTransferTest, args[1..]);
        }
        if (args.Length != 0 && args[0] == "--selftest-character-growth")
        {
            if (args.Length != 2 || string.IsNullOrWhiteSpace(args[1])) throw new InvalidDataException("用法：DfoServer --selftest-character-growth <私有JSON>");
            return new(ServerCommandKind.CharacterGrowthTest, args[1..]);
        }
        if (args.Length != 0 && args[0] == "--selftest-character-write")
        {
            if (args.Length > 2 || args.Length == 2 && string.IsNullOrWhiteSpace(args[1])) throw new InvalidDataException("用法：DfoServer --selftest-character-write [私有JSON]");
            return new(ServerCommandKind.CharacterWriteTest, args[1..]);
        }
        if (args.Length != 0 && args[0] == "--selftest-character-read")
        {
            if (args.Length != 2 || string.IsNullOrWhiteSpace(args[1])) throw new InvalidDataException("用法：DfoServer --selftest-character-read <私有JSON>");
            return new(ServerCommandKind.CharacterReadTest, args[1..]);
        }
        if (args.Length != 0 && args[0] == "--selftest-character-progress")
        {
            if (args.Length > 2 || args.Length == 2 && string.IsNullOrWhiteSpace(args[1]))
                throw new InvalidDataException("用法：DfoServer --selftest-character-progress [私有MariaDB测试JSON]");
            return new(ServerCommandKind.CharacterProgressTest, args[1..]);
        }
        if (args.Length != 0 && args[0] == "--selftest-character-directory")
        {
            if (args.Length > 2 || args.Length == 2 && string.IsNullOrWhiteSpace(args[1]))
                throw new InvalidDataException("用法：DfoServer --selftest-character-directory [私有MariaDB测试JSON]");
            return new(ServerCommandKind.CharacterDirectoryTest, args[1..]);
        }
        if (args.Length != 0 && args[0] == "--selftest-account-storage")
        {
            if (args.Length > 2 || args.Length == 2 && string.IsNullOrWhiteSpace(args[1]))
                throw new InvalidDataException("用法：DfoServer --selftest-account-storage [私有MariaDB测试JSON]");
            return new(ServerCommandKind.AccountStorageTest, args[1..]);
        }
        if (args.Length != 0 && args[0] == "--selftest-pvf-localization")
        {
            if (args.Length != 2) throw new InvalidDataException("用法：DfoServer --selftest-pvf-localization <PVF文件>");
            return new(ServerCommandKind.PvfLocalizationTest, args[1..]);
        }
        if (args.Length != 0 && args[0] == "--selftest-map-geometry-interop")
        {
            if (args.Length != 5 || args.Skip(1).Any(string.IsNullOrWhiteSpace))
                throw new InvalidDataException("用法：DfoServer --selftest-map-geometry-interop <world> <PVF> <自测EXE> <向量文件>");
            return new(ServerCommandKind.MapGeometryInterop, args[1..]);
        }
        if (args.Length != 0 && args[0] == "--selftest-map-geometry-golden")
        {
            if (args.Length != 4 || args.Skip(1).Any(string.IsNullOrWhiteSpace))
                throw new InvalidDataException("用法：DfoServer --selftest-map-geometry-golden <world> <PVF> <向量文件>");
            return new(ServerCommandKind.MapGeometryGolden, args[1..]);
        }
        if (args.Length != 0 && args[0] is "--pvf-list" or "--pvf-text")
        {
            if (args.Length != 3)
                throw new InvalidDataException("用法：DfoServer --pvf-list/--pvf-text <PVF文件> <路径或关键词>");
            return new(args[0] == "--pvf-list" ? ServerCommandKind.PvfList : ServerCommandKind.PvfText, args[1..]);
        }
        if (args.Length != 0 && args[0] == "--hosted-eligibility-fake-host")
        {
            if (args.Length != 2 || string.IsNullOrWhiteSpace(args[1]))
                throw new InvalidDataException("用法：DfoServer --hosted-eligibility-fake-host <scenario>");
            return new(ServerCommandKind.HostedEligibilityFakeHost, args[1..]);
        }

        int index = 0;
        var options = new Dictionary<string, string>(StringComparer.Ordinal);
        while (index < args.Length && args[index] is "--server-ip" or "--listen-ip" or
            "--channel-port" or "--max-game-connections" or "--game-port" or "--native-port" or "--channel-entry-port-base" or "--gm-port" or "--gm-web-port" or "--packet-http-port" or "--session-ttl" or "--party-loading-timeout-ms" or "--party-relay" or "--party-relay-ip" or "--party-relay-ports" or "--native-pump-diagnostics" or "--log-dir" or "--file-logs" or "--resources-dir" or "--launcher-session" or "--logical-root" or "--display-world-path" or
            "--dungeon-entry-probe" or "--auction-probe" or "--auction-seed" or "--teleport-potion-gates" or "--adventure-weekly" or "--promotion-page" or "--epic-road-2019" or "--hosted-dungeon-eligibility" or "--hosted-dungeon-eligibility-host" or "--battle-pass-season" or "--battle-pass-start" or "--recharge-web-port" or "--pvf-path" or "--data-dir" or "--pvf-server-salt" or "--pvf-allow-plaintext")
        {
            string name = args[index++];
            if (index == args.Length || args[index].StartsWith("--", StringComparison.Ordinal) ||
                string.IsNullOrWhiteSpace(args[index]) && !(name == "--pvf-server-salt" && args[index].Length == 0))
                throw new InvalidDataException(name + " 需要一个值");
            if (!options.TryAdd(name, args[index++]))
                throw new InvalidDataException("重复运行参数：" + name);
        }
        if (index == args.Length)
            return new(ServerCommandKind.Serve, []) { Options = options };
        string action = args[index++];
        string[] arguments = args[index..];
        if (action == "--packet-capture")
        {
            if (arguments.Length > 1 || arguments.Length == 1 && (string.IsNullOrWhiteSpace(arguments[0]) || arguments[0].StartsWith("--", StringComparison.Ordinal)))
                throw new InvalidDataException("用法：DfoServer [运行参数] --packet-capture [输出目录]");
            return new(ServerCommandKind.Serve, arguments, PacketCapture: true) { Options = options };
        }
        var (kind, argumentCount) = action switch
        {
            "--help" or "-h" => (ServerCommandKind.Help, 0),
            "--inspect" => (ServerCommandKind.InspectTowns, 0),
            "--inspect-dungeon" => (ServerCommandKind.InspectDungeon, 1),
            "--scan-dungeons" => (ServerCommandKind.ScanDungeons, 0),
            "--scan-quests" => (ServerCommandKind.ScanQuests, 0),
            "--inspect-jianying" => (ServerCommandKind.InspectPreparation, 0),
            "--selftest-core" => (ServerCommandKind.SelfTestCore, 0),
            "--selftest" => (ServerCommandKind.SelfTest, 0),
            "--selftest-tcp" => (ServerCommandKind.TcpTest, -1),
            "--selftest-tcp-list-json" => (ServerCommandKind.TcpTestList, 0),
            "--gm" => (ServerCommandKind.Gm, -1),
            "--prepare-jianying" => (ServerCommandKind.PrepareCharacter, 2),
            "--prepare-book" => (ServerCommandKind.PrepareBookCharacter, -1),
            "--import-characters" => (ServerCommandKind.ImportCharacters, 1),
            "--anton-probe" => (ServerCommandKind.AntonProbe, -1),
            _ => throw new InvalidDataException("未知命令：" + action)
        };
        if (argumentCount >= 0 && arguments.Length != argumentCount)
            throw new InvalidDataException($"{action} 需要 {argumentCount} 个参数");
        // 账号是可选尾部参数：4 个参数沿用开发账号，5 个参数建到指定账号。
        if (kind == ServerCommandKind.PrepareBookCharacter && arguments.Length is not (4 or 5))
            throw new InvalidDataException("--prepare-book 需要 4 或 5 个参数");
        if (kind == ServerCommandKind.TcpTest &&
            (arguments.Length > 1 || arguments.Length == 1 && !TcpRegressionTests.IsValidSelection(arguments[0])))
            throw new InvalidDataException("TCP 测试组必须是以下名称（多个组用逗号分隔，不得重复）：" + string.Join(',', TcpRegressionTests.GroupNames));
        if (kind == ServerCommandKind.InspectDungeon && !int.TryParse(arguments[0], NumberStyles.None, CultureInfo.InvariantCulture, out _))
            throw new InvalidDataException("副本列表索引必须为非负整数");
        if (kind is ServerCommandKind.Help or ServerCommandKind.TcpTestList && options.Count != 0)
            throw new InvalidDataException(action + " 单独使用");
        return new(kind, arguments) { Options = options };
    }
}
