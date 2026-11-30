# 组队过房、加载与 Native 转发对照

95 服务端以 `3b61b76b` 为对照版本。它与跑回归时的 `59bf4da7` 源码树相同。70 版参考 rednf 的 `695a66627`，即台服 1031 服务端的重建源码。

## 已确认的差异

- **过房席位。** 70 版从队伍名册取得请求者席位，在独立移动副本中只更新该席位的位置，并在地图通知末尾写实际移动者席位。95 当前仍推进全队，同房加载释放后按实际队友席位发送 `Current/Cached` 通知。95 的客户端读端和定向回归支持这种实体补发。 [组队过房实现](../Server/DfoServer/Network/Handlers/DungeonHandler.Party.cs#L417) · [魔界大战回归](../Server/DfoServer/SelfTests/Tcp/EvildomWarTcpTests.cs#L378)
- **加载等待。** 70 版普通副本和首次进图等所有有效成员，独立移动副本的后续过房至少一人完成加载即可通过检查。70 版还有 90 秒组队加载计时，超时路径处理未加载成员并重新检查剩余成员。95 当前普通组队的 `ReleaseLoading` 等待所有当前成员，成员退出时可按剩余成员重算。该加载路径尚未找到针对仍在线且长时间不回 `CMD37` 的超时收尾。 [95 加载屏障](../Server/DfoServer/Game/Dungeons/PartyDungeonInstance.cs#L297)
- **过房通知的写等待。** 普通过房和加载处理在 `AcquirePeersAsync` 的作用域内等待 `PublishAsync`。通知按每个接收者顺序发出，不同接收者并行，调用方仍需等待全部接收者。在普通组队路径中，`Reply` 和 `Notify` 通过发送器等待写入完成。由此可推断慢接收者会延长队友命令门的占用时间，影响大小仍需受控慢写复测。 [过房和加载入口](../Server/DfoServer/Network/Handlers/DungeonHandler.cs#L628) · [队伍发送](../Server/DfoServer/Network/Projection/PartyDungeonProjection.cs#L59) · [发送完成语义](../Server/DfoServer/Network/Core/GameConnectionSender.cs#L75)
- **纯战斗转发。** `524360fc` 将纯战斗帧从队伍及连接命令门移到目标有界队列，`3178239f` 将转发资格改为只读场景快照。发送前仍复验租约、选角、实例、房间和队伍归属。当前 Native 发送队列上限 1024 帧，单次写入限时 15 秒。诊断覆盖队列溢出与写入超时，尚缺帧从入队到出队的耗时。 [转发准入](../Server/DfoServer/Network/Protocol/NativeChannel.Gameplay.cs#L24) · [写泵](../Server/DfoServer/Network/Core/NativeConnectionSender.cs#L25)

## 推荐验证顺序

1. 让一个客户端持续慢读，核对其他队员是否能继续处理后续命令。保留每个接收者的包序和场景守卫，验证旧图通知无法进入新图。
2. 让一个已连接队员迟报或漏报 `CMD37`，确认首房、后续房间、成员退出和旧计时均能正确收尾。具体时限及客户端动作由 95 版行为验证决定。
3. 记录 Native 入队至写出的等待时长、积压字节和实际写入耗时，区分服务端积压和客户端呈现问题。再用两个匹配的 95 客户端验证独立过房期间的实体和战斗转发行为。

## 验证记录

`party-dungeon`、`evildom-war`、`native-scene-rules` 的一次定向运行通过 252,102 条断言。另一次 `native-transport-rules`、`native-scene-rules`、`party-peer-connection` 运行通过 9,554 条。独立的 `luke-raid-run` 运行通过 78,640 条断言。该轮受控用例将账号锁保持约 250 ms，8 帧在释放锁前完成双向转发，用时约 1.93 ms。另一个场景验证过房后写泵跳过旧场景帧。这些结果是服务端受控观测，95 客户端画面与 70 版原始二进制仍待独立验证。 [卢克转发回归](../Server/DfoServer/SelfTests/NativeObjectStateRelayTests.cs#L85)
