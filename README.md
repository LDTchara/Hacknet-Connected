# Hacknet-Connected（HNC）

HNC 是 Hacknet 的局域网联机 Mod，基于 BepInEx / Pathfinder。主机和客户端运行同一个扩展，由主机游戏维护共享世界，Terminal 负责大厅、消息转发和联机存档。

[下载发布包](https://github.com/LDTchara/Hacknet-Connected/releases) · [玩家与服主](docs/Players.md) · [扩展作者教程](docs/ExtensionTutorial.md) · [Mod 开发教程](docs/ModTutorial.md) · [文档索引](docs/README.md)

## 开始联机

1. 在主机和客户端安装 Pathfinder（BepInEx）。主机还需要 .NET 8 运行时来运行 Terminal。
2. 两边使用同一版本、同一构建模式的 HNC 和同一份扩展内容。只使用扩展 XML 时可以选单文件版。扩展里的外部 Mod 若引用 HNC.Sync、HncScope 或 ChatBus，选普通多 DLL 版。
3. 按发布包里的 Server 和 Client 目录部署。两边的 Plugins 放进各自的扩展目录，SeedSyncGlobal.dll 放进游戏的全局 BepInEx/plugins。主机保留整个 Server/Terminal 目录。
4. 打开 Terminal，在扩展详情点击 **Start Server**，在 Terminal 确认并开放大厅。客户端从同一个扩展点 **Connect to Server**，用主机的局域网地址和 UDP 端口入服。在大厅选角色并准备。完整命令和迁移步骤见 [玩家与服主](docs/Players.md#开服)。

想试跑一局，可以从 [灰线双人示例](Examples/HNC_Grayline/README.md) 开始。灰线使用 Labyrinths DLC 的 DHS 合约板，字体资源需两端自行准备并保持一致。

## 可以做什么

| 场景 | 功能 |
|---|---|
| 开局和续玩 | [大厅选角色、扩展差异检查和下载、全员暂停、断线重连与版本化存档](README.Lobby.md) |
| 写多人剧情 | [按角色分流动作、条件和任务](README.ScopeSystem.md)，[组队分配支线位置](README.Teams.md)，[为中途加入或指定阶段开局编写预设](README.Phases.md) |
| 共享进度 | [共享节点的端口、代理和防火墙，以及 share](README.NodeSync.md)，[全局 Flag](README.Flags.md)，[阵营等级](README.Factions.md)，[多人 Sequencer](README.Sequencer.md) |
| 和其他玩家通信 | [IRC / DHS 输入框、sendto 和提及](README.IrcChat.md)，[邮件与 sendmail](README.PlayerMail.md) |
| 接入 C# Mod | [HNC.Sync 状态同步](GUIDE.SyncForModAuthors.md) 与 [HncScope 执行范围](README.ScopeApi.md) |

## 分享节点与权限

在游戏里输入 `share list` 查在线名单。分享时填写节点、接收人和类型。ASCII 反引号表示当前连接的节点，`0` 代表主机。

```text
share ` 0 ports 22
share ` 0 ports
share ` 0 node
```

第一条只附带 22 号已开端口，第二条附带所有已开的可分享端口，第三条只分享节点位置。参数有误时会显示用法。[完整语法](README.NodeSync.md#share-命令)

共享节点上一人完成 PortHack 后，其他玩家连接该节点也能使用管理员权限。Terminal 中的 `porthackadmin off` 关闭共享授权，`porthackadmin on` 恢复后续授权。

## 从源码构建

在 Windows 的仓库根目录运行：

- `build.bat` 或 `build.bat single` 生成单文件插件。
- `build.bat normal` 生成可供外部 Mod 引用的多 DLL 插件。
- 两种模式都将部署文件导出到 `Output/Server` 和 `Output/Client`。Terminal 位于 `Output/Server/Terminal`。
- 升级时一起更新主机插件、客户端插件和 Terminal。切换构建模式前先从测试扩展移走旧版 HNC 插件与依赖，避免加载两份实现。

## 使用范围、免责声明与问题反馈

HNC 仅支持可信局域网内的联机。请自行判断联机对象、扩展和第三方 Mod 是否可信。公网直连、端口转发、FRP、VPN 或其他异地组网方式均超出本项目的支持范围。

本框架按现状提供。在适用法律允许的范围内，项目维护者不对联机参与者的恶意行为、第三方扩展或 Mod 的恶意代码造成的损失负责，也不对自行采用上述远程联机方式所增加的风险及其后果负责。

本项目自有且有权许可的代码采用 [PolyForm Noncommercial License 1.0.0](LICENSE)。商业使用请事先取得相关权利人的授权。另有许可的上游代码及第三方组件继续适用各自的条款。

欢迎通过 [GitHub Issues](https://github.com/LDTchara/Hacknet-Connected/issues) 报告 Bug、建议安全修复或提出改进意见。如发现可能影响其他玩家或主机安全的漏洞，请先私下联系维护者。也可以通过 Issue 询问私下报告渠道。
