# 95JP 服务端 · ServerS5A9

用 C# 和 .NET 10 实现的非官方服务端模拟器，面向与 S5A9 匹配的 x86 客户端。项目以还原 95JP 原版玩法为目标，优先维护多人联机、任务与团本流程，以及掉线重登后的存档和奖励一致性。

**第一次来，按你要做的事选入口。**

| 我想做什么 | 从哪里开始 | 完成标志 |
|---|---|---|
| 从源码搭一套本地服 | [构建程序](#快速构建可运行包) → [准备游戏库](#mariadb-配置) → [首次启动](#首次启动) | 能选角进城，重登后角色和背包仍在 |
| 已有 DLL 包或旧存档 | [核对运行目录](#运行目录与数据) → [选择数据库路径](#mariadb-配置) | 就绪文件里的库名和版本符合预期 |
| 和朋友一起玩 | [地址与端口](#多人联机) → [组队中继](#组队中继) | 两人都能进图、切房、结算和回城 |
| Fork 后修问题或加玩法 | [二次开发](#二次开发) → [签到领奖示例](#跟读一次签到领奖) → [定向验证](#定向验证) | 能复现问题，并用对应测试验证修改 |
| 让 AI 助手带我搭服、排错或二开 | [复制开场白](#给-ai-助手的开场白) · [仓库协作规则](AGENTS.md) | 助手按当前版本定位问题，给出操作步骤和验证结果 |
| 排错或提交反馈 | [常见问题](#常见问题) · [反馈与贡献](#反馈问题与参与开发) · [文档索引](Docs/README.md) | 有版本、复现步骤和脱敏后的错误信息 |

> **启动前必读**　正式运行需要完整的 **MariaDB 219/15** 游戏库和自行准备的匹配 `Script.pvf`。只下载源码、编译 DLL 或创建一个空数据库，都还不能直接进服。仅阅读代码、构建或运行基础自测时无需准备正式游戏库。仓库不提供游戏客户端、PVF 或玩家数据。

## 项目与配套工具

| 组件 | 用途 | 何时需要 |
|---|---|---|
| [游戏服务端 · Gitee](https://gitee.com/server95/game-server) · [GitHub](https://github.com/dance-z/95jp-server) | 频道、游戏连接、组队副本、角色与账号存档 | 运行游戏服务 |
| [登录器](https://gitee.com/server95/launcher) | Windows 客户端启动、公告与账号功能 | 需要配套登录流程时 |
| [GM 桌面端](https://gitee.com/server95/gm-tool) | 远程管理、资源与登录器打包 | 需要管理工具时 |
| [存档迁移工具](Tools/StorageMigration/README.md) | 冻结副本导出、完整游戏库导入、结构升级 | 首次准备数据库或迁移旧存档时 |

服务端可以独立启动。客户端 DLL、显示配置、PVF 和 NPK 的版本组合见[三端与显示资源配套](Docs/开发/环境与配置.md#三端与显示资源配套)。仓内另有 [Launcher95](Launcher95/README.md) 项目。架构参考 [ServerS4A21](https://gitgud.io/rewio/ServerS4A21)，原项目配套资料见[客户端补丁](https://gitgud.io/licocon/s5a9clientpatch)和[启动器](https://gitgud.io/licocon/servers5a9-launcher)。

## 快速构建可运行包

### 1. 准备环境

- **构建机**安装 Git、[.NET 10 SDK](https://dotnet.microsoft.com/zh-cn/download/dotnet/10.0) 和 PowerShell 7。执行 `dotnet --list-sdks`，确认有 `10.0.x`。
- **运行机**安装与目标架构匹配的 ASP.NET Core Runtime 10。执行 `dotnet --list-runtimes`，确认包含 `Microsoft.AspNetCore.App 10.x`。
- **数据库**准备独立的 MariaDB 实例或可用的已有实例。新建、迁移或重建前，先确认机器总内存、是否与游戏服同机、预计同时在线人数，再设置缓冲池、容器内存上限和最大连接数。

### 2. 获取代码

以下示例使用 Gitee `main`。如果你已经在仓库根目录，直接继续下一步。准备向 GitHub 提交 PR 时，先按[贡献流程](#反馈问题与参与开发)从 `dev-dance` 建分支。

```powershell
git clone --branch main https://gitee.com/server95/game-server.git
cd game-server
git rev-parse --short HEAD
```

记下提交号，升级、回退和反馈问题时都用得到。不同托管平台的分支可能处在不同版本。

### 3. 发布 DLL 包

以下命令均从仓库根目录执行。按**运行机**选择一条，输出目录必须是新目录。

```powershell
# Windows x64
pwsh -NoProfile -File Tools/Build-Server.ps1 -Runtime win-x64 -OutputDirectory dist/win-x64

# Linux x64
pwsh -NoProfile -File Tools/Build-Server.ps1 -Runtime linux-x64 -OutputDirectory dist/linux-x64
```

脚本也接受 `linux-arm64`、`osx-x64` 和 `osx-arm64`。离线发布可追加 `-Offline`，使用仓库的 [NuGet 离线源](Tools/ServerDll/NuGet.Offline.Config)。需要压缩包可追加 `-Zip`。省略输出目录且不打包时默认生成 `build/server-dll/`。

**检查输出**　目录里应有 `DfoServer.dll`、`PvfLib.dll`、`server-module.json`、依赖、启动脚本和许可文件。请整体复制到目标机器。发布脚本生成框架依赖的 DLL 包，不生成独立服务端 EXE，也不会启动游戏或创建玩家库。

## 运行目录与数据

首次独立部署时，任选一个私有目录放置完整发布包。以下只列需要认识的文件，保留包内其余依赖。

```text
运行目录/
├── DfoServer.dll
├── server-module.json
├── start-server.bat / start-server.sh
├── Data/
│   ├── database.json       自建，当前实例的 MariaDB 连接配置
│   └── Pvf/
│       └── Script.pvf      自备，服务端读取的匹配资源
├── Resources/              如有外部业务配置，升级前单独备份
└── Logs/                   启动后检查 ready.json 和服务日志
```

- 运行账号需要能写入 `Data/`、`Logs/`，并在程序目录创建或打开 `.95jp-module.lock`。
- 使用 `.95jp-runtime/` 布局时，程序放在该子目录，包内启动脚本使用上一级的 `Data/`、`Logs/` 和 `Resources/`。自定义位置用 `--data-dir`、`--pvf-path`、`--log-dir`、`--resources-dir` 分别指定，建议传绝对路径。
- 更新已有实例前先停服，备份数据库和配置，保留原程序包。替换整套程序及依赖，核对库结构后再启动。涉及结构升级时，先在副本演练恢复，详见[切换与回退](Docs/开发/MariaDB切换与回退.md)。

## MariaDB 配置

### 1. 选择与你的存档匹配的路径

| 手里有什么 | 下一步 |
|---|---|
| 只有源码和资源，第一次搭建 | 按[准备新游戏库](Tools/StorageMigration/README.md#准备新游戏库)生成空白 SQLite 219 来源，再导入独立 MariaDB 游戏库 |
| 已有冻结的 SQLite 219 副本 | 从[导出与导入](Tools/StorageMigration/README.md#导出与导入)开始，保存导入包和回执 |
| 已有 MariaDB 219/13 或 219/14 | 停写、备份，在副本按[升级已有游戏库](Tools/StorageMigration/README.md#升级已有游戏库)验证后再切换 |
| 已有本分支完整的 MariaDB 219/15 库 | 直接配置下面的 `database.json`，核对库名和运行账号权限 |
| 来自其他分支或版本不明 | 保留原库和原程序，先核对版本、表结构和迁移来源。不要手改版本号或用空库覆盖 |

正式 `Serve` [只接受 MariaDB](Server/DfoServer/Persistence/ServerDatabaseSelection.cs)。`219` 是业务版本，`15` 是[物理结构版本](Server/DfoServer/Persistence/GameSchema219.cs)。迁移工具的 `stage` 只供运输校验，正式启动要用 `import-game-schema` 生成的完整库。一个游戏库同时只允许一个运行实例持有写入权。

### 2. 创建运行配置

在**实际运行实例**的 `Data/database.json` 中保存以下结构。将库名替换为导入回执的 `Schema`，其余值换成运行机可用的连接信息。示例假设数据库与服务端在同一台机器上。

```json
{
  "schema_version": 1,
  "provider": "MariaDB",
  "connection_string": "Server=127.0.0.1;Port=3306;Database=YOUR_GAME_SCHEMA;User ID=YOUR_RUNTIME_USER;Password=YOUR_PASSWORD"
}
```

`schema_version` 是 **JSON 配置格式版本**，保持 `1`。字段名和 `MariaDB` 的大小写按示例填写。运行账号只授予目标游戏库所需权限。迁移账号、真实连接串及私有配置留在仓库外，不要贴到 Issue、截图或日志中。

## 首次启动

以下示例假定独立发布包仍在仓库的 `dist/` 下。部署到别处时，换成实际路径。先在本机验证，再开放联机入口。

```powershell
# Windows，在仓库根目录执行
dotnet ./dist/win-x64/DfoServer.dll --server-ip 127.0.0.1 --file-logs On
```

```bash
# Linux，在仓库根目录执行
dotnet ./dist/linux-x64/DfoServer.dll --server-ip 127.0.0.1 --file-logs On
```

也可以用发布包里的 `start-server.bat` 或 `bash start-server.sh`。包内脚本默认附加 GM 端口 `23102/23103`，直接运行 DLL 时这两项默认关闭。管理端口和数据库端口不要映射到公网。

### 怎样确认搭建成功

1. 核对本次启动生成的 `Logs/ready.json`。`DatabaseProvider` 应为 MariaDB，`DatabaseIdentity` 应匹配目标库名，`SaveVersion` 为 `219`，`PhysicalSchemaRevision` 为 `15`。
2. 核对 `ChannelPort`、`GamePort`、`NativePort` 和 `RechargeWebPort` 的实际值。使用配套登录器或客户端账号入口准备测试账号，完成登录、创建角色、选角进城。
3. 用测试角色打一张普通副本，确认掉落、拾取、结算和回城。退出后重新登录，复查等级、金币和背包。
4. 在前台用 `Ctrl+C` 正常停服，等待进程退出。再启动一次，确认仍指向同一库，角色数据保持一致。

## 多人联机

频道列表能打开，只说明频道入口可达。另一台机器还需要连到服务端返回的游戏地址及相应传输端口。先确定玩家能访问的 IPv4，再配置防火墙和端口映射。

| 入口 | 默认值或示例 | 用途 |
|---|---|---|
| 频道 / 游戏 | TCP `23100` / `23101` | 登录、选角和游戏连接。配置独立频道入口时还要核对实际端口表 |
| Native | TCP，默认自动分配 | 跨机部署可用 `--native-port` 固定，避免重启后映射失效 |
| 客户端网页 | HTTP `23104` | 账号及配套客户端接口，按所需功能开放 |
| 组队中继 | UDP，默认关闭 | 开启后放行配置的 UDP 端口池 |
| GM / GM 网页 | 示例 `23102` / `23103` | 仅供受控管理环境使用 |

局域网示例中把 `192.168.1.20` 换成运行机的局域网地址。先停止前一个实例。

```powershell
dotnet ./dist/win-x64/DfoServer.dll --server-ip 192.168.1.20 --native-port 23105 --file-logs On
```

`--server-ip` 控制通告给玩家的地址，`--listen-ip` 控制本机绑定。多网卡时优先指定明确地址。同机和局域网混用可选 `--server-ip connection --listen-ip 0.0.0.0`。有 NAT 时显式填写玩家可达的地址，公网映射需对应实际监听端口。完整参数见[环境与配置](Docs/开发/环境与配置.md)。

### 组队中继

| 模式 | 使用场景 | 行为 |
|---|---|---|
| `Off` | 默认，玩家能直接互联 | 玩家直连，不绑定中继 UDP 池 |
| `Auto` | 群友分处不同网络，只有部分玩家互连困难 | 普通组队优先直连。确认某对玩家走了副本战斗 TCP 兜底后，记忆 5 小时，回城重组后为该玩家对使用中继 |
| `On` | 需要统一走中继 | 组队与决斗场使用进程内 UDP 中继 |

```powershell
dotnet ./dist/win-x64/DfoServer.dll --server-ip 192.168.1.20 --native-port 23105 --party-relay Auto --party-relay-ports 23200-23215 --file-logs On
```

- 端口池支持 4～16 个不同 UDP 端口。使用上例时放行 `23200–23215/udp`。通告地址不同可指定 `--party-relay-ip`，使用 `--server-ip connection` 开中继时显式指定中继 IPv4。
- 也可通过环境变量 `DFO_PARTY_RELAY`、`DFO_PARTY_RELAY_PORTS`、`DFO_PARTY_RELAY_IP` 配置模式、端口池和通告地址。`DFO_PARTY_RELAY_SHADOW=1` 仅开启 Auto 诊断统计。
- 看 `Logs/ready.json` 的 `PartyRelayPorts` 确认端口，再看 `Logs/server.jsonl` 的 `party_relay_auto_native`、`party_relay_auto_projected`、`party_relay_auto_forwarded`，分别判断是否记录直连失败、重组时分配中继、实际转发成功。
- 已用 `Auto` 或 `On` 绑定端口池且开启 GM 时，可在在线 GM 使用 `party-relay` 查询，或用 `party-relay Auto` 等切换后续新组、重组队伍的模式。以 `Off` 启动时需先带端口池重启。详见[队伍模块](Docs/模块/队伍.md#可选的进程内-udp-中继)与[GM 命令](Docs/开发/GM.md#1-能改什么)。

## 二次开发

### 开发构建

在仓库根执行。日常开发直接使用项目输出，发布时再生成独立 DLL 包。开发实例和正式实例使用不同的数据库及目录。

```powershell
dotnet build ServerS5A9.sln -c Release
dotnet run --project Server/DfoServer -c Release --no-build -- --help
```

离线构建可先执行 `dotnet restore ServerS5A9.sln --configfile Tools/ServerDll/NuGet.Offline.Config --locked-mode -p:NuGetAudit=false`，再执行 `dotnet build ServerS5A9.sln -c Release --no-restore`。迁移工具需要[单独构建](Tools/StorageMigration/README.md#准备新游戏库)。

### 按需求找入口

| 想改什么 | 从这里读起 | 建议先看的测试组 |
|---|---|---|
| 组队邀请、目录、进图与中继 | [队伍](Docs/模块/队伍.md) · [目录投影](Server/DfoServer/Network/Projection/PartyDirectoryProjection.cs) · [中继](Server/DfoServer/Network/Relay) | `party-directory`、`party-dungeon`、`party-relay-auto-wire` |
| 副本死亡、掉落与直拾 | [副本](Docs/模块/副本.md) · [死亡波处理](Server/DfoServer/Network/Handlers/DungeonHandler.GrowthWave.cs) · [成长存储](Server/DfoServer/Persistence/CharacterRepository.GrowthWave.cs) | `dungeon-growth-wave-wire`、`dungeon-growth-wave-storage` |
| 任务接取、进度与交付 | [任务](Docs/模块/任务.md) · [任务会话](Server/DfoServer/Game/Session/GameSession.QuestLifecycle.cs) | `quest-lifecycle`、`quest-write` |
| 商店、拍卖与邮件 | [商店处理](Server/DfoServer/Network/Handlers/Inventory/ShopHandler.cs) · [拍卖行](Docs/模块/拍卖行.md) · [邮件](Docs/模块/邮件.md) | `shop`、`auction-buy-mail`、`mailbox` |
| 公会面板与仓库 | [公会](Docs/模块/公会.md) · [仓库测试](Server/DfoServer/SelfTests/Tcp/GuildCargoTcpTests.cs) | `guild-panel`、`guild-cargo` |
| PVF 格式、物品或副本配置 | [PvfLib](Tools/PvfLib/README.md) · [资源目录](Server/DfoServer/GameWorld) · [物品扩展](Docs/规范/物品扩展.md) | 先验证资源解析，再验证使用这些资源的玩法 |

### 跟读一次签到领奖

以[每日签到得好礼](Docs/模块/每日签到得好礼.md)为例。要改奖励、排查重复领取或设计类似活动，可以沿一条实际请求读下去。

1. [DailyAttendanceHandler](Server/DfoServer/Network/Handlers/DailyAttendanceHandler.cs) 注册命令，检查玩家状态和请求长度，发起领取。
2. [DailyAttendanceProjection](Server/DfoServer/Network/Projection/DailyAttendanceProjection.cs) 调用 [GameSession](Server/DfoServer/Game/Session/GameSession.DailyAttendance.cs)，由当前选角的会话结合[签到规则](Server/DfoServer/Game/Events/DailyAttendanceService.cs)判断资格。
3. [CharacterRepository.DailyAttendance](Server/DfoServer/Persistence/CharacterRepository.DailyAttendance.cs) 在账号租约内复核进度，把领取记录和奖励邮件放在同一事务里。
4. 投影使用提交结果，发送前再检查选角和活动版本。用 [DailyAttendanceTcpTests](Server/DfoServer/SelfTests/Tcp/DailyAttendanceTcpTests.cs) 对照客户端应答和存档。

沿用现有的[账号租约](Server/DfoServer/Game/Accounts/AccountOwners.cs)和事务入口。修改奖励时，至少核对正常领取、重复点击、切角重登、写入失败回滚，以及条件恢复后能否再次领取。加活动统计前先检查触发频率，避免每击杀一只怪都新增数据库往返。

### 定向验证

```powershell
# 不需要 PVF。列出当前分支实际注册的测试组，或执行基础自测
dotnet run --project Server/DfoServer -c Release --no-build -- --selftest-tcp-list-json
dotnet run --project Server/DfoServer -c Release --no-build -- --selftest-core

# 需要匹配的 PVF。把路径换成你自己的绝对路径
dotnet run --project Server/DfoServer -c Release --no-build -- --pvf-path "D:/95JP/Data/Pvf/Script.pvf" --selftest-tcp daily-attendance-rules,daily-attendance,mailbox
```

`--pvf-path` 等运行参数放在 `--selftest-tcp` 前，多个组名用英文逗号连接。按改动影响选择测试。涉及 MariaDB 行锁、并发写入或重试时，还需要独立测试库验证。报告中分开写明构建、规则测试、TCP、真库与客户端实测结果。

## 给 AI 助手的开场白

让助手打开你的仓库或发布目录，复制下面这段话，把第一行换成自己的需求。只有聊天窗口时，可以附上版本号、目录结构和脱敏后的报错。

```text
我想做的是【用一句话写目标、现在卡在哪一步、怎样算成功】。

请用中文协助我维护 95JP 服务端（ServerS5A9）。先确认你能看到的是源码、发布包还是我提供的片段。
有源码时，先看当前分支、提交号和未提交修改，读根目录 AGENTS.md、README.md，
再从 Docs/README.md 选取与本次需求有关的文档，用当前代码和测试核对。保留我已有的修改。
看不到文件时，告诉我还缺哪一小段信息，不要假定已经检查过本机。

按我的目标选择做法：
- 搭服：区分新服、旧存档迁移和已有游戏库。按我的系统给出命令、执行目录和每步成功标志。
  新建、迁移或重建 MariaDB 前，先确认总内存、是否与游戏服同机、预计在线人数和备份情况。
- 排错：先只读定位，给出最短复现步骤、关键证据和下一步验证办法。只向我要脱敏信息。
- 二开：先找到最接近的现有功能，沿请求入口、规则、存档和回包说明改动点。
  我明确要求实现时，做最小改动。涉及奖励或存档时，保留账号代际校验和事务边界，
  提交成功后再通知领取成功，验证重复请求、失败回滚和重登后的结果。

未经我明确授权，不操作线上实例、覆盖存档、提交或推送代码。不要输出密码、密钥或完整连接串。
改了服务端代码就做 Release 构建和相关定向回归。保留原断言，失败时说明原因或尚缺的证据。
交付时列出改动位置、实际执行的检查、结果和未验证项，区分自测、真库与客户端实测。
```

**第一行可以这样写**

- 搭服　我有 Windows x64 发布包和匹配的 PVF，想在本机新建测试服，能选角进城并在重登后保留背包就算成功。
- 排错　两台电脑都能进城，组队后只有队员切房卡住。先只读排查，告诉我两端分别要留哪些日志。
- 二开　请在我的 Fork 里给签到领奖补一条重复点击回归，验证重登后只收到一封奖励邮件，保持原奖励规则。

开发时可直接查阅[服务端架构](Docs/规范/服务端架构.md)、[并发、事务与响应延迟](Docs/规范/并发事务与响应延迟.md)和[贡献指南](CONTRIBUTING.md)。

## 常见问题

| 现象 | 优先检查 |
|---|---|
| 已构建，但找不到服务端 EXE | 发布包入口是 `DfoServer.dll`。检查目标架构及 ASP.NET Core Runtime 10 是否齐全 |
| 提示缺少 PVF 或资源不匹配 | 检查实际运行目录、文件名大小写和客户端版本。加密客户端场景下服务端仍读匹配的明文 `Script.pvf` |
| 配置存在，仍提示要求 MariaDB | 检查进程实际 `Data/` 路径、JSON 字段、`provider` 大小写。迁移工具连接文件不能代替 `database.json` |
| 库版本不符或写入权被占用 | 比较回执里的 `Schema`、`Scope` 和 `219/15`，确认旧实例已正常退出，保留现场再排查 |
| 本机正常，朋友选完频道就断线 | 核对通告 IPv4、频道入口、游戏及 Native 端口。检查客户端接口实际监听情况 |
| 开了 Auto 仍走直连 | 核对是否已记录该玩家对的失败、是否回城重组、UDP 端口池是否可达 |
| 想知道机器能带多少人 | `--max-game-connections` 是连接准入上限。按实际硬件、同屏人数和玩法组合持续压测，分别记录尾延迟、资产对账和断线清理结果 |

配套加密客户端使用 `23104` 的 `POST /client/pvf/key`。服务端通过私有环境配置 `DFO_PVF_SERVER_SALT`（64 位十六进制，与配套加密配置一致），过渡兼容由 `DFO_PVF_ALLOW_PLAINTEXT` 控制。不要在 README、命令历史或反馈截图里暴露密钥。详见[参数解析](Server/DfoServer/ServerOptions.cs)和[客户端接口](Server/DfoServer/Network/Management/GmWebServer.PvfKey.cs)。

## 反馈问题与参与开发

欢迎提交任务提示、NPC 交互、冷门副本、协议字段和文档修正，也欢迎只提交能稳定复现问题的测试。来自其他项目的改动请保留来源、版本与许可说明。修改存档、交易、奖励或多人同步前，建议先讨论兼容性和回退办法。

在 [GitHub Issues](https://github.com/dance-z/95jp-server/issues) 报告问题时，可以直接复制下面的模板。

```text
版本与环境：提交号、系统、数据库版本、客户端与 PVF 版本、有无自定义改动
复现步骤：人数、频道、角色状态、操作顺序，是否掉线重登或跨阶段
期望与实际：队长和队员各自看到什么，重登后数据是否一致
验证材料：最小复现、脱敏日志或截图，不附账号密码、连接串、玩家数据或游戏资源
```

GitHub 社区 [PR](https://github.com/dance-z/95jp-server/pulls) 以 `dev-dance` 为目标分支。在自己的 Fork 根目录执行以下命令即可从该分支开始。

```bash
git fetch https://github.com/dance-z/95jp-server.git dev-dance
git switch -c fix/quest-hint FETCH_HEAD
```

一个 PR 聚焦一个问题，附修复前后表现、验证步骤、结果和未验证范围。更多约定见[贡献指南](CONTRIBUTING.md)和[文档索引](Docs/README.md)。

## 许可证

Copyright (C) 2026 deadbeef7799 and contributors.

除另有声明的第三方材料外，本仓库的源码、工具和文档采用 **GNU Affero General Public License version 3 only（`AGPL-3.0-only`）**，完整条款见 [LICENSE](LICENSE)。第三方组件继续遵循各自许可，版权、来源和许可正文见[第三方声明](THIRD-PARTY-NOTICES.md)。

- 分发程序或修改版时，须按 AGPLv3 提供完整对应源码，包括修改及生成、安装程序所需的脚本，并保留版权和许可声明。
- 运行修改版并允许用户通过网络与其交互时，须显著向这些用户提供免费获取该版本完整对应源码的方式，具体见 LICENSE 第 13 条。仅提供未包含实际修改的上游仓库地址不能替代对应源码。
- 本许可允许商业使用。客户端、PVF、商标等第三方材料的权利仍归各自权利人，本许可不授予这些材料的使用权。

分发包须附带 `LICENSE`、`THIRD-PARTY-NOTICES.md`、`THIRD-PARTY.md` 和 `LICENSES/`。本仓库构建脚本会复制这些文件；直接使用 `dotnet publish` 时，分发前须从仓库根复制到发布目录，并按 AGPLv3 提供与所发程序对应的源码。贡献要求见[贡献许可](CONTRIBUTING.md#贡献许可)。

## 免责声明

本项目为非官方的技术研究项目，与任何游戏开发商、发行商或运营商无关联，亦未获得其背书。相关名称、商标及第三方资源的权利归各自权利人所有。

仓库仅提供自有模拟器源码、开发工具和技术文档，不提供游戏客户端、PVF、原版服务端或玩家数据。使用者应自行确保所使用的第三方资源及使用方式具有合法授权，不得侵犯第三方权益。

项目仍处于研究和完善阶段，存在未实现功能及已知或未知问题，不保证完整性、稳定性或适用性。使用前请自行评估，并妥善备份数据。
