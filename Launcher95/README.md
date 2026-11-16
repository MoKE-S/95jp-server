定级：一级（登录编排、会话归属和受管资源）；纯视觉为二级。

# 魔界大战95登录器

独立Windows WPF登录器，使用.NET 10。左侧显示品牌与可编辑公告，右侧提供登录、注册、玩家修改密码和客户端目录；插件设置管理现有八插件。点击“登录并进入游戏”后自动检查客户端、探测服务并核验凭据，再通过私有Host启动游戏。

这是用户仓库中的独立客户端工程目录，不参与服务端解决方案或数据库版本管理。没有游戏客户端、原生插件、资源包、生产配置或玩家数据；需要使用者自行提供匹配并有权使用的客户端闭包。

## 构建

在 Windows 上安装 .NET 10 SDK，从本目录运行：

```powershell
./Build.ps1
```

产物位于 `out/player`。示例配置保留 `.example.json` 后缀；运维人员根据实际工作区标记、配套文件指纹和远端服务合同生成 `launcher-settings.json` 与 `workspace-policy.json` 后才能使用。示例中的占位符不是可运行配置，不通过填入猜测地址、沿用其它客户端指纹或删除会话记录来绕过检查。

## 行为

- 每次点击冻结目录、连接及插件快照，同时只允许一次尝试。准备、探测拒绝后恢复普通空闲状态，可以修正后再试；不增加永久失败位。
- 配置变化或检查中关闭使本次尝试失效。读取原请求回包后才取消，旧结果不能继续启动。启动请求一旦发出，等待原 Host 结果，期间不切换配置或强制回收进程。
- Engine、Host 和 Runtime 保留原受管文件租约、工作区身份、claim、Job 和原生初始化流程；界面不直接启动游戏 EXE。
- 创建游戏进程前，Engine通过客户端网页端口的 `POST /client/account/verify` 校验已有账号密码。仅接受200和 `{"ok":true,"code":"verified"}`；错密码提示后可重输，缺接口/超时/异常回执不拉起游戏。预核验不建号、不认领在线会话；游戏连接后仍执行原LOGIN最终认证。
- 准备会核对并保存所选插件；现有个人 INI 优先保留，停用配置会收存并可恢复。保存成功表示“已配置”，游戏内效果另行确认。
- 注册使用本服公开注册接口，成功结果留在注册区，并清除登录框中的旧密码。
- “记住账号”仅将账号保存到用户数据目录的 `launcher-user.json`，取消勾选会删除该偏好。密码不写配置或诊断。个人文件禁止提交。
- 玩家修改密码使用原密码和新密码向公开客户端接口提交；服务端在离线owner内按原凭据revision提交，新密码成功后旧密码失效。在线拒绝不顶号，错原密码/繁忙/版本变化可修正后重试；接口结果未确认时不宣布成功。
- 窗口按可用工作区收缩，登录和插件内容可滚动；关闭时保持已有游戏归属，用户先退出游戏再关闭登录器。
- 后台状态轮询保持编辑框可用，不通过反复禁用/启用控件打断输入；真实登录、注册和保存操作仍沿原忙态锁定。

## 定点验证

```powershell
dotnet run --project tests/LoginFlow -c Release -- ./out/login-fixture
```

请为每次验证指定新的空目录。测试使用真实 Engine/HostLoop、任务内文件、回环 TCP/HTTP 和 WPF 事件，仅进程边界替换成受控替身，不执行游戏。覆盖单击顺序、回车/双击、准备/服务拒绝与恢复、在途配置变化/关闭、旧回包和已运行/未知 owner。

离屏截图和受控替身不能替代真实账号、桌面焦点、游戏进城、全部插件或长期运行验收。

状态轮询期间输入连续性的定点用例：

```powershell
./tests/PollingFocus/Run.ps1
```

此用例使用真实 WPF/私有 Host，覆盖五个输入框、实际 DispatcherTimer、查询失败及前台操作。验证轮询期间没有导致失焦的禁用/启用切换，且保留输入和文本选择；不控制桌面或执行游戏。

启动前核验依赖服务端配套 `/client/account/verify`，玩家改密依赖 `/client/account/change-password`；均沿注册相同的 `X-95-Account-Request: 1` 与Host/Origin边界。核验正文为account/digest，改密为account/currentDigest/newDigest。摘要与原生凭据等价，沿现有网络合同传输，不写日志或配置。新版登录器必须在配套服务上线后使用；服务未配套时会明确提示，不自动跳过认证。

## 单EXE发行与缓存

生成玩家分发用单EXE：

```powershell
./Build-Single.ps1 -OutputDirectory ./out/single
```

分发 `魔界大战95登录器.exe` 一个文件即可，包含Windows x64登录器/私有Host/.NET运行时。游戏客户端另行提供。外壳使用Windows自带.NET Framework；不要求另装.NET 10。

分发包不内嵌开发机的客户端绝对路径或固定旧指纹。启动优先找单EXE所在的完整客户端；其次找相对的“魔界大战95客户端/client/客户端”子目录或兄弟目录，再读玩家保存的选择。找不到时可点“更改”选择完整客户端。只检查这些有限位置，不全盘扫描。

选定后读取客户端自己的launcher-settings.json、workspace-policy.json及.95-rebuild-workspace.json。支持L95-09的显式colocatedClient/schema2可移动合同；缓存里的Host通过所选客户端根绑定“.”，不把它解释成缓存目录。原绝对目标、workspaceId、alias、文件指纹/Read租约和owner检查保留，不现场生成一套策略来信任未知DLL。玩家更改选择前先等当前操作完成，原Host确认空闲退出后才换目标。选择按相对位置保存到个人user目录，游戏文件和策略不改写。

程序包首次使用展开到 `%LOCALAPPDATA%/MoJie95/Launcher/cache/<包身份>`；同一程序包反复打开或移动EXE都复用该目录，不再展开。正常只保留当前及最近一个旧版本，使用中的版本由租约及实际进程身份保护，退出后下次清理。未完成的本程序解包目录可回收；不清理其它程序目录。

客户端定位定点用例为 `tests/ClientBinding/Run.ps1`；可选参数ReadOnlyClientDirectory只读核八插件，不prepare/launch/stop真实游戏。原schema1/schema2身份合同用例为 `dotnet run --project tests/Colocated -c Release`。

账号偏好和公告保存在独立的 `%LOCALAPPDATA%/MoJie95/Launcher/user`，不随版本缓存清理。记住账号仅保存账号，不保存密码；公告 `launcher-news.json` 提供综合/更新/指南和可选date，正文为纯文本，修改后可在公告中心重新读取。所有个人文件/实际部署文件禁止提交。

## 来源与许可

独立程序附带 [GPL-3.0 正文](LICENSE)。具体来源及与服务端的独立关系见 [SOURCE-NOTICE.md](SOURCE-NOTICE.md)。
