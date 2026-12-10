定级：一级（存储事务、请求归属、锁与生命周期、切库和失败恢复）。

# MariaDB迁移设计与验收边界

正式 Serve 要求在 `Data/database.json` 显式配置 MariaDB 219/physical15。角色、认证、设置、活动、拍卖和 GM 账号目录使用同一数据库，通过命名锁限制同一个库的运行写入者。[迁移工具](../../Tools/StorageMigration/README.md)支持新导入、已有 219/13或14 停写升级和离线恢复。physical15增加管理元数据表__r95_mail_rewards，保存稳定发奖回执。已有14库须停写后用upgrade-game-schema升级；重复执行只核结构。含回执的MariaDB库须整体保全，不反向恢复到缺失回执表的旧SQLite。旧档导入、离线 GM 和角色准备属于旧 SQLite 工具。更换数据库本身不保证响应变快，远端 SQL 往返可能放大逐条查询成本。

游戏迁移分支同步 `server-master-sqlite` 的业务变化，GM 工具单独维护在 `GM-tool`；游戏树内旧 `RemoteGm` 目录不能作为兼容基线。同步方法见[上游逻辑迁入](MariaDB上游同步.md)。现有[架构](../规范/服务端架构.md)、[并发规范](../规范/并发事务与响应延迟.md)、[数据库](数据库.md)与[物品扩展](../规范/物品扩展.md)继续约束业务。

## 范围与安全边界

- 允许独立工作树内修改、本机构建、隔离数据库、副本演练和按合同取得一致快照。90 Go、86 MySQL只能只读参考不变量，不能搬字段、协议或业务规则。
- 游戏、GM和离线工具必须在同一存储身份上工作。每个实例只有一个游戏权威writer；MariaDB允许同一权威进程内不同事务并发，不等于允许多个游戏实例共同维护同一批owner。
- 数据库、凭据、私有配置、PVF、资源、运行日志不入Git。数据库连接串不放CLI参数、ready文件、异常正文或普通日志；配置错误只记分类与配置标识。
- 正式停服、改现服连接、切库、开放端口和生产回退必须另获用户明确确认。独立容器测试成功不构成切服授权。
- 共享运行操作先独占创建协调锁并核现场，结束只释放自己的锁；未知持有者不按时间清锁。保留GM证书/口令/23105与现有游戏端口，内部管理口不公开。

## 存储边界及实现方式

MariaDB Serve 给单台数据库服务器上的目标 schema 取零等待命名锁，并在同一非池化连接上登记每次启动独有的身份。新版 `import-game-schema` 预建 InnoDB 锁表 `__r95_runtime_writer` 和唯一锁行；它是运行元数据，不计入 264 张业务表。只支持已校验的完整游戏 schema 和单主库，运行账户需能读取锁表；已有缺此表的演练库不由 Serve 自动升级。

专用写入租约连接每 90 秒执行一次只读查询，防止 MariaDB 将健康的持锁连接判为空闲。保活与关停串行。保活失败时停止定时器、使本次写入身份失效并记录一次故障。故障后的新租约只能由显式启动获取。

普通业务 `Open()` 默认使用 0–64 连接池，空闲回收 60 秒，连接超时 5 秒，命令超时 15 秒。`database.json` 连接串中的 `Maximum Pool Size` 和 `Default Command Timeout` 优先于环境变量 `DFO_MARIADB_MAXIMUM_POOL_SIZE` 和 `DFO_MARIADB_DEFAULT_COMMAND_TIMEOUT`。业务连接按物理会话初始化严格 SQL 模式。writer 租约使用非池化连接，释放时物理断连。

账号凭据 CAS 的 MariaDB 事务主体遇到 1213 或 1205 时，收到整笔事务回滚成功响应后最多短退避重试两次。`mariadb_write_retry` 记录操作、错误码、次数和退避时间。

业务写事务在同一连接内先获取锁行的共享锁，再核对两个命名锁仍由同一连接持有。旧实例丢失命名锁后不能再开始写入；新实例即使拿到命名锁，也只有在能够零等待取得锁行排他锁时才继续启动。既有写事务先提交或回滚，释放后后续启动可重试。同一运行实例的不同账号写事务仍可并发。正常退出先结束监听和连接，再释放运行锁。旧实例丢锁后应停止再重启；该门禁不自动重放业务，也不判定未知 COMMIT 的结果。

SQLite 215 的 `game_schema_snapshot` 已覆盖 264 张业务表。`CharacterRepository` 接收实例选定的 `AccountDatabase`，角色目录、资产和拍卖目录共用该后端；原路径构造仍使用 SQLite。仓储使用同一连接与事务完成业务，确认提交后再返回可发布状态。普通 `Serve` 的统一后端选择和 GM 桥接仍待接入。

保留Game里的领域存储合同和现有程序集结构。首选在Persistence内部做最小ADO边界：显式的数据库配置/工厂、事务上下文、参数绑定与方言方法；不另造一套Character领域模型，不把Persistence或SelfTests拆成新程序集，也不为每个方法套接口。

每个程序实例显式选定provider及目标身份；多个Repository注入同一配置。单次调用只使用其已绑定的provider。禁止进程环境变量在运行中切换provider，禁止连接失败后自动落回SQLite或创建空库。SQLite仍用于原功能回归及迁入/逆向导出验证，默认启动行为保持原样直至正式批准切换。

| 边界 | 现有入口 | 实施要求 |
|---|---|---|
| 装配 | `Application/ServerApplication.cs`、`Infrastructure/ServerRuntime.cs` | 同一配置传给角色、认证、设置、活动、GM目录等全部仓储；ready只增provider/逻辑库ID/schema revision等非敏感身份 |
| SQLite生命周期 | `SqliteGameDatabase.cs`、`SqliteDatabaseBootstrap.cs`、`SqliteMigrations.cs` | 旧初始化、PRAGMA、WAL、历史版本和Backup API留在SQLite实现；不把SQLite迁移逐句发给MariaDB |
| 事务 | `SqliteWriteGate.cs`、各Repository的`BeginWrite/BeginRead` | 连接/事务沿完整调用链传递，内层不得开第二writer、再次排队或自行Commit |
| 查询 | `CharacterRepository*.cs`及认证/设置/拍卖/活动仓储 | 分批把实际需要共享的参数与reader签名改为ADO类型；每批先保持SQLite构建、语义和定点用例 |
| 专用路径 | `SqliteImmediate.cs`、`CharacterRepository.ImmediateTown.cs` | 保留SQLite native零忙等路径；MariaDB单独实现同等“owner内不排队”的合同，不能用1秒timeout冒充零等待 |
| 离线工具 | `OfflineCharacterPreparation.cs`、`DevelopmentCommands.cs`、`BattlePassDefaultConfiguration.cs` | 审计硬编码`game.db`、备份、锁与查询；MariaDB模式不能误开本地SQLite。暂不支持的工具在任何写入前明确拒绝 |
| 角色复制 | `CharacterRepository.Copy.cs/CopyTables.cs` | PRAGMA/表白名单/连接级`CreateFunction`需要显式适配；不把SQLite UDF依赖漏进MariaDB |

