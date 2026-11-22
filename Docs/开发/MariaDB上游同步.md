定级：一级（上游schema、事务、owner/epoch及存储回执的持续集成）。

# MariaDB方案的上游逻辑迁入

MariaDB任务分支为`server-MariaDB`。SQLite主开发分支为`server-master-sqlite`；读取远端实际ref后固定每次同步输入，保留各自提交历史。

本页约束[MariaDB迁移设计](MariaDB迁移设计.md)的持续维护。当前已有完整215静态映射及多批事务参与者，尚无完整MariaDB游戏运行候选。保留上游Git历史、SQLite迁移编号和领域/协议语义；MariaDB改动集中于Persistence装配、显式方言、物理schema及工具，减少后续上游合并冲突。

用户主开发分支为`server-master-sqlite`；MariaDB专项沿独立分支开发，按下述方法同步具体提交，专项适配不自动回写主开发分支或触发部署。

## 三份身份与一个同步清单

每次同步记录上次已集成上游提交、此次目标上游提交、当前功能分支提交/merge-base；另记游戏构建和GM各自输入。工作树未提交内容先归属、冻结，不能reset或用同名分支假定已同步。仅fetch不自动merge、升级运行库或替换资源。

在独立同步工作树审查上游区间（下面是命令形状，占位符须换为实际已核ref）：

```text
git merge-base <current-feature> <upstream-target>
git log --oneline <last-integrated-upstream>..<upstream-target>
git diff --name-status <last-integrated-upstream>..<upstream-target>
git diff <last-integrated-upstream>..<upstream-target> -- Server/DfoServer/Persistence Server/DfoServer/Sqlite
```

对依赖堆栈用merge-base与提交图核对，不凭文件日期挑最新。默认正常merge保留祖先；若只迁入一部分逻辑，使用可追踪的`cherry-pick -x`或手工等价改写并在清单记原提交、依赖、目标提交与未迁入项。此时不能把目标标成“已包含全部上游”。避免先手工搬同一逻辑再不加识别地merge造成重复。

## 按影响迁移

| 上游变化 | MariaDB侧动作 |
|---|---|
| 纯业务规则/展示 | 保持原领域接口，按实际路径测试；确认无新增持久化副作用后不制造schema revision |
| Repository新增SQL/调用 | 做参数、读取类型、方言和事务上下文双provider审查，更新真实查询清单；禁止漏接新SQL后回落SQLite |
| 表/列/默认值/索引/CHECK/触发器 | 保留SQLite已发布步骤原样；新增独立MariaDB物理revision，记录与上游业务版本的映射、导入/升级/逆向导出影响；MariaDB DDL失败点逐阶段验证 |
| owner/epoch、锁、receipt、发包时机 | 重画本次实际链路锁图/提交点，覆盖接管、回滚、未知结果和普通拒绝恢复；不能只做SQL语法测试 |
| GM或运行配置 | 从当前已装GM独立基线迁入；核目标解析、权限、TLS/证书/口令、实例绑定。资源目录和玩家存储分离 |
| 上游修复只适用于SQLite | 保留修复的业务不变量，MariaDB按实际引擎特性实现；写明不适用部分及证明，不能机械丢弃 |

预提交扫描包括：具体Sqlite/MySql驱动类型、SQLitePCL、硬编码game.db、PRAGMA/sqlite_schema/sequence、RETURNING/ON CONFLICT/INSERT OR、JSON/LIKE/GLOB/COLLATE、CREATE TRIGGER、DEFERRABLE、BeginTransaction、事务内额外连接、busy重试和提交后发布。文本搜索是候选列表，需审SQL字符串与调用链，命中数不是语句数。未来可加静态检查限制新增provider泄漏，但不能靠白名单跳过语义审查。

## 版本与合并规则

- SQLite业务版本、MariaDB物理revision及迁移映射版本分别保存；相同上游业务版本也可能有MariaDB补丁revision。不能改旧版本号或只改ledger令程序放行。
- 元数据包含支持范围/预期结构指纹；配置兼容由具体候选验证。已经迁到MariaDB的服更新后必须核逆向导出是否仍可行，避免之前回退承诺过期。
- 上游连续迁移照顾SQLite用户；MariaDB升级不可执行SQLite shadow-table脚本。新数据转换先在已有MariaDB副本上升级和故障恢复，再做全新导入对照，不能只验空库。
- 冲突按职责解决：规则归Game，事务/SQL归Persistence，物理映射归provider；禁止整文件选ours/theirs覆盖另一侧已有修复。
- 每次只提交已验证的同步批次。功能分支正常推用户Gitee并回读SHA，不强推master/main、不自动合并MR；私有审计不随源码发布。

## 每次同步的最小回报

清单需有：上游起止SHA、功能分支父/结果SHA、实际迁入/暂缓提交、受影响接口/schema/锁/GM、MariaDB revision及映射指纹、SQLite与MariaDB各自验证、逆向导出能力变化、尚未真人验证项。只改逻辑且持久化未变时按准确身份复用旧数据迁移证据，不重跑全库冒充新证据；触及共享事务或编码语义时按实际影响重新验证。

完成标准是“新逻辑在两个provider所声明的范围内语义成立且可追溯”，不是Git无冲突或编译成功。生产部署另走[切换与回退](MariaDB切换与回退.md)，上游拉取本身不触发切服。

`server-MariaDB` 的目标运行后端是 MariaDB。SQLite 专有表达式只允许用于明确的 SQLite 来源、迁移、对照夹具或显式 SQLite 分支。同步时先检查 MariaDB 实际执行的 SQL，包括分支的后半段、JSON 路径和读取类型；共享表达式优先用两个后端语义一致的写法。合并后的基本烟测在隔离 MariaDB 上走正式 TCP 登录、名册、进城、购买、结算、领奖和重登；另按实际受影响的 SQL 验证复杂玩法。
