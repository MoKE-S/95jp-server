# ServerS5A9

面向 S5A9 的 2D 横版动作游戏服务端模拟器，使用 C# / .NET 10 实现，用于学习和研究网络游戏服务端架构、数据持久化及协议兼容性。

本仓库架构参考自 [ServerS4A21](https://gitgud.io/rewio/ServerS4A21)。

PVF 读取由独立的 [PvfLib](Tools/PvfLib/README.md) 提供，游戏资源定义和业务查询位于服务端 GameWorld。

本项目以**尽量还原 95JP 原版玩法**为目标。主线优先解决影响正常游玩的问题，例如组队连不上、任务或团本流程中断、重登后进度丢失、奖励漏发或重复发放。欢迎把你在 Fork 中验证过的通用修复带回来。

[快速构建](#快速构建可运行包) · [数据库配置](#mariadb-配置) · [反馈问题与参与开发](#反馈问题与参与开发) · [模块与协议文档](Docs/README.md)

GitHub 默认分支是 [main](https://github.com/dance-z/95jp-server/tree/main)，日常开发和社区 PR 使用 [dev-dance](https://github.com/dance-z/95jp-server/tree/dev-dance)。正式运行前请在 `Data/database.json` 配置 MariaDB，当前要求业务版本 **219**、物理结构版本 **15**。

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

配套仓库：[客户端补丁](https://gitgud.io/licocon/s5a9clientpatch)、[95JP 启动器](https://gitgud.io/licocon/servers5a9-launcher)。服务端独立构建和更新；客户端 DLL、显示配置、PVF 与 NPK 的版本配套见[环境与配置](Docs/开发/环境与配置.md#三端与显示资源配套)。

## 从这里开始

- **只需要可运行文件**：按下面的[快速构建](#快速构建可运行包)生成独立 DLL 包，不必先阅读业务代码。
- **准备修改代码**：阅读[贡献指南](CONTRIBUTING.md)，完成开发构建，再选择对应模块和测试。
- **使用 agent 开发**：先读 [AGENTS](AGENTS.md)，再按[文档索引](Docs/README.md)选读；当前功能与未实现边界以所属模块文档为准。
- **魔界大战95登录器**：[Launcher95](Launcher95/README.md)提供独立WPF界面、单EXE封装、公告与玩家账号功能；沿本服务端公开客户端接口配套，运行部署分别验收。

下文命令默认从仓库根目录执行，也就是包含 `ServerS5A9.sln` 的目录。

## 反馈问题与参与开发

**遇到问题**：请先在 [Issues](https://github.com/dance-z/95jp-server/issues) 搜索相同现象。已有报告可以直接补充复现条件；没有找到时，按下面四行描述即可，不需要先定位源码。

```text
版本：分支、提交号（git rev-parse --short HEAD）或发布版本
环境：系统、数据库版本、客户端与 PVF 版本，是否有自定义修改
复现：从哪一步开始、谁做了什么、是否每次出现
结果：预期行为、实际表现、发生时间及必要的脱敏日志
```

组队或团本问题请注明人数、队长和队员各自看到的现象，以及是否发生换线、掉线重连或跨阶段。例如：“两人通关普雷一阶段后一起走到船头，首次到站未进图；一人返回甲板再进船头后，两人都能进图。”请勿公开账号密码、连接串、玩家数据、完整抓包或游戏资源。

**想贡献代码**：任务提示、NPC 交互、冷门副本细节、协议字段和文档纠错，都欢迎从 Fork 提交 [Pull Request](https://github.com/dance-z/95jp-server/pulls)。只补充一个能稳定复现问题的测试也有帮助。

- 请从 `dev-dance` 新建分支，提交 PR 时将目标分支选为 `dev-dance`。一个 PR 解决一个问题，写清修复前后表现、验证步骤和未验证的部分。测试要求见[贡献指南](CONTRIBUTING.md#验证)。
- 涉及存档迁移、奖励结算、交易或多人同步的大改，建议先开 Issue 讨论兼容性和回退办法。参考其他项目时，请注明来源、版本和许可。
- 自定义倍率、特色商城和改变原版平衡的玩法建议保留在自己的 Fork。其中可独立复用的通用修复，欢迎拆出来单独提交。

如果你的 Fork 只复制了 `main`，可以在本地克隆的 Fork 根目录这样开始（把 `fix/quest-hint` 换成你的分支名）：

```bash
git fetch https://github.com/dance-z/95jp-server.git dev-dance
git switch -c fix/quest-hint FETCH_HEAD
```

维护者利用业余时间处理反馈，优先看影响核心流程且能复现的问题，不承诺固定回复或合并时间。

## 快速构建可运行包

### 1. 准备构建环境

安装 .NET 10 SDK，在终端执行 `dotnet --list-sdks`，确认存在 `10.0.x`。使用发布脚本时安装 PowerShell 7。首次构建需要能访问 NuGet 源。 [.NET 10 SDK](https://dotnet.microsoft.com/zh-cn/download/dotnet/10.0)

以下命令获取默认分支。准备贡献代码时，请先按[参与开发说明](#反馈问题与参与开发)在自己的 Fork 上建立工作分支，再执行两条构建命令。

```text
git clone https://github.com/dance-z/95jp-server.git
cd 95jp-server
dotnet build ServerS5A9.sln -c Release
dotnet build Tools/StorageMigration/StorageMigration.csproj -c Release
```

服务端和迁移工具的直接依赖在各自的项目文件中固定版本。编译期分析器使用 .NET 10 SDK 自带的 Roslyn。构建所需的 `PvfLib` 和分层检查项目源码随仓库提供。 [服务端项目](Server/DfoServer/DfoServer.csproj) · [迁移工具项目](Tools/StorageMigration/StorageMigration.csproj) · [分层检查项目](Tools/ArchitectureCheck/ArchitectureCheck.csproj)

| NuGet 包 | 版本 |
|---|---|
| MySqlConnector | 2.6.2 |
| Microsoft.Data.Sqlite | 10.0.9 |
| SQLitePCLRaw.bundle_e_sqlite3 | 3.0.3 |

构建还原上述 NuGet 包及其传递依赖。运行服务端或资源相关测试时，请为该实例提供匹配的 `Data/Pvf/Script.pvf`。选择 MariaDB 的实例还需要能够连接到已导入的 MariaDB 游戏库。

仓库内的 `Dependencies/NuGet` 提供服务端和迁移工具所用的 NuGet 原包及平台 SQLite 原生库。各项目的锁文件记录版本与内容哈希。需要离线构建时，从仓库根目录执行下列命令。

```text
dotnet restore ServerS5A9.sln --configfile Tools/ServerDll/NuGet.Offline.Config --locked-mode -p:NuGetAudit=false
dotnet build ServerS5A9.sln -c Release --no-restore
dotnet restore Tools/StorageMigration/StorageMigration.csproj --configfile Tools/ServerDll/NuGet.Offline.Config --locked-mode -p:NuGetAudit=false
dotnet build Tools/StorageMigration/StorageMigration.csproj -c Release --no-restore
```

离线发布服务端时，给 `Tools/Build-Server.ps1` 加 `-Offline`。需要发布迁移工具的 Linux x64 DLL 包时，使用同一离线源和锁文件。

```text
dotnet publish Tools/StorageMigration/StorageMigration.csproj -c Release -r linux-x64 --self-contained false -p:UseAppHost=false -p:RestoreConfigFile=Tools/ServerDll/NuGet.Offline.Config -p:RestoreLockedMode=true -p:NuGetAudit=false -o dist/migration-linux-x64
```

### 2. 发布目标平台的程序

保留独立构建脚本，不再生成服务端 EXE 或服务端界面程序。安装 PowerShell 7 与 .NET 10 SDK 后执行：

```powershell
pwsh -NoProfile -File Tools/Build-Server.ps1
# 使用新的隔离输出目录，构建不修改运行目录或玩家数据
pwsh -NoProfile -File Tools/Build-Server.ps1 -OutputDirectory dist/server-dll-1 -Version v1.0.0 -Zip
# 其他平台按需指定 -Runtime linux-x64、linux-arm64、osx-x64 或 osx-arm64
```

默认输出 `build/server-dll/`，包含 `DfoServer.dll`、`PvfLib.dll`、依赖、运行时配置、启动脚本、许可和 `server-module.json`。输出目录必须不存在，避免混入旧程序；重新构建选新目录。没有客户端、PVF、数据库、日志或个人配置。原 `build-single-server.bat` 兼容入口也改为构建 DLL 包。

Windows 和 Linux x64 可分别发布到独立目录。随包部署完整的 DLL、对应平台的 SQLite 原生库和 `server-module.json`。

```powershell
pwsh -NoProfile -File Tools/Build-Server.ps1 -Runtime win-x64 -OutputDirectory dist/win-x64
pwsh -NoProfile -File Tools/Build-Server.ps1 -Runtime linux-x64 -OutputDirectory dist/linux-x64
```

### 3. 放入资源并启动

目标机器安装与架构匹配的 [.NET 10 ASP.NET Core Runtime](https://dotnet.microsoft.com/zh-cn/download/dotnet/10.0)。自行放置匹配客户端的 `Data/Pvf/Script.pvf`；如已有存档，继续使用原 `Data`，不要另建目录代替。

运行账号需要能在程序目录创建和打开 `.95jp-module.lock`，也需要写入实际的 Data 与 Logs 目录。容器部署时，为程序安装目录或该锁文件提供可写挂载。

Windows 运行构建目录中的 `start-server.bat`；Linux/macOS 运行 `bash start-server.sh`。也可直接执行 `dotnet DfoServer.dll` 并传原命令行参数，**不要求安装或打开 95JP 启动器**。脚本开启本机 GM 端口 23102/23103，参数可覆盖；停服用 Ctrl+C 等待正常保存退出。

与新版 95JP 启动器配套时，将整个 DLL 包放到 `ServerS5A9/.95jp-runtime/`，存档、PVF、日志、显示配置和外部业务配置仍在 `ServerS5A9/Data`、`Logs`、`Resources`。包内启动脚本识别此布局，直接启动也使用同一份数据。更新前停止服务，覆盖该目录的程序及依赖，不必重新构建启动器；保留模块清单和全部依赖，不要只换一个 DLL。启动器不内置服务端，也没有内置回退。

构建过程只编译和打包，不启动服务、不自动测试或操作存档。构建通过与游戏验收分别记录。详细参数见[环境与配置](Docs/开发/环境与配置.md)。

### 4. 本机或局域网连接

默认地址为 `127.0.0.1`，频道端口 **TCP 23100**、游戏端口 **TCP 23101**。本机连接直接使用默认值；其他机器连接时，指定该机器可访问的服务端 IPv4，并确保两个端口均可达：

```powershell
./dist/win-x64/start-server.bat --server-ip auto
# 多网卡时可手动指定地址，替换为服务端实际 IPv4
./dist/win-x64/start-server.bat --server-ip 192.168.0.10
```

macOS/Linux 的 `start-server.sh` 接受相同参数。`auto` 自动选择活动网卡地址，多网卡环境应核对实际选择结果。开发 GM 端口默认关闭；全部参数、后台运行和抓包方法见[环境与配置](Docs/开发/环境与配置.md)。

命令行开发接口见 [GM 工具](Docs/开发/GM.md)；配套 95JP 启动器提供本机 GM 界面，以服务端实际就绪状态和能力为准。

### 5. 可选组队 / 决斗进程内 UDP 中继

服务端默认采用玩家直连（`--party-relay Off`，不额外监听任何 UDP 端口）。在公网多 NAT 或直连受限场景下，推荐开启按玩家对自适应的 `Auto` 模式，或按需启用全员中继 `On` 模式：

```powershell
# 推荐：按玩家对自适应（L1 直连优先，实锤直连失败的对自动切 L2 纯 UDP 中继）
dotnet DfoServer.dll --server-ip <服务端公网IPv4> --party-relay Auto --party-relay-ports 23200-23215

# 可选：全员强制走进程内 UDP 中继（组队与决斗场均生效）
dotnet DfoServer.dll --server-ip <服务端公网IPv4> --party-relay On --party-relay-ports 23200-23215
```

- **命令行开关**（参数值不区分大小写）：
  - `--party-relay Off|Auto|On`（默认 `Off`）：
    - `Off`：纯玩家直连，不监听 UDP 端口；
    - `Auto`（推荐）：仅作用于组队（与决斗场隔离）。默认按玩家对优先下发 L1 直连；仅当某对玩家在副本内实锤落入 `NativeChannel` TCP 兜底写出战斗帧后，才记入 5 小时失败记忆并在回城提示重组，后续仅将该坏边升至 L2 纯 UDP 中继，同队其余直连正常的队友不受影响；同公网 IP 多人队（如网吧/同屋双开）按 `(来源公网 IP, 入口端口)` 按边独立分配，互不干扰；
    - `On`：组队与决斗场统一走进程内纯 UDP 中继。
  - `--party-relay-ports <区间或逗号列表|auto>`：固定 UDP 端口池（4–16 个不重复端口，跨队复用；本机回环测试可用 `auto` 分配 4 个临时端口）；
  - `--party-relay-ip <IPv4>`（可选）：单独指定通告给客户端的中继 IPv4，默认沿用 `--server-ip`（当 `--server-ip connection` 时须显式指定）。
- **等价环境变量**：`DFO_PARTY_RELAY`（`Off` / `Auto` / `On`）、`DFO_PARTY_RELAY_PORTS`、`DFO_PARTY_RELAY_IP`（另支持诊断开关 `DFO_PARTY_RELAY_SHADOW=1`，仅规划观测不改写端点）。
- **运行时热切换 `Off / Auto / On`**（无需重启）：
  - 前提：服务端启动时须已开启 `--gm-port <端口>`（例如 `23102`）且以 `Auto` 或 `On` 配置了 UDP 端口池；若以 `Off` 启动则未绑定 UDP 监听，热切换会返回 `ERR UDP监听未配置，启用须在启动时指定 Auto 或 On`，需改参数重启。
  - 切换命令（支持 `Off` / `Auto` / `On`，不区分大小写；返回 `OK Off` / `OK Auto` / `OK On`）：

```powershell
# 查看当前模式
dotnet DfoServer.dll --gm-port 23102 --gm party-relay
# 切换为按对自适应 Auto / 全员中继 On / 纯直连 Off
dotnet DfoServer.dll --gm-port 23102 --gm party-relay Auto
dotnet DfoServer.dll --gm-port 23102 --gm party-relay On
dotnet DfoServer.dll --gm-port 23102 --gm party-relay Off
```

  - Linux / Docker 容器内也可直接向本机 GM 文本口发一行指令（例如 `printf 'party-relay auto\n' | nc 127.0.0.1 23102`）。热切换仅对**后续新建或重组**的队伍生效，不打断已在队成员，不影响决斗场，且不写库（重启后恢复启动参数/环境变量）。
- **端口与容器映射**：中继只监听 UDP，与频道/游戏服的 TCP 监听互不冲突，可直接复用现有频道端口段的 UDP 协议（例如 `23200-23215/udp`）。公网 NAT 映射须保持内外同号且放行 UDP；Docker 部署时补充 `-p 23200-23215:23200-23215/udp`。
- **生效核验**：启动后查看 `Logs/ready.json` 中的 `PartyRelayPorts` 与 `Logs/server.jsonl` 的 `party_udp_relay_started` 事件；`Auto` 模式重点观察 `party_relay_auto_native`（命中直连失败记入缓存）、`party_relay_auto_projected`（重组升 L2 下发端口）、`party_relay_auto_forwarded`（L2 纯 UDP 实际转发成功）以及 `party_relay_auto_planned` / `party_relay_auto_failed`；`On` 模式查看 `party_udp_relay_group_released` 的 `Counters`（`Learned` / `Forwarded` / `LearningDrops`）。详细机制见 [队伍模块文档](Docs/模块/队伍.md#可选的进程内-udp-中继) 与 [开发 GM 文档](Docs/开发/GM.md#1-能改什么)。

## 运行目录与数据

以下是独立包平铺布局；通过启动器或 `.95jp-runtime` 内脚本运行时，Data、Logs、Resources 位于父级 `ServerS5A9/`。路径不跟随终端当前目录：

```text
程序目录/
  DfoServer.dll 及其余依赖文件
  DfoServer.runtimeconfig.json
  server-module.json
  Resources/
  Sqlite/game_schema.sql    首次建库使用的完整结构
  start-server.bat / start-server.sh
  Data/
    Pvf/Script.pvf           自行提供
    database.json           MariaDB 运行配置
  Logs/
    server.jsonl            服务日志
    ready.json              本次启动信息
```

服务端启动使用命令行参数。PVF 和 Data 默认位于程序目录，可用 `--pvf-path`、`--data-dir` 指定其它位置，宿主传入的数据、日志和资源路径优先。启动器的本地设置用于生成启动参数。重复登录固定为 `ReplaceExisting`，验证凭据后替换旧连接。

### MariaDB 配置

在实际运行实例的 Data 目录下创建 `database.json`，填入已验证的 MariaDB 游戏库和该实例的连接信息。以下示例中的地址、库名、账号和密码均为占位值。

```json
{
  "schema_version": 1,
  "provider": "MariaDB",
  "connection_string": "Server=db.example.invalid;Port=3306;Database=replace_with_imported_schema;User ID=replace_with_runtime_user;Password=replace_with_password"
}
```

从 SQLite 迁移时，先冻结源库副本，再用迁移工具的 `export` 和 `import-game-schema` 生成完整游戏库。已有 MariaDB 旧库请先停写、备份，在副本上核对当前分支 `upgrade-game-schema` 支持的起始版本和升级回执，不要手工改版本号。用回执中的库名配置 Serve，启动后核对 `Logs/ready.json` 的 `DatabaseProvider`、`DatabaseIdentity`、`SaveVersion` 和 `PhysicalSchemaRevision`。同一 MariaDB 游戏库由一个运行实例持有写入权。真实连接配置保存在实例私有目录。 [迁移工具](Tools/StorageMigration/README.md) · [切换与回退](Docs/开发/MariaDB切换与回退.md)

## 开发构建

无需准备 PVF 即可运行基础检查：`powershell -NoProfile -ExecutionPolicy Bypass -File Tools/Check-Development.ps1`（macOS/Linux 使用 `pwsh`）。它包含构建期分层检查、合成资源测试和 `--selftest-core`；完整资源集成与 TCP 验证要求见[贡献指南](CONTRIBUTING.md#验证)。

准备运行或自测时，可先把 PVF 放进源码的 [Data/Pvf](Server/DfoServer/Data/Pvf/README.md)，构建会将它复制到输出目录。以下方式直接运行 Debug 构建：

```powershell
dotnet build ServerS5A9.sln -c Debug --nologo
dotnet run --project Server/DfoServer -c Debug --no-build -- --help
# 准备好 PVF 后启动，按需记录应用层包
dotnet run --project Server/DfoServer -c Debug --no-build -- --packet-capture
```

输出在 `Server/DfoServer/bin/Debug/net10.0/`。日常调试用 `build` / `run`，分发用上面的 `Tools/Build-Server.ps1`。开发时使用明确的 `dotnet run` 或 DLL 路径，避免运行旧输出。具体阅读顺序、代码入口与验证要求见[贡献指南](CONTRIBUTING.md)。

## 项目导航

| 路径 | 内容 |
|---|---|
| [Server/DfoServer](Server/DfoServer) | 服务端主程序、业务、协议、持久化与内置 C# 测试 |
| [Tools](Tools) | 后台启停、仓库检查和本机 GM 管理接口 |
| [Docs/README.md](Docs/README.md) | 按模块查找业务、协议、资源和开发文档 |
| [AGENTS.md](AGENTS.md) | agent 阅读顺序、修改边界与交付要求 |
| [CONTRIBUTING.md](CONTRIBUTING.md) | 开发准备、源码导航、验证及协作流程 |
| [LICENSE](LICENSE) | AGPLv3 完整条款 |
| [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md) | 第三方组件、版权与许可正文 |

## 常见问题

| 现象 | 处理方法 |
|---|---|
| 找不到 `dotnet`，或 SDK 不支持 `net10.0` | 安装 .NET 10 SDK，重新打开终端，用 `dotnet --list-sdks` 确认 |
| NuGet 还原失败 | 检查网络和配置的 NuGet 源；项目依赖以 csproj 为准 |
| 构建成功，启动提示缺少 PVF | 检查实际运行程序旁的 `Data/Pvf/Script.pvf`；Linux 路径大小写也须一致 |
| 启动提示缺少建库 SQL | 完整复制发布目录，确认程序旁存在 `Sqlite/game_schema.sql` |
| 数据库基线或版本不受支持 | 核对程序与数据是否匹配；保留不兼容的数据库原文件，另用独立目录建库 |
| 发布包缺少 MySqlConnector 或 SQLite 原生库 | 使用对应平台的完整发布目录，并检查 `server-module.json` 的文件清单 |
| MariaDB 启动时拒绝 schema 或写入锁 | 核对回执对应的 219/15 游戏库及正在运行的实例 |
| 端口被占用或只能本机连接 | 核对进程、`--server-ip`、监听地址及两个 TCP 端口；参数示例见环境文档 |
| 提示已有 `stop.request` | 确认旧实例已退出，再移除本实例 `Logs/stop.request` 后启动 |

提交问题时附上所用命令、运行平台、错误文本和必要日志片段，不上传账号凭据或玩家数据库。

---

## AI 协作、二开指南与 FAQ

### 配套三仓全景（`server95` 独立组织）
- **游戏服务端（本仓）**：`https://gitee.com/server95/game-server.git` — 95 服务端（MariaDB 219/15）、玩家公网入口与客户端 `23104` 端口服务
- **登录器**：`https://gitee.com/server95/launcher.git` — Windows 单文件登录器与 `Dfo95Shield` 原生透明解密护盾
- **GM 桌面端**：`https://gitee.com/server95/gm-tool.git` — 远程管理工具、PVF 双盐加解密与登录器一键打包

### 给 AI 助手 / 二开者的协作约定
1. **PVF 双盐保护接口入口**：
   - 配置与校验：`Server/DfoServer/ServerOptions.cs`、`Server/DfoServer/Application/ServerCommand.cs`；
   - 接口实现：`Server/DfoServer/Network/Management/GmWebServer.PvfKey.cs`（路由 `POST /client/pvf/key`，复用客户端口 `23104`，无需新增 NAT 映射；管理口直接返回 `404`）；
   - 定点自测：`Server/DfoServer/SelfTests/GmWebServerTests.PvfKey.cs`（49 项断言）。
2. **线上切服与改动铁律**：
   - 严禁未经物理冷备直接改线上库或回灌旧玩家库；不将真实 `DFO_PVF_SERVER_SALT`、数据库密码或 TLS 私钥写入仓库、日志或回执；
   - 每次修改服务端后，必须保证 Release 构建 0 警告 0 错误，并通过受影响模块的定点自测。
3. **MariaDB 部署/重建前必问项**：
   - 新建、迁移或重建 MariaDB 容器前，AI 助手**必须先向用户确认服务器总内存、是否与游戏服同机、预估在线人数**，再设定 `innodb_buffer_pool_size`、容器 `--memory` 上限和 `max_connections`（严禁沿用 96M / 512M / 40 等小规格试验参数；8G 同机推荐容器 `--memory=2g`、`--innodb-buffer-pool-size=1G`、`--max-connections=120`）。

### PVF 加密部署与排障 FAQ
- **Q1：服务端怎么开启 PVF 双盐密钥下发？需要新开端口吗？**
  - **不需要新开任何 NAT 端口**，直接复用客户端网页端口 `23104`。只需通过 `0600` 权限私有环境文件向服务端进程注入两个环境变量：
    - `DFO_PVF_SERVER_SALT=<64位十六进制>`（需与 GM 工具加密 `Script.pvf` 时使用的 `ServerSalt` 完全一致；不配置时接口返回 `404 not_configured` 保持兼容；格式非法会启动 fail-fast 退出码 `2`）；
    - `DFO_PVF_ALLOW_PLAINTEXT=true|false`（默认 `false`，强制仅允许加密 PVF；灰度过渡期设为 `true` 可同时兼容旧明文客户端与新加密客户端）。
- **Q2：服务端本身读取的 `Script.pvf` 需要加密吗？**
  - **不需要**。服务端继续加载原版明文 `Script.pvf`，仅玩家客户端侧使用加密版 `Script.pvf` + 配套单文件登录器。
- **Q3：如何快速核实线上 `/client/pvf/key` 路由已生效？**
  - 用任意错误凭据向 `http://<服地址>:23104/client/pvf/key` 发一次 POST：若返回 `401 Unauthorized` 且响应头含 `Cache-Control: no-store` 即代表新接口已生效；若返回 `403` 说明跑的还是未合入 Phase 3 的旧版服务端。