迁移CLI可用独立Tools项目，但不得抽走原Persistence/SelfTests或扩大领域public可见性来方便工具。优先通过标准数据库驱动和显式schema清单实现。新增驱动、许可清单和分层分析器支持同批验证，不禁用分析器。

禁止以全局字符串替换`Sqlite*`类型、运行时正则“翻译所有SQL”、逐参数反射或伪造SqliteException作为最终适配方案。具体类型兼容不等于SQL语义兼容。公共方法保留旧调用形状或加窄适配重载，避免一次打断全部旧夹具；测试专用SQLite连接保持可用。

### 角色目录的已实现边界

`CharacterRepository.Directory`负责账号名册的角色头、名称查重和角色头INSERT，接入原`List`/`NameExists`/`Create`调用点。它只参与调用方传入的连接与事务，不取得另一套owner，不自行COMMIT。SQLite完整列表仍在原只读快照中调用`ReadProgress`；建角仍把任务、学习、疲劳、初装、共享钱包和仓库放在原外层事务中提交。MariaDB目录头不等于完整角色快照，目录schema不能装配全游戏。

`character_directory_only`保留v214角色表42个源列，包括`inventory_items_revision`。账号和姓名使用完整UTF-8二进制值；姓名唯一键只折叠ASCII字母，保留Unicode和尾空格，嵌NUL按SQLite的前缀比较加完整字节长度等值处理。原`(id,account)`唯一性由`id`主键蕴含；MariaDB不支持AUTO_INCREMENT列参与长HASH唯一索引，因此目录不另建该冗余索引。完整游戏的复合外键、子表触发器及共享资产锁仍需后续设计，不能把目录映射当作最终全库schema。

两个provider都用同连接`INSERT RETURNING id`。MariaDB的AUTO_INCREMENT列不能直接用于原ID范围CHECK，目录在AFTER INSERT和BEFORE UPDATE触发器中保持1至65535范围；失败随事务回滚。导入使用源历史sequence与最大ID的较大值恢复下一ID，普通约束冲突可回滚后继续新输入。长唯一键竞争可能返回1062或1213；仓储不吞掉或自动重放这些异常，后续用例层恢复必须先确认事务终态和原操作身份。

定向入口`--selftest-character-directory [私有MariaDB测试JSON]`验证目录真实SQL、外层回滚、名称/槽位争用及一致快照。无配置时同时覆盖原SQLite完整建角/读取、决斗身份创建回滚/冷却和同步的Native帧用例；旧降版schema夹具仍留在原完整入口，定向目录入口不执行它。运行游戏与GM仍须完整仓储和物理schema闭合。

### 任务、技能与账号共享进度

`CharacterRepository.ProgressStorage`提供同连接任务/技能读取和初始写入，接入原完整`ReadProgress`与`Create`。接取GUID由`Create`一次性冻结后传入，helper不生成替代身份、不另开事务或提交；账号任务按角色实际account查询，保留同账号跨角色共享、可空历史来源、每日周期、NULL/零答案与原顺序。其它库存/学习/副本等读取仍按原完整调用链执行，不能将本组件当完整角色进度。

`character_progress_only`是physical revision 2，六表同库为accounts、characters、两张已完成任务表、技能和活动主线任务表。它保留真实账号FK、角色FK及角色/账号复合FK，不依赖关闭外键检查。源隐式rowid映射到独立的`__r95_rowid`；角色ID仍为原id。活动任务的全零GUID按原部分索引豁免，其余接取身份在同角色内唯一；生成的完整二进制键保留NUL后缀与尾空格，源length/GLOB对NUL前缀的约束另行表达。

本profile账号键使用VARBINARY(192)。现有认证规范化接口最多接受64个UTF-16单元，合法UTF-8最大为192字节；原接口值未变，原生账号的更窄规则也未放宽。迁入预检拒绝超过192字节的存量键并保留源，不截断、不跳行；这不是任意SQLite TEXT长度的通用映射。扩大合法账号接口或处理超限存量须新增相应profile及迁移。legacy account_only的完整LONGBLOB键继续支持，账号工厂按明确的revision/scope/phase/映射和实际列/完整唯一键选择，连接失败不回落SQLite。

工具`import-character-progress`在依赖顺序下逐表导入并核全部列、NULL/BLOB/文本、源rowid摘要，保留角色历史序列，再安装ID触发器并标`progress_verified`。MariaDB DDL与数据不构成一笔可回滚大事务，失败目标仍保留隔离。`--selftest-character-progress [私有MariaDB测试JSON]`覆盖共享进度、复合归属、部分索引、初始化晚失败及快照；账号provider命令另验证两个profile与192字节边界。该profile仍不能装配全游戏、GM或完整资产事务。

### SQLite215与领奖记录

业务来源214继续对应physical revision 2和原六表映射，215对应独立physical revision 3并增加`account_strongway2019_event_claims`。两种映射的指纹分别计算，旧profile不原地改号。账号工厂只接受各自来源/revision/范围/阶段的完整匹配；旧LONGBLOB账号布局继续支持。

`ReadStrongwayClaims`与`InsertStrongwayClaim`接入原活动仓储的同连接事务。原统计、活动日程、owner/角色复验、邮件交付与最终COMMIT仍归原用例；写事务先Dispose，再释放SQLite writer准入。领奖表按原DDL不引用账号、领取角色或邮件的外键，删除历史来源不重置资格；周次与累计条件、完整复合唯一键和有符号整数范围保留。MariaDB此处只实现领奖记录组件，完整统计/邮件/奖励路径仍未适配。

