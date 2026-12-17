# 离线存档保全工具

[返回服务端搭建指南](../../README.md#mariadb-配置) · [准备新游戏库](#准备新游戏库) · [导出与导入](#导出与导入) · [升级已有游戏库](#升级已有游戏库) · [反向恢复与工具说明](#反向恢复与工具说明)

当前正式服务使用 **MariaDB 219/15**。下列命令从仓库根目录用 PowerShell 7 执行。先用独立实例演练，所有私有文件都放在仓库外。现有存档必须先停写、备份并确认可恢复。有关正式切换的步骤见[切换与回退](../../Docs/开发/MariaDB切换与回退.md)。

```powershell
dotnet build Tools/StorageMigration/StorageMigration.csproj -c Release
$tool = './Tools/StorageMigration/bin/Release/net10.0/StorageMigration.dll'
dotnet $tool --help
```

需要离线还原时，先执行 `dotnet restore Tools/StorageMigration/StorageMigration.csproj --configfile Tools/ServerDll/NuGet.Offline.Config --locked-mode -p:NuGetAudit=false`，再给构建命令追加 `--no-restore`。

## 准备新游戏库

已有冻结的 SQLite 219 副本时直接跳到下一节。没有存档时，下面提供一种按当前源码推导的离线初始化方法，先在**全新目录**演练，以完整导入回执和实际启动检查为准。这里依赖 [离线 GM](../../Server/DfoServer/Development/DevelopmentCommands.cs) 创建仓储时调用的 [SQLite 初始化逻辑](../../Server/DfoServer/Persistence/SqliteDatabaseBootstrap.cs)。该步骤不启动游戏监听，也不产生可直接用于正式 Serve 的 MariaDB 库。

先按[快速构建](../../README.md#快速构建可运行包)生成对应平台的 DLL 包。修改示例中的目录和 PVF 绝对路径。`$work` 必须是不存在的新目录，不要指向已有实例的 `Data`。以下示例使用 Windows x64 发布包，其他平台请换成对应的 DLL 路径。

```powershell
$work = 'D:/95JP-private/new-game-01'
$pvf = 'D:/95JP-private/resources/Script.pvf'
if (Test-Path -LiteralPath $work) { throw '请换一个全新工作目录' }
New-Item -ItemType Directory -Path $work | Out-Null
$seed = Join-Path $work 'seed'
$source = Join-Path $seed 'game.db'
dotnet ./dist/win-x64/DfoServer.dll --data-dir $seed --pvf-path $pvf --gm list
if ($LASTEXITCODE -ne 0) { throw '离线初始化失败，请先核对输出' }
```

预期查询结果为 `OK count=0`，并在 `seed/` 下生成 `game.db`。等待进程退出，确认没有其他写入者和未合并的 WAL。不要手动删除 WAL，也不要往 MariaDB 直接执行 SQLite 的 `game_schema.sql`。

## 导出与导入

1. 沿用上节的 `$tool`、`$work`。如使用已有 SQLite 219 冻结副本，先设置 `$work` 为仓库外的独立工作目录，并将 `$source` 改成副本文件的绝对路径。使用与本分支匹配的原始表结构，输出包目录和回执文件必须尚不存在。
2. 在 `$work` 下自建 `migration.json`。示例只用于创建独立目标库，迁移账号需要创建数据库和表等权限。**导入时工具自行生成库名**，不使用连接串指定的目标库名。迁移凭据不要交给游戏进程。

```json
{
  "ConnectionString": "Server=127.0.0.1;Port=3306;User ID=YOUR_MIGRATION_USER;Password=YOUR_PASSWORD",
  "Purpose": "isolated-r95-migration"
}
```

3. 导出、导入并读取回执。工具逐字比较 SHA-256 字符串，示例将摘要转成小写。

```powershell
# 新服沿用上节的 $source。已有存档时，先将 $source 设为冻结副本的绝对路径。
$package = Join-Path $work 'package'
$config = Join-Path $work 'migration.json'
$receipt = Join-Path $work 'import-receipt.json'
$sha = (Get-FileHash -LiteralPath $source -Algorithm SHA256).Hash.ToLowerInvariant()
dotnet $tool export --source $source --expected-sha $sha --output $package
if ($LASTEXITCODE -ne 0) { throw '导出失败，停止后续操作' }
dotnet $tool import-game-schema --package $package --connection-file $config --receipt $receipt
if ($LASTEXITCODE -ne 0) { throw '导入未完成，请保留现场核查' }
Get-Content -Raw -LiteralPath $receipt | ConvertFrom-Json | Select-Object State,Scope,Schema,BusinessVersion,PhysicalRevision
```

4. 逐项确认 `State=progress_verified`、`Scope=game_schema_snapshot`、`BusinessVersion=219`、`PhysicalRevision=15`。只有状态字段相同还不够，分域导入也可能使用相同状态。保存本次回执和原始导入包，将 `Schema` 对应的库授权给独立运行账号，再按[运行配置](../../README.md#mariadb-配置)填写 `Data/database.json`。首次启动后核对就绪文件和角色数据。

## 升级已有游戏库

`upgrade-game-schema` 识别本分支映射匹配的 219/13、219/14 和当前 219/15。先停止所有写入者并备份，在独立副本上验证。另建 `upgrade.json`，结构与上述迁移连接文件一致，但 `ConnectionString` **必须包含 `Database=实际副本库名`**。先核对连接目标，再执行以下命令。

```powershell
$upgrade = 'D:/95JP-private/upgrade.json'
dotnet $tool upgrade-game-schema --connection-file $upgrade
if ($LASTEXITCODE -ne 0) { throw '升级未通过，保留原库和回执并停止切换' }
```

[升级实现](MariaGameUpgrade.cs)取得运行写入锁并核验映射。版本 13 需要调整活动任务接取索引，随后创建或校验邮件奖励回执表并更新版本标记。核对输出 `State=game_schema_verified`、`Schema`、`BusinessVersion=219` 和 `PhysicalRevision=15`。该命令可能执行 DDL，不能用作运行中实例的只读探测。

## 反向恢复与工具说明

`restore-game-schema --template <原SQLite导入包> --expected-template-sha <manifest.json的SHA256> --connection-file <隔离连接JSON> --output <新目录>` 支持与原包匹配的 219/13、219/14、219/15 及旧版 215/12 隔离库。先停写，连接串指定库名，保留完整原包。工具重建新的 SQLite 并校验数据。**当 MariaDB 专有的邮件奖励回执表已有记录时，会拒绝逆向恢复**，避免旧 SQLite 丢失这些事实。不要清空回执绕过检查。详见[恢复实现](MariaGameRestore.cs)。

以下 `stage` 和分域命令用于单独验证数据运输或某项存储能力。`stage_only` 目标没有完整游戏业务约束，不能配置为正式游戏库。

从仓库根构建和运行：

```text
dotnet build Tools/StorageMigration/StorageMigration.csproj -c Release --nologo -m:1
dotnet Tools/StorageMigration/bin/Release/net10.0/StorageMigration.dll --help
dotnet Tools/StorageMigration/bin/Release/net10.0/StorageMigration.dll selftest --output <全新测试目录>
```

CLI中的`export`要求冻结副本路径、预期SHA256及全新数据包目录。输入有非空WAL、指纹不符、无rowid表、视图或保留名称时拒绝本次导出。支持普通列、生成列、NULL、Int64、有效UTF-8、BLOB和REAL；每字段上限64MiB。列序、rowid、存储类型、原DDL、索引/触发器和序列水位保存在数据包中。REAL及混合类型列采用带类型二进制运输；整数不经过浮点数。

`stage`、`verify-stage`、`restore-stage`读取私有连接JSON：

```json
{"ConnectionString":"<隔离数据库连接串>","Purpose":"isolated-r95-migration"}
```

连接材料不放命令行或Git。迁移账户需要创建任务独立schema及其中的表/数据；这不代表游戏运行账户权限已验。工具只创建`r95_stage_<随机run id>`，拒绝已有schema，不执行DROP DATABASE或重放旧run。每表数据及其行数/摘要账本同事务提交；失败保留DDL、已提交表和`copying`状态供检查，不能标记通过。DDL及提交结果不明时不自动删除目标或重放。

回读采用一致只读快照，核对manifest、实际表/列/主键、逐表账本、行数及含rowid的有类型摘要。运输schema另含两张内部元数据表，因此源264表在目标中为264运输表加2元数据表；内部`sqlite_sequence`仅作原序列数据运输。

`restore-package`直接从包恢复；`restore-stage`只从已核对的MariaDB快照取值。恢复仅写新目录和新库，先建原表、导入历史值/rowid、恢复sequence，再建显式索引及触发器，避免重放历史触发器。生成列由原DDL计算并逐值比较。保留`user_version`/`application_id`，完整性、外键、结构及值核对通过后才写receipt。恢复库不承诺字节SHA与源文件相同。

`selftest-maria`在指定隔离MariaDB中验证运输/恢复、篡改/重复目标拒绝、表级晚失败及账本回滚、主键漂移、一致快照、1205主动整笔回滚和1213单胜者提交。它不启动游戏或验证游戏owner/GM/玩法。

`import-accounts`从已验数据包迁入新的`r95_accounts_<run id>`，只接受v214已知账号DDL/键/类型；源DDL变化先复审。保留账号UTF-8字节、NULL、凭据BLOB、整数及rowid；数据与`account_verified`阶段在同事务提交，回读有类型摘要相等后写receipt。MariaDB中的账号ID采用完整LONGBLOB唯一键，保留BINARY及NULL语义。目标另有physical_revision=1、account_only范围/来源/映射元数据；不供整个游戏启动。该范围是逐表运行适配的首批，不能把其余业务表标为已迁入。

`import-character-directory`从同一冻结数据包迁入新的`r95_directory_<run id>`。仅接受v214已知角色DDL、42个源列与三组源身份唯一键，保留全部源值/rowid、JSON文本、可空返回位置、名称NOCASE和account BINARY语义。目标`character_directory_only`另带物理revision、来源、映射、phase及原sequence；数据回读、触发器和下一ID核对后才写`directory_verified`及receipt。DDL与数据不是整批事务；中途失败保留隔离目标，不覆盖旧schema或自动续写。目录本身没有子表，完整角色创建/进度、资产外键和原库存版本触发器尚未在此范围实现。

`import-character-progress`提供独立`r95_progress_<run id>`六表候选，范围为账号、角色头、角色/账号已完成任务、技能及活动主线任务。按原依赖迁入，外键始终开启；真实复合FK保护角色/账号归属。全部列及源rowid逐值回读一致后恢复角色高水位、安装ID检查，最后才写physical revision 2、character_progress_only与progress_verified。四张子表的源隐式rowid使用独立AUTO_INCREMENT行键保全，不改变原业务主键。

账号键为完整VARBINARY(192)，依据现有64个UTF-16单元合法接口。导入前逐值检查，超限源拒绝且不丢弃/截断；扩大接口或迁入超限存量需另定profile。活动接取ID的源部分索引映射为生成的完整二进制键，全零GUID豁免；NULL、NUL后缀、原始文本与整数边界分别保留。legacy account_only与character_directory_only候选不被原地升级或覆盖。完整仓储、其它物理schema与GM仍未兼容，不能用此候选启动全游戏。

同一`import-character-progress`命令也支持明确的v215来源：使用physical revision 3、七表映射和独立指纹，新增强者之路领奖表；v214仍使用原revision 2六表映射。新表按原DDL不加账号/角色/邮件外键，历史领奖事实不随来源消失；保留源隐式rowid、复合唯一键、周次/累计条件及64位字段。完整活动统计/邮件并未因此兼容。

冻结v214源可先用服务端`--storage-source-copy <私有JSON>`生成新v215副本，再以本工具导出并逐表比较旧264表数据/rowid，单独核新增第265表。复制入口的升级receipt不声称逐值验证；原源SHA、复制输入和每个新包分别留存。实验中的合成领奖记录必须标明来源，不能算真人或现服迁入数据。

`import-character-state`只接受已审v215来源，创建独立physical revision 4/character_state_only的16表部分候选。沿原七表再迁入九张角色附属状态表，保留character_id/rowid别名、复合FK、疲劳附属级联、缺失/default、JSON数组与64位值；每张源表全部列与有类型rowid摘要需相等。旧214/215 progress profile继续由原命令处理，不能用state命令改号放行214，不能以16表完成宣称全游戏兼容。

`import-character-learning`只接受215，新增physical revision 5/character_learning_only的24表部分候选，包含前16表与六技能表、钱包元数据/legacy达人契约。明确保留可空账号键、无FK钱包、复合绑定FK、完整keys/children字节与原rowid。旧profile不改号。只读27号权益有统一JSON语义；货币余额/账号材料、完整钱包/资产事务与全部玩法仍未兼容。

`import-account-wallet`在215来源上提供physical6/account_wallet_only的28表部分候选。两个审计表以audit_id保持rowid别名，并分别读取sqlite_sequence恢复下一ID；已删除的高位ID不能只靠MAX忽略。created_at保持TEXT和原值，新写默认UTC秒级文本。迁入后钱包/材料组件可双provider验证，完整库存/其它业务仍未兼容。

源码及发布程序遵循仓库[第三方声明](../../THIRD-PARTY-NOTICES.md)。Linux发布在本机执行，目标只运行已构建产物。后续最终schema、存储适配与切换边界见[迁移设计](../../Docs/开发/MariaDB迁移设计.md)。


`import-character-read`提供215/physical7/character_read_inventory的69表候选，覆盖完整角色加载和物品写入参与者及邮件/公会仓库约束依赖。全部源DDL及显式索引/触发器身份需匹配静态映射；逐值核对包括生成列、NULL、原rowid和历史序列。旧profile继续保留。当前不能用于启动全部游戏写路径或GM。

完整读取对照入口为`DfoServer --selftest-character-read <私有JSON>`。JSON的Purpose为`isolated-r95-character-read-tests`，SQLite输入使用Source与SourceSha256，MariaDB使用ConnectionString（仅限隔离r95_progress_库）；Output必须为新报告路径，Expected可指向同源SQLite报告以比较全部角色快照。Maria阶段另验证真实物品事务和竞争，不连接玩家运行库。


`import-character-write`提供215/physical8/character_write_inventory的91表候选，覆盖建角、保存和完整库存事务闭包。条件写入/来源幂等保留零命中，完整自然键、促销衔接约束、全部列/rowid/历史序列保留；当前季键512码点、促销作用域128码点为索引预算，超限输入保留源并拒绝。其它玩法仓储、GM与全游戏provider仍未完成。

`DfoServer --selftest-character-write [私有JSON]`无配置验证SQLite；Maria配置Purpose为`isolated-r95-character-write-tests`，ConnectionString只指向自有隔离r95_progress_库。它运行建角/保存/完整库存参与者及相关约束，调用方持有真实外层事务，不启动游戏监听或访问玩家运行库。


`import-character-growth`提供215/physical9/character_growth_quests的143表候选，追加成长/任务/结算、掉落与公会/活动回执依赖。事件/操作/接取FK键当前预算256码点，源超限拒绝且保留；全部列/rowid/序列及部分索引、NULL安全JSON约束单独映射。旧profile保持，不据此启动全游戏。

`DfoServer --selftest-character-growth <私有JSON>`要求Purpose为`isolated-r95-character-growth-tests`、PvfPath指向可只读解析的资源；无ConnectionString测试SQLite，有ConnectionString则仅允许自有r95_progress_隔离Maria库。它复用必要目录、冻结事实与原事务参与者，不计算整包PVF哈希，不监听游戏、不访问玩家运行库。


`import-character-transfer`提供215/physical10/character_transfer_assets的146表候选，加入拍卖挂牌/寄金币额度/本金续封来源账本。来源长键保留完整唯一性与独立rowid，挂牌历史高水位和ID范围保持。本金的即时FK依赖已验证的先建邮件/再引用及先清来源/再删邮件顺序，不能当作任意deferred事务的通用映射。

`DfoServer --selftest-character-transfer [私有JSON]`无配置验证SQLite，有配置时Purpose须为`isolated-r95-character-transfer-tests`且ConnectionString仅指自有r95_progress_隔离库。真实参与者使用外层事务，不监听游戏、不访问玩家源；全游戏运行仍不能从此profile启动。

`import-guild`提供215/physical11/guild_shared_transactions的171表候选，在原profile上追加25张公会申请、出勤、仓库历史/回执、贡献结算、NPC与红包/传送回执依赖表。公会NPC个人制作的活跃唯一索引用生成判别列保持；到期非唯一索引保留对应筛选前缀。来源DDL/对象指纹、全部源值、rowid和历史序列仍须逐项核对。回执/制作ID当前预算64码点，超限源保留并拒绝，不截断或跳行；旧profile不改号。

`DfoServer --selftest-guild-storage [私有JSON]`使用真实事务参与者验证公会共享状态，无配置跑SQLite及既有公会定向回归；Maria配置Purpose为`isolated-r95-guild-storage-tests`，只接受自有r95_progress_隔离库。参与者显式返回原提交判据，拒绝可能回滚部分写入，调用方不得因正常返回就无条件提交。该入口不监听游戏，不能用来装配完整Maria运行实例。

`import-game-schema` 提供完整游戏库。SQLite 219 来源映射 269 张源业务表，physical15 另建 MariaDB 邮件奖励回执表。旧版 SQLite 215 来源使用 physical12 和 264 张业务表。当前 Serve 使用 219/physical15。工具保留源 sqlite_sequence 中各表历史高水位，逐值核对全部源列及 rowid。可空文本主键使用独立物理 rowid 和可空 UNIQUE 保留原唯一语义，野兽与团队在途记录保留原部分唯一约束。非唯一部分索引映为相同键的完整索引，查询条件保留。跨表引用的回执、订单、队伍与比赛文本键预算为 64 码点，超长值由严格 SQL 模式拒绝。

当前服务端只使用完整的 219/15 游戏库。旧版 215/12、分域导入和 `stage_only` 库均不能用于当前正式启动。完整导入通过后，仍需按[首次启动](../../README.md#首次启动)验证运行配置和游戏流程。

`DfoServer --selftest-special-storage [私有JSON]` 用于特殊公会副本、卷轴、退票及配额参与者。配置 `Purpose` 为 `isolated-r95-special-storage-tests`，限定自有 `r95_progress_` 隔离库，不监听游戏，不写玩家源。
