# 独立远程GM候选

复用原95启动器的MoJieShellView/MoJieShell 21页管理面，通过独立WPF宿主、SSH私有通道和HTTP桥连接游戏服务。不会调用原App入口或托管原一体端游戏服务。

这是开发候选：部分原功能存在直接SQLite写入，当前桥明确拒绝尚未迁移的写接口，并将原Lite存储连接改为只读。荣誉等级与六项容量已接入游戏owner，账号注册已接认证服务，增幅基础值与三槽沿游戏现有业务；公会、婚姻、皮肤、账号改密/启停与PVP等其余接口需逐项闭合，不能称整套GM已上线。本地安装/重启与运行文件编辑不伪装成远端成功。

## 依赖与构建

源码不携带原启动器、游戏DLL/PVF/NPK、数据库或私有连接配置。需自行提供有使用权且与候选匹配的8个原程序集到`vendor/`：95JP-Launcher、Launcher.Core、GmTool95Lite、CommunityToolkit.Mvvm、Microsoft.Data.Sqlite以及SQLitePCLRaw batteries/core/provider。原组件的许可归其作者，本项目不将其声明为自有源码，也不在此分发。

`Patch`仅对固定原件生成独立Lite候选，增加显式增幅基础值并将SQL连接设为只读，不覆盖原件。其依赖dnlib 4.5.0，许可见[第三方声明](../../THIRD-PARTY-NOTICES.md)。生成补丁到`vendor-patched/GmTool95Lite.dll`，回执输出到仓库外：

```powershell
dotnet run --project Tools/RemoteGm/Patch -c Release -- Tools/RemoteGm/vendor/GmTool95Lite.dll Tools/RemoteGm/vendor-patched/GmTool95Lite.dll <外部回执路径>
```

上例两个vendor路径按运行目录调整。Windows桥还需匹配SQLite原生库`native/e_sqlite3.dll`，Linux为`native/libe_sqlite3.so`；可复用服务端相同平台的已解析运行依赖，不能只拷托管SQLite DLL后冒称可用。依赖目录可通过`RemoteGmVendorRoot`、`RemoteGmPatchedVendorRoot`、`RemoteGmNativeRoot`构建参数指定，不包含在Git中。

```powershell
dotnet build Tools/RemoteGm/Desktop -c Release
dotnet build Tools/RemoteGm/Bridge -c Release
dotnet run --project Tools/RemoteGm/ContractTests -c Release
```

WPF只在Windows运行；桥在Linux的能力需对应最新产物隔离验证。旧探针包不能替代新源码发布包。Python隧道需要Paramiko。

## 连接与写入合同

游戏GM内部接口仅loopback，桥与游戏共享网络命名空间；桥仅绑定宿主回环映射，经SSH访问。独立随机访问key、nonce/HMAC、桥实例与游戏ready身份共同绑定会话，不放宽游戏管理来源检查、不伪造Forwarded。没有远端桥时连接失败可以重新连接，不能假报已连。

连接profile在仓库外，包含AccessKey、SshCredentialFile、SshHostKeySha256、PythonPath、TunnelScript。SSH认证文件只由隧道读取；密码不进argv、普通日志或玩家登录器包。桥配置的DataDir、GameReadyPath与ExpectedCommit必须对应实际同一游戏实例。

写入结果未知时不自动重发，先只读刷新；旧handler取消后不能发送新请求，换实例需重新连接。自有隧道退出前不启动第二条，不杀其它Python进程。连接不自动应用网吧特权。

荣誉接口沿原`GET/POST /api/v3/honor`参数/字典，桥仅通过只读连接解析账号、角色名和ID，再交游戏`/api/proficiency`复核与提交。缺少完整副本附属状态时明确拒绝，不为设置等级补造attempt/object key；应按存档恢复流程另行核对。正在游戏的目标先回选角，同值不递增revision。

六项容量沿原`GET/POST /api/v3/character/limits`参数/字典，转游戏`/api/capacity`；个人项要求目标回选角，账号金库要求整个账号回选角，保护其他角色的共享仓库快照。同值不提交，使用游戏已有库存事务与审计，不在桥新增SQLite写入。

账号注册沿原`POST /api/v3/accounts/register`表单，按原密码UTF8 MD5格式转游戏`/api/accounts/register`；随机盐和PBKDF2、唯一键冲突由现有认证服务处理，桥不写账号表。同名不改原凭据，密码/摘要不进入普通日志。账号改密和启停尚未接入：需要保留原UI的expected revision和离线前提，不能直接调用无版本参数的便捷setter冒充同等合同。玩家自行改密接口仍属另外范围。

服务端正常回退和管理桥回退均须按实际实例与数据新进度处理；本源码不包含自动生产安装入口。

## 本机隔离试用

桌面支持`--local-test <仓库外私有配置.json>`，配置为TestOnly=true、Host=127.0.0.1、ListenPort及AccessKey。此模式不启动SSH，自动连接本机桥，标题和顶部永久标明隔离试用；仍走原key/会话/实例校验，不绕过认证。启动者必须先建立独立数据库目录和本机候选进程；TestOnly只是显式选择与界面标识，不能把它当数据库隔离的安全证明。

试用启动器负责其确切子进程和唯一writer，关闭桌面后正常停止该副本游戏进程再回收桥。正式玩家数据不得作为试用写入目录；试用数据不回写现服。普通模式的SSH/凭据文件配置仍保留，测试配置不会覆盖其profile-location。