`--storage-source-copy <私有JSON>`仅把指定SHA的冻结214文件复制到新目录，再通过实际SQLite215迁移升级副本。原源只读持有，不打开其SQLite连接；活WAL、SHA不符或已有输出目录拒绝。JSON需`Purpose=offline-r95-migration-source-copy`，并给出`Source`、`ExpectedSha256`和`OutputDirectory`。入口不监听、不加载PVF；receipt明确`DataValuesVerified=false`，逐值保全须继续用导出工具比较旧表的行数/列/有类型rowid摘要，不能以升级或表数代替数据验收。

### 角色附属状态

`character_state_only`是独立physical revision 4/来源215，原七表再加副本状态、训练、疲劳/日期/电池、永久属性、副职业/元数据及经验增益九表。保留原INTEGER PRIMARY KEY与rowid的character_id别名，默认、缺失、JSON数组、整数范围及原复合FK/级联关系按逐表定义映射。它仍是部分schema，旧profile不改号。

`CharacterRepository.StateStorage`接回原ReadProgress的上述读取；副本/训练初始化、熟练度旧值更新也只参与调用方连接/事务。副本与疲劳读仍比较记录账号和角色账号，不能因新FK存在就删去原归属检查。熟练度更新保留旧等级/经验条件；工厂固定MySqlConnector的UseAffectedRows=false，以匹配行语义保留SQLite合法无变化更新的1行结果。

疲劳初始化的maximum和业务日期仍由原外层同连接钱包路径决定，纯SQL参与者只接收已确定值。永久属性与副职业等写业务、完整学习/契约/钱包/库存尚未据此兼容；不能把可读附属状态当完整选角或角色资产迁移。

### 学习与契约依赖

`character_learning_only`是独立physical revision 5/215，16表加技能点、绑定、指令、连招、额外SP/TP及账号钱包元数据/达人契约八表。原可空账号唯一键允许多个NULL，钱包不额外建立账号FK；points/bindings复合FK与命令/连招BLOB约束保持。SP/TP的character_id直接保留rowid别名，其余隐式行号由独立行键保全。

`LearningStorage`实现同连接读写，不自行开连接/提交。SQLite保留原ON CONFLICT；Maria只有额外SP/TP的单一主键用显式ON DUPLICATE KEY，未使用INSERT IGNORE。先清指令/连招、再绑定/点数的原替换顺序不变；后半段失败必须回滚选树、赠点和整个旧树。读档按技能槽位恢复完整指令及连招顺序，未初始化/NULL来源保持原义。

27号权益只读取同账号legacy expires_at与premium_contracts文本，使用两端共用的JSON解析：解码转义键、选择第一个同名27键、要求正Int64整数，再与legacy取较大值。missing/SQL NULL不补造权益；JSON null、字符串、实数、非正数与超范围拒绝当前读取。原SQLite JSON函数对溢出数字可返回REAL，列转换可能饱和；共用解析明确拒绝，不把溢出变成最大期限。其它契约键不在此处重新解释。

本profile迁入完整钱包元数据，尚未适配ReadAccountWallet所需货币余额/账号材料及其写账，也不代表完整库存/成长/技能请求均可在Maria运行。原owner、经验/资产提交和上层发布仍归原用例。

#### 完整角色读取与物品存储参与者

`character_read_inventory`为physical revision 7/215，共69张业务表。完整`ReadProgress`、账号共享读取以及物品实例、位置、avatar/creature详情和物品审计参与者使用调用方的ADO连接/事务。SQLite原入口保留，MariaDB查询显式使用NULL安全`<=>`比较可空角色owner，详情使用明确的Maria upsert；不在运行时翻译任意SQL，也不在内部提交事务。

物理映射同时包含邮件托管和公会仓库依赖、原复合归属FK与位置唯一性、18个库存版本触发器。两个账号仓的部分唯一索引映射为生成判别列。跨容器位置检查先锁同一物品行，再锁定读取相斥位置，保留SQLite单writer原先隐含的同UID串行语义；普通冲突回滚后可继续操作，没有自动重试或永久失败位。MariaDB的FK级联不会调用子表触发器，但物品自身触发器仍使原owner版本失效；这些版本用于相等性失效检查，不是跨provider相同的DML计数。

快照证明绑定实际数据库和完整连接选项摘要（包括端口/协议），不保存账号口令；不同数据库或实例不能复用旧物品数组。导入保留全部源列、生成列值、rowid别名与AUTOINCREMENT历史高水位。婚姻文本键上限764个UTF-16单元以适配原历史复合索引的3072字节预算，正式GUID仍为32位；超限存量保留源并拒绝本次导入，不截断或跳行。

`--selftest-character-read <私有JSON>`按明确只读快照加载完整角色，将规范化快照与同一冻结SQLite逐角色比较，并在隔离MariaDB验证物品生成UID、详情、共享仓转移、回滚、版本失效与真实同UID跨容器竞争。它不启动游戏/PVF，也不代表全部玩法写入、GM联合运行或正式切库已完成。

## 钱包与账号材料

`WalletStorage`将完整钱包读取、账户材料读取、钱包CAS/余额/角色货币、材料及两类审计作为同连接事务参与者，接回原提交器。`LoadAccountWallet`使用明确只读快照；字段、owner.Generation、角色账号、expected wallet revision及原JSON验证保留。Maria使用自然唯一键的明确upsert，未使用INSERT IGNORE或重放。零变化不写；只改契约/幸运值等元数据或材料但余额相同，更新CAS后保留余额行，不再全删重插。

`account_wallet_only`为独立physical revision 6/215，新增账户余额、材料余额、材料审计和货币审计共28表。两个audit_id保留源rowid及历史AUTOINCREMENT下界，不只按现存MAX恢复；货币审计created_at使用原TEXT，历史文本逐值不规范化，新写为UTC秒级文本。原有/原无FK、余额范围和完整审计字段保持。

索引优化以实际计划为依据：钱包账户唯一点查，余额/材料按(account,kind/item)前缀过滤和原键顺序读取。隔离用例记录EXPLAIN与余额DML屏障；语句次数、线协议往返、生产负载/尾延迟分别报告。完整库存事务参与者之外的跨账号交易、其它玩法外层提交器及完整Maria地下城/运行装配尚未完成，不能由钱包组件通过推断整服并发收益。

## 建角、保存与完整库存事务

`character_write_inventory`为physical revision 8/215，共91张业务表，补齐建角、普通保存、完整库存提交及其活动资格/战令来源/溢出邮件/共享资产审计依赖。`CreateInTransaction`由原Create入口完成NewCharacter校验后调用；`SaveInTransaction`与`CommitInventoryInTransaction`都参与调用方传入的ADO连接/事务。原默认SQLite入口继续拥有BEGIN/COMMIT和提交后物品证明；参与者不另开writer、不内部提交，也不发布规划中的UID或在线快照。其余玩法仓储及全实例provider装配仍须迁移。

