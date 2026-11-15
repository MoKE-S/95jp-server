# 独立远程GM候选

复用原95启动器的MoJieShellView/MoJieShell 21页管理面，通过独立WPF宿主和管理桥连接游戏服务。默认输入地址、端口与管理口令，经HTTPS直连，无需Python或SSH隧道；不调用原App入口或托管原一体端游戏服务。

部分原功能存在直接SQLite写入，当前桥明确拒绝尚未迁移的写接口，并将原Lite存储连接改为只读。荣誉等级与六项容量已接游戏owner，账号注册/改密/启停接认证服务，增幅基础值与三槽沿游戏业务；点券、黑钻、按账号无限疲劳及全局网吧特权复用游戏用例。公会、婚姻、皮肤、PVP及运行文件接口仍有迁移边界，21页存在不代表所有写功能完成。本地安装/重启不伪装成远端成功。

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

桌面“本机资源”选择同时包含Script.pvf及ImagePacks2的客户端根目录；默认尝试程序旁的“魔界大战95客户端”。local-resources.json保存相对路径，变更后重新连接应用。支援兵、物品图标、宠物及角色外观/动作帧在本机读取PVF/NPK；角色只经认证桥获取穿戴与克隆来源元数据，不传PNG、不上传资源。资源渲染串行，图片缓存最多128项/32MiB，按连接持有资源；角色图片缓存还绑定本次穿戴快照，取消后不发布旧图。未接入的目录查询仍沿远端接口，管理写入全部走原认证桥。本机资源版本用于展示，服务端保持独立合法性校验。更换PVF/NPK后重新连接以释放旧资源并重新读取。

游戏GM内部接口不对公网发布，桥与游戏共享网络命名空间，经127.0.0.1访问游戏管理接口。公开的仅是认证后的HTTPS桥；DirectTls模式缺证书拒绝启动，不回退成明文HTTP。管理口令、nonce/HMAC、桥实例和游戏ready身份共同绑定会话，不放宽游戏管理来源、不伪造Forwarded。没有远端桥或实例变化时可以重新连接，不能假报已连。

桌面同目录的direct-connection.json只含Host、Port、CertificateSha256，不含管理口令。客户端只在本连接接受固定指纹且有效期内的证书，不放宽全局TLS；指纹不匹配在发送认证材料前拒绝。口令由用户在PasswordBox输入，不写入连接文件、URL或普通日志。桥的AccessKey、CertificatePath和CertificatePassword在仓库外私有配置中，DataDir、GameReadyPath与ExpectedCommit须对应同一真实实例。证书续期需更新客户端身份配置。

显式--legacy-ssh保留旧维护模式，使用仓库外BridgeProfile和原自有隧道生命周期；它不再是正常连接的前提。--local-test继续限定本机独立副本，不受旧profile-location影响。公网部署者自行配置NAT，只映射HTTPS桥，不映射游戏内部GM端口。

写入结果未知时不自动重发，先只读刷新；旧handler取消后不能发送新请求，换实例需重新连接。兼容SSH模式在自有隧道退出前不启动第二条，不杀其它进程。连接不自动应用网吧特权；网吧为显式全局设置，不能替代或暗开黑钻。

荣誉接口沿原`GET/POST /api/v3/honor`参数/字典，桥仅通过只读连接解析账号、角色名和ID，再交游戏`/api/proficiency`复核与提交。缺少完整副本附属状态时明确拒绝，不为设置等级补造attempt/object key；应按存档恢复流程另行核对。正在游戏的目标先回选角，同值不递增revision。

六项容量沿原`GET/POST /api/v3/character/limits`参数/字典，转游戏`/api/capacity`；个人项要求目标回选角，账号金库要求整个账号回选角，保护其他角色的共享仓库快照。同值不提交，使用游戏已有库存事务与审计，不在桥新增SQLite写入。

账号注册沿原`POST /api/v3/accounts/register`表单，按原密码UTF8 MD5格式转游戏`/api/accounts/register`；随机盐/PBKDF2和唯一键冲突由认证服务处理。同名不改原凭据，密码/摘要不进入日志。账号改密/启停沿原AccountWrite的expected revision与离线前提，转游戏`/api/accounts/password`或`/api/accounts/status`；派生在owner锁与writer外，事务CAS后才回复提交状态。在线/旧版本/SQL失败只拒绝本次，不踢玩家或永久禁用管理操作；已有已签发身份不自动失效的登录语义保留。玩家自行改密接口仍属另外范围。

GM新读写优先经游戏查询/应用接口及明确的存储合同；桥不新增SQL writer。原组件仍有只读SQLite消费者，未来MariaDB迁移还须逐项替换这些查询，不能只换主服务数据库便声称GM兼容。静态PVF/NPK目录与玩家存储边界分开。

服务端正常回退和管理桥回退均须按实际实例与数据新进度处理；本源码不包含自动生产安装入口。

## 本机隔离试用

桌面支持`--local-test <仓库外私有配置.json>`，配置为TestOnly=true、Host=127.0.0.1、ListenPort及AccessKey。此模式不启动SSH，自动连接本机桥，标题和顶部永久标明隔离试用；仍走原key/会话/实例校验，不绕过认证。启动者必须先建立独立数据库目录和本机候选进程；TestOnly只是显式选择与界面标识，不能把它当数据库隔离的安全证明。

试用启动器负责其确切子进程和唯一writer，关闭桌面后正常停止该副本游戏进程再回收桥。正式玩家数据不得作为试用写入目录；试用数据不回写现服。普通模式的SSH/凭据文件配置仍保留，测试配置不会覆盖其profile-location。
