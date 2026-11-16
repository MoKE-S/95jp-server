定级：二级（来源与许可说明）。

# 来源

本目录是独立重建的95客户端登录器源码：Contracts、Runtime.Core、Runtime.Windows、Launcher.Engine、Launcher.Host 与 WPF 界面均沿此前95重建工程续接，不链接或编译本仓库的服务端代码。

90 PurpleMagic（参考提交 `89ea59c880153033c02c2060789193a7c2f27fa9`，GPL-3.0-only）提供 NDJSON 请求关联、记录形状和职责分层的参考；这些部分独立改写，未复制90的认证算法、启动参数、延迟注入、插件或游戏资源。布局和配色按用户截图参考；用户另明确要求复用原图标，因此从launcher/Flutter/brand/witch.png及windows/runner/resources/app_icon.ico复制到Assets，保留原图，不将其声明为新创作。参考截图不包含在程序中。

95服务端（参考提交 `5632eb726a40c77870e9a759b1ba7cd70d824732`，AGPL-3.0-only）提供账号格式与五段原生命令参数等协议事实。AccountRules95 是规则的独立重述；没有将服务端实现文件复制进本目录。

独立登录器沿原重建工程附带 GPL-3.0 正文；服务端继续遵循仓库根目录的许可。二者的源码目录、构建及部署独立，此声明不改变服务端许可。使用Windows/.NET/WPF系统API。普通构建为框架依赖包；Build-Single提供Windows x64自包含内核和Windows自带.NET Framework外壳，实际.NET/WPF运行时版本从runtimeconfig读取，其LICENSE及第三方声明随单EXE内包附带。

PluginDefaults 是既有95环境的小型配置模板，保留其来源，不声称它们是已经证明的出厂默认。使用者已有个人 INI 优先于这些模板。原生游戏 EXE/DLL、PVF/NPK、账号数据、私有部署指纹和凭据均不包含在本源码交付中。