SQLite与Maria使用明确的静态SQL分支。条件upsert在Maria按同事务的条件UPDATE及缺失才INSERT表达，保留无命中为0的资格、来源幂等及CAS语义，不用无变化ON DUPLICATE更新冒充成功；唯一键竞争仍抛本次事务错误，不重放业务。只有皮肤仓/礼遇两处已知单行无条件upsert接受Maria的2行报告值，普通UPDATE/CAS仍须严格命中1行。原SQLite SQL与普通拒绝恢复路径保留。

新表仍逐列保留源rowid和历史序列。Maria无法将LONGTEXT直接用于复合主键时，以独立rowid为物理主键、完整自然键为唯一约束，来源ID不截断、不替换。促销衔接的部分唯一索引利用原CHECK保证非衔接规则carry键全NULL，映射为同一五列的完整唯一约束；冻结规则不可更新/删除，前驱版本和完整快照仍由触发器验证。季键使用512个Unicode码点、促销作用域键128码点的当前索引预算；导入预检超限保留源并拒绝，不是任意无限长SQLite键的通用映射，正式装配前须确认配置也满足此profile。

定向入口 `--selftest-character-write [私有JSON]` 通过公开仓储方法验证真实建角、共享初装保全、完整库存、晚失败回滚、旧角色与共享快照拒绝、保存、修理来源幂等、网吧资格以及专用角色建角。另核对满 62 槽的原子换位、二进制 JSON 读回和累计在线阈值。MariaDB 即时保存仅在本次借出的业务连接上将行锁等待设为零，后续借出由连接重置隔离；锁忙时本次操作不保存位置或推进版本，释放锁后可重试。包分派对 MariaDB 的锁等待超时或死锁记录一次并结束当前包；网络故障导致的未知提交结果不走这条路径。

## 成长、任务与结算回执

`character_growth_quests`为physical revision 9/215，共143表。成长（含祭坛事务分支）、普通结算、任务生命周期/完成/快清和日切的存储参与者接受显式ADO连接/事务；掉落、熟练度、冒险团、公会及活动资格继续沿同一事务传递。原SQLite公开入口仍先校验、再取得写准入，最后提交；显式参与者也复用原校验保护其独立调用边界。它们不内部COMMIT、不提前确认副本内存；物品证明和冻结掉落缓存留在公开入口确认提交后处理。

相同事件/实例/接取/操作身份首先读取原receipt，核对原attempt/epoch、来源、完整报告/规划和奖励，再返回当前持久结果；不以新ID或旧expected重加经验、奖励或资格。条件upsert仍保持0/1语义。任务日切保留同日自动每日规划、回拨零变化与非法日期拒绝，不能用过宽的零变化判断遮蔽原校验。未修改全局writer准入、锁内计算或COMMIT未知结果的业务恢复机制。

新52表逐列保留类型、NULL、JSON/BLOB、rowid和历史序列。新增回执外键使用一致的256码点事件/操作/接取键预算（正常GUID仍32位），超限源保留并拒绝；不是任意无限长SQLite身份键的通用映射。两个部分唯一索引分别以有效模拟战账号、每日公会来源1/2的生成判别列表达；其它历史/非每日来源仍可并存。SQLite名称NOCASE索引复用完整名称键，非唯一长文本访问索引使用前缀、完整值继续比较。碎片/账号材料回执的JSON整数类型以NULL安全比较表达，缺失字段不能因SQL NULL而绕过CHECK。

`--selftest-character-growth <私有JSON>`只读复用PVF中的必要成长/奖励目录，以真实冻结死亡/结算及任务规划验证新提交、精确回放、篡改/错误角色拒绝、晚失败整笔回滚、内存确认边界、手册回滚和日切；不启动游戏监听、不修改资源。特殊玩法/活动未逐条实机验证；其它外层事务及统一provider、GM和无损回退继续迁移。

## 邮件、拍卖与双方交易

`character_transfer_assets`为physical revision 10/215，共146表，加入拍卖挂牌、寄金币额度及金币本金续封来源账本。寄信/领取/状态/删除/过期、本金下调和续封、拍卖上架/购买/取消/到期及双方交易使用传入的同一ADO连接/事务；原默认SQLite入口保留只读零变化、身份校验、固定双方owner顺序和提交后会话发布。

拍卖购买仍先对挂牌做条件更新，再扣买方资产及投递托管；不直接写卖方在线背包或金币。取消/到期也只返托管邮件。双方交易先重验冻结报价、归属、期限和完整快照，再转移原UID并保存两方，任一失败全部回滚。公开交易入口COMMIT异常仍使用原PlayerTradeCommitUnknownException，未增加整业务重试。

MariaDB金币本金外键使用即时约束；实际投递/续封总是先创建邮件再引用已存在ID，强删先终结来源/清active_mail_id，删角原清理顺序也先来源后邮件。本profile不能模拟任意临时悬空ID的SQLite deferred事务；已接入链路按上述实际顺序保留原子性和约束，不能直接删除FK。总额=已领+当前封+待续发+销毁仍由原CHECK约束。

查询保持名称ASCII NOCASE语义、完整分页/计数快照、邮箱20封原序前缀和保存状态；Maria不支持LIMIT直接置于IN子查询时使用派生表，筛选和完整字段不裁剪。账号二进制值在收件人及卖方优惠券读取中正确解码，不能把blob当成缺失账号丢失税率资格。

`--selftest-character-transfer [私有JSON]`覆盖真实跨账号邮件/UID/detail、双方交易晚失败、冻结条目和押金、优惠券税率、购买托管晚失败、取消/到期、本金防重/下调/续封/强删及过期回收。SQLite另复用既有交易、拍卖查询及提交后发布用例。全游戏provider装配、GM和无损回退仍未完成，未由此宣称实机或整服并发收益。

## 优化顺序与锁合同

当前先完成数据库与逻辑适配；以下独立性能改造后置。

### 先测量，再缩短关键段

在同一已核副本、同一工作负载和资源配额下比较SQLite基线与MariaDB候选。分别采集连接池等待、owner等待/持有、写准入等待、BEGIN、SQL次数/往返/扫描行、行锁等待、COMMIT/ROLLBACK、提交后投影与发送延迟，报告p50/p95/p99、最大值和吞吐。保留无关账号的延迟，不能只测被优化账号。

既有1秒`db_slow`阈值是定位入口，不是允许所有请求阻塞1秒的预算，也不是业务超时。正常操作使用聚合度量，慢事件只记录action/query ID、耗时、事务结果、原请求身份的非敏感标签；不记录参数、完整SQL、账号密码或玩家内容。无慢日志不等于无竞争。性能预算按现有并发规范及基线确定，候选必须说明相同负载下尾延迟变化；此阶段不承诺倍数收益。

按以下顺序实施并逐项提交，不把多个机制同时替换后只看总耗时：

1. 删去真实重复初始化/非必要只读写事务；纯查询禁止隐式补行。配置一次装配，连接池有界，借出时会话设置明确、归还时清除未完成事务。不能靠全进程可变provider影响测试或其它库。
2. 将资源解释、不可变规划和可证明与revision无关的计算移到锁外；锁内重新核原owner/generation、角色引用、selection epoch和所有被读资产版本。冲突恢复使用原冻结计划，不自动重抽随机奖励。
3. 审计`ReadProgress/ReadInventory/WriteInventory/WriteWallet/WriteCargo`及奖励、邮件链中的SQL数量。批量读/写保持槽位顺序、完整实例、生成UID映射、唯一约束和整笔原子性；批量工具不能把一笔资产操作拆成多个独立提交。
4. 为实际WHERE/排序/外键路径按EXPLAIN补索引；禁止无证据铺满索引。关注账号共享钱包/仓库、公会仓库、拍卖挂牌、邮件/奖励receipt，而不仅是角色主表。
5. 在MariaDB共享行锁、触发器及幂等边界经过并发验证后，才移除该provider的全局单writer闸门。兼容阶段若暂时串行，必须明确尚未实现并行写优化；SQLite保留其闸门。

### 保留原锁图，不发明统一大锁序

现有代码有单账号、双账号、普通组队、八人及二十人团等不同入口；不能把它们压成“owner→成员锁→数据库”的通用顺序。逐用例记录实际锁图：双账号沿`ExecuteTogether`，固定组沿`ExecuteGroup/ExecuteRaidGroup/ExecuteRaid`及共同排序算法。保留队伍命令门禁→参与连接命令门禁→固定账号owner→实例gate的既有合同，成员/发送锁不反向取得owner；不得从单锁升级为新组。

数据库行锁顺序在固定owner集合内部单独证明。共享公会/拍卖/账号资产可能由不同账号路径访问，不能只靠owner串行化；按实际业务冻结参与行，使用一致表/实体键顺序、条件revision更新及必要`FOR UPDATE`。范围额度和不存在行竞争使用唯一键或稳定父记录锁，不能假设READ COMMITTED下先查后插天然安全。触发器隐含写`characters/account_cargo`的顺序也必须算入锁图。

允许的提交形状：锁外准备不可变输入→取得原用例所需门禁/owner→复验身份/版本→同连接短事务→明确COMMIT→更新原内存快照和receipt→锁外发送。不得只为少持锁而在COMMIT前放开owner，也不得用`Task.Run`、提前ACK或异步“稍后保存”冒充优化。若新增异步数据库API，不能跨await持有现有Monitor/线程重入计数；需另行设计并验证生命周期，首版不顺带重写全部会话并发。

### 隔离级别、重试与提交结果

写事务以READ COMMITTED作为候选，逐路径验证后确定；旧`BeginRead`多语句读必须保留一致快照，可用显式只读REPEATABLE READ事务，不要统一降成READ COMMITTED导致余额/实例/回执来自不同提交。事务隔离设置不能泄漏给下一个池租户。

| 结果 | 处理 | 禁止行为 |
|---|---|---|
| 业务拒绝/版本变化 | 返回原业务拒绝或既有普通取消，释放本次资源，恢复条件后可再试 | 永久锁账号/角色 |
| 明确死锁回滚 | 完整确认本事务回滚后，用同一操作身份/冻结计划在owner外有界退避；再复验身份 | 只重跑失败SQL、重抽随机、重放整段包含已提交操作的Handler |
| 锁等待超时 | MariaDB可能只撤销失败语句；显式回滚整笔并确认终态后才允许重试 | 将1205直接等同于整笔已回滚 |
| 唯一键冲突 | 区分命名冲突与同操作幂等receipt；验证原操作内容后恢复结果 | 任意约束错误都显示“名称已占用”或成功 |
| COMMIT回包丢失/连接中断 | 标记该操作结果不明，通过稳定receipt与精确版本核结果；不能证明时保持此操作待恢复 | 当作忙锁再次扣费/发奖、重连即认定回滚、定时强解锁 |
| 语法/结构/类型不符 | 精确失败并保留证据；修复候选后重试 | `INSERT IGNORE`吞错误、自动降级SQLite |

既有`SqliteBusyRetry`存在包分派及刷新级重试，不能简单把MariaDB 1205/1213加进去沿用：分派可能包含多个已提交子操作。先画出每个重试入口的提交点/发包点，改为能够证明幂等的事务单元；提交后的刷新只重试刷新。MariaDB NOWAIT的实际错误码与版本由真实夹具测定，不能照搬MySQL错误码表。

即时城镇保存还需覆盖数据库锁、池耗尽、网络等待及owner持有预算。`SELECT 1`成功不能证明下一条实际行查询不阻塞。无等待行锁并不消除网络时间；若不能保持原候战合同，应先在锁外准备连接/候选，再短暂复验提交，不能在原owner里睡眠等待。

### 服务实例的单writer边界

本地`Data/server.lock`只保护该文件路径，不能阻止另一目录/主机连同一MariaDB。候选需有绑定数据库身份的实例排他机制，并设计其连接丢失时的停写/重新核认流程。若使用GET_LOCK专用连接，必须承认它与池中业务连接的断开不是原子事件，不能仅靠存活心跳认定旧writer已被隔离。可选择受控部署单实例+独立库用户权限隔离作为初期运行约束，或实现数据库内代次fencing并在每笔写事务复核；后者要测代次竞争，避免造出每笔都串行锁同一行的新瓶颈。实现前将选择、失效窗口、保护对象和代价写入审计。

## 数据语义与schema转换

基线副本实查264张表=263张业务表+SQLite内部`sqlite_sequence`，51个显式索引+247个SQLite自动索引，35个触发器、0视图、15个部分索引。源SQL文本的`CREATE INDEX`行数不能代替最终结构。每个源对象必须在迁移清单有目标对应及验证项；不要求MariaDB拥有相同数量的物理索引或名为sqlite_sequence的空表。

`sqlite_sequence`必须作为264表中的特殊映射项逐条保全：目标AUTO_INCREMENT下界由源历史seq与当前最大ID共同决定，不只取MAX(id)+1；逆向导出亦保留已分配但后来删除的ID高水位。目标自增有间隙是正常行为，不能为补齐间隙回收旧ID。检查0、NULL、负值和`NO_AUTO_VALUE_ON_ZERO`语义，先确认源数据是否合法。

| SQLite特性 | 目标规则与验收 |
|---|---|
| 整数/动态类型 | 使用有符号BIGINT或逐列证明的较窄类型，导入前查实际storage class、min/max、NULL；严格模式拒绝溢出/截断。UInt32、内部64位UID与JSON中的大整数不能先转double |
| 文本/唯一键 | 默认保留原BINARY等值及尾空格区别；仅utf8mb4_bin也要实测PAD SPACE。选择经验证的NO PAD二进制collation或专用二进制键，禁止统一unicode_ci；SQLite NOCASE主要是ASCII折叠，不等于Unicode大小写/重音折叠 |
| VARCHAR长度 | 从约束、业务合法输入及实际副本共同决定，不以当前最大长度限制未来合法值；复合键按utf8mb4字节数核索引长度，不能用截断前缀唯一索引替代完整唯一性 |
| NULL/空串/零长BLOB | 逐列保留，不能互相替代；可空唯一键、复合主键及源SQLite允许NULL的例外要显式核查 |
| 时间/日期 | 保留当前Unix秒、DayNumber、业务日整数、周期边界；不擅改为DATETIME或依赖宿主时区。按北京时间06:00等现有规则测试跨日 |
| JSON | 原文本/字节与数值精度保全；JSON_TYPE大小写、JSON null与SQL NULL、JSON_EXTRACT带引号、缺路径、数组长度、CHECK三值逻辑分别验证 |
| `RETURNING` | 按INSERT/UPDATE/DELETE区分，MariaDB版本能力实测；UPDATE不能假设支持。生成ID同连接取得，条件更新核受影响行/原版本并在同事务回读；多行结果需确定映射 |
| `ON CONFLICT(target)` | ON DUPLICATE KEY可命中任意唯一键，不天然等价。按目标键逐语句设计；DO NOTHING不能一概改INSERT IGNORE，否则会吞截断/其它约束错误；DO UPDATE WHERE的条件与受影响行语义独立验证 |
| `GLOB`/`LIKE`/lower | 大小写、字符范围、Unicode、转义及尾空格逐项对照；LIKE与普通等值并非同一语义 |
| 部分/表达式索引 | 可用生成列+索引等实现，但要核NULL、条件、表达式及所有唯一冲突；对15个源部分索引逐项建对应表 |
| CHECK/STRICT | 保留范围、类型及组合约束；不能删掉typeof/JSON检查后宣称等价。目标DDL元数据与反例插入均验 |
| 触发器 | 35个逐项映射。互斥位置检查在并发事务下可能同时通过，须锁相同物品父记录或等效唯一归属；库存版本触发器须核级联、旧/新owner、UPDATE回读及锁序。历史数据导入不触发版本增量 |
| 外键 | MariaDB即时检查不支持SQLite延迟FK；`auction_gold_deliveries.active_mail_id`需重新排序邮件/引用写入和删改步骤并保持原子性，不能删FK或全局关检查来跑在线业务 |

Schema版本使用明确的源SQLite业务版本与MariaDB物理revision/映射指纹，不能把214条SQLite版本名当MariaDB DDL脚本；未来上游升级两套序列各自保持追加。MariaDB DDL可能隐式提交，迁移失败不能宣称一个Rollback恢复了DDL。

## 迁移、校验与恢复

1. 对一致快照先核SHA、基线标记、v214、integrity_check、foreign_key_check、全部table_xinfo/index_xinfo/FK/触发器。只读连接，不以启动游戏自动迁移源库冒充原始输入。
2. 固化列映射和SQL模式、collation、目标版本。分析FK图的强连通分量，不假设拓扑排序总有解。目标使用新schema/run ID和任务独占清单，检测已有目标不可覆盖。
3. 分阶段创建结构、导入、恢复高水位、安装触发器/索引/约束、验证、标ready。每步记录planned/running/completed/failed及实际对象指纹，操作失败保留现场；默认新run重建，只有可证明事务和清单一致才续跑，不能INSERT IGNORE“补齐”。
4. 若为闭环导入临时关闭本会话FK检查，目标在隔离状态，不允许游戏接入。重新开启不会追溯验证旧行，必须逐外键做NULL语义正确的反连接检查，核复合键/唯一性和约束反例。不可全局放宽生产约束。
5. 按显式列顺序、稳定类型编码核每表数据摘要与逐表行数；对NULL/整数/文本UTF-8/BLOB加类型和长度标记，避免拼接碰撞；大表流式/分块，不能用COUNT或金额总和代替逐值一致。敏感值及摘要仅私有审计；公开报告只给覆盖和结论。
6. 审核账号角色归属、钱包/币种和材料金额、物品完整Core/detail、所有位置唯一性、仓库/邮件托管、公会/婚姻关联、receipt/source/attempt/epoch、冻结奖励及限购。历史已存在问题如实列明，不自动“修数据”。任何过滤、修复或丢弃均需单列依据，默认不允许。
7. 数据导入期间暂不安装会修改数据的触发器，安装后核全部定义与正常新写行为。完成前不写ready；失败恢复不靠旧ready文件。
8. 只有原始副本和目标的逐值核对通过后才启动候选；启动恢复、账本开账、定时任务可能合法写库，单列启动前后差异和对应业务依据，不能把这些差异藏在迁移报告里。重启必须复验不重复退款/发奖。

## 游戏与GM同时兼容

GM以当前已发布的`GM-tool`源码、实际桥DLL、固定证书和配置为输入。先比较两个源码树的`Tools/RemoteGm`，把当前桥必要变化纳入独立候选或建立单独GM候选；不能从游戏旧树直接构建旧GM覆盖已发布桥，也不能整分支合入导致游戏回退。

桥`ResolveTarget`还经`S5A9Sqlite.TryResolveCharacterId/Open`查询ID、account、name；HonorOwnerAdapter/CapacityOwnerAdapter即使写入已走游戏API，目标解析仍依赖SQLite。原后端转发的路由也需要逐项盘点，不能只改这一个SELECT就宣布GM兼容。

首选由游戏端提供窄的只读目标/列表查询API，桥保留已有返回形状与权限。玩家数据库不挂到新桥容器后，全部已支持页面/查询必须仍工作，禁止回退读取切换前的SQLite副本。若确需直接MariaDB只读账户，需明确列权限、快照/超时和目标身份；它不具备写权限，也不能用其查询结果直接授权游戏写操作。写入依旧在游戏owner里复验目标、revision及请求身份。

21页存在不代表所有写操作已实现。原被422拒绝的公会/婚姻/皮肤/PVP及运行文件写路径保持原边界，迁移不顺便开放。PVF/NPK静态资源沿已发布桥的本机读取；TLS、证书口令、固定端口、netns/ReadyPath/ExpectedCommit装配单独核对。接管、重连和结果不明后不得重复管理资产操作。

## 公会共享事务参与者

`guild_shared_transactions`是215/physical11的171表部分候选。公会目录、建会/申请/管理、共享仓库、贡献/出勤/福利、NPC、红包及相关查询使用显式ADO连接/事务；默认公开入口仍由SQLite持有原账号锁和提交边界。参与者的`out bool commit`保留原入口的提交判据：普通拒绝、精确回放和晚期资格变化可能在正常返回时要求回滚，外层不能一律提交；返回值和在线发布仍沿原业务合同。

公会版本更新限定本公会，缺失时建行、既有时递增，最后读取版本。条件upsert按完整业务键和原条件分别UPDATE及缺失INSERT，多语句逐条保留，避免将后续SELECT的WHERE误归入UPDATE。仓库UID/detail、请求指纹、角色版本和共享仓版本同事务；失败后不生成永久拒绝状态，也不重放整个业务。

角色名查找复用完整ASCII NOCASE键；公会搜索只折叠ASCII字节，保留SQLite内建LOWER的Unicode语义。NPC个人制作的部分唯一索引用活跃判别列维持，回执引用使用完整64码点键；超限源拒绝并保留，不能宣称任意无限长SQLite文本都已兼容。其余角色管理、玩法、即时零等待路径、运行provider装配、GM与新进度回退仍须继续贯通，单线程隔离事务验证不代表整服负载或真实COMMIT结果未知恢复。

## 验收分层

### 促销、副职业及活动恢复

促销读取、订单数据准备/恢复、进度CAS、规则冻结和账本查询使用原外层ADO事务，完整UTF-8/JSON及全作用域键保留。首次冻结规则或建立永久后继时，Maria锁已验证schema身份行并重新验证规则图；已经冻结的普通购买不取这把身份锁。目录短门禁及最终修订检查仍包围实际COMMIT，不能在数据参与者返回候选时提前发布成功。同一订单恢复原角色、计数和邮件事实，活动关闭或目录修订不重新扣款发奖。

副职业资格、累计熟练度、配方、机械耐久、教程与双方交易使用调用方连接/事务，保留原资格快照及固定双方owner。费用、原UID材料、产出、熟练度、耐久和角色版本同笔提交；失败可恢复，旧计划不能覆盖新资格或重复收费。会员、回归和成长相关helper沿完整二进制状态解码，不暗开其它存储。

强者之路保留先冻结原instance/attempt/epoch/终局与完整奖励事实、后投递的阶段边界。冻结及投递数据参与者不另开writer；恢复只消费原持久完成记录，不靠新Run或新角色重算奖励。已投递、未获额度及待恢复状态继续按原回执判定，不以超时重复发奖。完整在线恢复调度和全部活动模式仍需在统一provider阶段贯通。

`--selftest-commerce-activity-storage [私有JSON]`定向核促销扣款/主货/赠礼/计数/订单、副职业双角色和资格回滚、会员读取及冻结完成事实的恢复防重；无配置另跑受影响的既有SQLite存储/规则用例。该入口不启动游戏监听，不替代Maria全在线玩法、真实网络COMMIT未知恢复或正式切库。

### 入场、次数、票券与日周活动

单人/组队入场、账号/角色次数及追加券、塔/祭坛、希望/再战/帝国相关SQL通过显式ADO连接和事务参与原业务。尝试号、对象key高水位、角色/账号版本、固定成员、入场材料、疲劳和次数同笔提交。固定组仍由原账号目录按原顺序持有owner；漩涡Run提交能力仍包围实际COMMIT，临时疲劳的`Committed`及安装保持在确认提交之后，参与者不另开writer或发布候选状态。

刷新只清原合同的当前已用次数/世代，保留购买的额外额度及不应删除的进度/回执。日/周签到邮件、附件和领取状态共用原事务；周账本二进制JSON显式解码。首次创建周签到全服singleton时，Maria锁已验证schema身份行并以当前读取复验唯一赛季；普通读取/领奖不取此锁。帝国每日路线仅在唯一day冲突时保留既有路线，不覆盖冻结内容或吞其它约束错误。

`--selftest-entry-activity-storage [私有JSON]`验证入场费用/次数/尝试号/疲劳、组员晚失败回滚、追加券/刷新、签到邮件与防重；无配置另运行受影响SQLite规则/存储用例。参与者通过不代表全部希望/再战/帝国/塔玩法或Maria运行provider完成，原房间疲劳等运行态包装和全部实际调用链还需在统一装配时验证。

### 社交、决斗和拍卖目录

社交分组、角色关系、账号申请/好友、备注、观察者及最近在线记录提供同连接ADO参与入口。角色名查询和黑名单备注沿完整ASCII NOCASE键；冒险团名和总力队名保持原区分大小写语义。Maria对账号好友申请与接受按账号Ordinal顺序逐行锁定本次双方账号，再复验名称归属及容量，保持原SQLite单writer对双向关系和100上限的串行保证；不获取另一账号的内存owner，也不为纯查询或其它账号加全局事务。最近在线时间只推进较大值。

决斗整局、个人/总力来源与评分、任务奖励、编队/改名、私人角色转换和训练技能接收原外层事务；旧match/账号/角色/队伍/revision及冻结来源校验保留。总力三角色经验、队伍分及来源回执原子提交，更名券与队名同笔更新；重复结果只能回放原事实，不重新发奖。任务状态查询使用只读快照，参与者不另取reader/writer或内部提交。

`AuctionListingRepository`可显式接收`AccountDatabase`，原路径构造继续SQLite；搜索计数与分页共享只读快照，保留NULL机器人卖家、完整条目BLOB、中文卖家名及原在售/过期口径。`--selftest-social-pvp-storage [私有JSON]`定向覆盖社交、决斗与目录的真实SQL和失败恢复；无配置另运行受影响的既有SQLite规则/Session用例。Maria段只核已捕获actor的离线事务参与者，完整在线Session/epoch及运行provider装配仍须后续贯通。

### 客户端设置、活动配置与冒险团

`ClientSettingsRepository`与`ServerEventRepository`可显式接收`AccountDatabase`；原路径构造继续使用SQLite。Maria使用完整账号二进制键及原BLOB，不另开SQLite。设置保留查询/零变化不取writer、角色归属、整批宏容量与晚失败回滚；活动保留默认值、旧版本拒绝和同事务CAS。

冒险团读取、登录初始化、周配置、名称、代表、商店、胶囊和远征提供同连接ADO事务参与者，提交由调用方依`out bool commit`决定。Maria改名沿完整ASCII NOCASE键查重，并仅在实际名称变化时锁定已验证schema的元数据身份行，保持原SQLite单writer对跨账号名称占用的串行保证；其它冒险团更新不取该锁。名称冲突只拒绝本次操作，事务结束释放锁，账号可重新命名。

`OpenAdventureLedger` 的公开入口使用所选后端。开启值、角色里程及唯一开启标记一起提交；该全账号处理在接受连接之前执行。`SetAdventure` 管理更新也使用同连接事务，按基础账号状态快照复验，一次只改等级或名称。实际改名复用上述名称串行保证，等级调整保留余额和排除经验账本。完整运行入口和 GM 桥接仍须独立贯通。

战令规则冻结、账号季初始化、读取、任务XP领取、商城访问、受身蹲伏、祭坛独立死亡、普通/豪华资格购买及奖励提供显式ADO参与入口。已有事务沿原调用链传递，普通拒绝/来源回放保留原提交判据；奖励、消费XP、资格、订单和领取位共用一笔事务。规则冻结成功提交后才由调用方安装内存策略，不能在未确认COMMIT时发布赛季；同季冻结规则、期段、真实来源和旧版本拒绝保持原合同。

`--selftest-peripheral-storage [私有MariaDB测试JSON]` 覆盖外围后端、二进制设置、CAS、归属、回滚和 MariaDB 跨账号同名竞争。`--selftest-account-progression <私有JSON>` 使用显式 PVF 路径与可选隔离 MariaDB 连接，验证战令、冒险团的成功、晚失败回滚及重复拒绝。专用实验库还通过公开入口真实提交开启账本，数据库冷重开后核对完整摘要，确认重复开启不会补发或修改版本。两个入口均不启动游戏监听，也不替代完整运行或真实提交结果未知的恢复验证。

### 角色管理与复制

改名、更名卡资格及曾用名、删角和复制使用调用方传入的ADO事务，保留原owner、角色/账号/槽位/revision和资产前置条件。Maria名称查询复用完整ASCII NOCASE键，拍卖冗余名与历史仍同笔更新；重名/资格不足不消耗待改名资格。

复制在Maria通过同事务内托管投影重建实际私有行，不创建持久SQL函数；SQLite继续使用原连接UDF。私有物品分配全新UID，GUID字典在整次复制中共享，训练/阶段JSON与物品/接取引用同步重映射；账号共享容器/钱包和社会身份不被复制。实际information_schema与显式表/字段清单逐项核对，仅忽略已审物理rowid/生成辅助列，未知角色表、字段或删角外键依赖拒绝本次事务。

删角保留远征、活动婚约和未结婚礼礼金占用，清理个人资产但保留账号事实及历史聚合。Maria读取婚礼历史JSON时保留原布尔/数值判定，普通占用解除后可恢复操作；所有结清和删除仍在同一个事务，不恢复旧备份来处理失败。

`game_schema_snapshot`使用215/physical12完整264业务表清单，并逐表恢复原rowid与历史序列。SQLite三处可空文本主键在Maria用独立物理rowid及可空唯一键保持多条NULL语义；原在途部分唯一性以生成判别列实现。旧profile及其版本不变。完整结构仍未自动接入所有玩法和Runtime，不能由全表导入推断可切服。

特殊玩法参与者保留实际外层连接、事务及原提交判据；公会通关的标量上限/单调锚点和同实例去重、卷轴完整物品/净化回执、战役绑定CAS与过期支付补偿、账号配额归档在原事务内进行。Maria显式区分标量LEAST/GREATEST与聚合MAX，并把奖励回执的JSON整数比例投影为整数类型，后续成员沿首次冻结比例选择奖励。原领奖、历史与已发资产不因刷新资格被删除，SQL/未知COMMIT不自动重放整业务。

| 检查层 | 必须覆盖 | 不能替代 |
|---|---|---|
| 源码 | 本机构建、分层检查、受影响SQLite夹具、MariaDB真驱动语义 | 不能替代264表迁移或运行 |
| 数据 | 264源表各有处理结论、逐值/行数/关系/高水位/约束，重复run与中断恢复 | 空库建好不是迁移完成 |
| 事务并发 | 晚失败整笔回滚、同/不同账号、公会/拍卖/物品归属竞争、锁顺序、池耗尽、deadlock/timeout | 单线程fixture不证明多账号容量 |
| 生命周期 | owner接管、换角、取消、旧epoch、重启、COMMIT应答丢失与结果恢复 | 超时不是已回滚证据 |
| 玩法 | 登录注册、选角、成长/掉落/拾取、费用+奖励、钱包/仓库、邮件领取、交易、商城限购、团本原子奖励、存档重开 | 合成TCP不等于真人玩法验收 |
| GM | r11所有已支持只读页面/目标解析、已支持owner写路由、认证/TLS、新数据可见 | 不将未支持SQL writer伪装成功 |
| 性能 | 同负载前后owner/事务持有及尾延迟、无关账号、SQL往返/扫描/资源预算 | 不能以平均值/引擎名声称优化成功 |

按实际共享调用链选择测试，不默认无差别全量；保留相关一级链路的全部成功/拒绝/回滚/恢复覆盖。旧证据只按精确源码、产物、provider、输入和覆盖复用，SQLite通过不能写成MariaDB通过。测试运行期间不重建其程序集。正式切换和回退见[切换与回退](MariaDB切换与回退.md)。
