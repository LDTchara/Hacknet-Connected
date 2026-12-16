# 手把手做一个 HNC 双人扩展

[项目首页](../README.md) · [作者索引](Authors.md) · [灰线样例](../Examples/HNC_Grayline/README.md)

目标是从可以开局的扩展做起，依次接上角色分工、组队任务、共享节点和阶段预设。本教程用仓库内的灰线作为底稿，示例里的 XML 文件和节点 ID 都能在样例中找到。

## 1. 复制并跑通底稿

1. 将 [Examples/HNC_Grayline](../Examples/HNC_Grayline) 整个复制到主机和客户端的 Hacknet `Extensions`，两边使用同名目录。保留 `.ign` 和原有子目录。
2. 准备 Pathfinder、Labyrinths DLC 和样例所需的中文字体 Mod。字体 DLL 和资源没有随样例提供，两边需使用一致的资源。扩展名、简介和大厅的阶段标题与说明保留英文，游戏内字体 Mod 在大厅还未生效。
3. 安装同一模式的 HNC。主机扩展放服务端插件，客户端扩展放客户端插件。双方把 `SeedSyncGlobal.dll` 放在各自游戏的全局 `BepInEx/plugins`。主机保留完整 Terminal 目录。
4. 开一个新测试档。主机在大厅选 `p1`，客户端选 `p2`，双方准备。先确认能打开灰线频道，再从地图连接 `jmail`，用当前游戏内用户名和样例密码 `mailpassword` 登录，查看 Ledger 的委托。需要完整开服命令时查[玩家与服主](Players.md#开服)。

每次实验只改一项，再把同一份改动复制到两端。扩展差异界面会列出文件级差异。服务端的 `.ign` 控制排除规则，其中角色配置文件也有内置排除项，因此角色配置需要手动同步核对。

## 2. 用角色发放不同起始道具

先打开 [Players-Cli.xml](../Examples/HNC_Grayline/Players-Cli.xml) 和 [Players-Ser.xml](../Examples/HNC_Grayline/Players-Ser.xml)。

- `<PlayersCount num="1" />` 表示一个客户端名额，另有一名主机。
- `<Globle>` 是现有配置要求的拼写。里面的 `p1`、`p2` 是大厅的角色 ID。
- 角色的 `PTR` 将 `#PLAYERNAME#`、`#PLAYER_IP#` 映射为可面向所有玩家使用的 `#P1NAME#`、`#P1_IP#` 等。
- `PlayerNode` 的 `id` 要与节点文件里的 `Computer id` 相同。主机也读取 `Players-Cli.xml`，因此灰线在两端都保留这份文件。

再看 [ExtensionInfo.xml](../Examples/HNC_Grayline/ExtensionInfo.xml) 的 `StartingActions` 和 [Actions/Start.xml](../Examples/HNC_Grayline/Actions/Start.xml)。在 `<Instantly>` 中给不同角色显示不同节点：

```xml
<ShowNode Target="tmRelay" players="p1" />
<ShowNode Target="tmMail" players="p2" />
```

从新档开局，`p1` 应该看到 R2，中继站的目标对应 `tmRelay`，`p2` 应该看到调度邮件节点 `tmMail`。同文件的 `AddAsset` 控制两人的起始工具。交换两台机器选择的角色再跑一次，判断条件是游戏中的角色。

任务邮件使用默认的 `jmail`。样例的 [jmail 节点](../Examples/HNC_Grayline/Nodes/Grayline/jmail.xml) 是玩家邮箱，[tmMail](../Examples/HNC_Grayline/Nodes/Tidemark/tmMail.xml) 是剧情里的调度邮件服务器。如果在两个实例都会执行的动作里向共享 IRC 发同一条消息，可能出现重复。灰线让 `p1` 执行开场公告，再通过频道日志传到另一端。匹配多个角色的动作会在各自实例执行，详见 [Scope](../README.ScopeSystem.md)。

## 3. 将普通任务改成双人合约

1. 在两份玩家配置的 `<Private>` 中确认 `heist` 有两个位置 `1` 和 `2`，每个位置有自己的名字和 IP 占位符。
2. 在 [Missions/Ch2/Heist.xml](../Examples/HNC_Grayline/Missions/Ch2/Heist.xml) 的任务根元素声明 `group="heist"`。其中的 `posting` 定义标题、文本和接取门槛。灰线同时要求 `ch1_done` 和阵营等级 1。
3. 用 [Actions/Chain1.xml](../Examples/HNC_Grayline/Actions/Chain1.xml) 里的 `AddMissionToHubServer` 把任务添加到 `greyDHS`。DHS 节点定义见 [greyDHS.xml](../Examples/HNC_Grayline/Nodes/Grayline/greyDHS.xml)。
4. 在 [HeistStart.xml](../Examples/HNC_Grayline/Actions/Ch2/HeistStart.xml) 使用 `group="heist" players="1"` 和 `group="heist" players="2"` 分别显示钥匙柜和码头闸门。

进入第二章后，从合约板组队，加入者先加入，两人确认，然后由队长提交。让第二章开场指引任务自动结束后再确认，避免占着当前任务槽。队伍开始后，核对角色专属节点，以及 DHS 详情里已分配的 `#HEIST1NAME#` 和 `#HEIST2NAME#`。对照[组队命令与限制](../README.Teams.md)。

## 4. 让一个节点需要两人合作

打开 [Nodes/Tidemark/tmCore.xml](../Examples/HNC_Grayline/Nodes/Tidemark/tmCore.xml)。`<HNCShared />` 让该节点的端口、代理和防火墙进度共享。要只共享部分项目，可以显式关闭其它属性：

```xml
<HNCShared ports="true" proxy="false" firewall="true" />
```

在同一节点上让两人分别打开不同端口，确认双方都能看到打开后的状态。共享防火墙默认按节点等待上一轮 `analyze` 输出完成。主机可以在 Terminal 用 `firewallwait off` 放开跨玩家等待。要分享已发现的普通节点及可用进展，游戏中可用 `share <节点ID> <玩家名> all`。把最后一个参数改为 `node` 可只分享节点。共享节点的 PortHack 管理员权限默认自动同步，Terminal 可用 `porthackadmin off` 关闭。详见[节点同步](../README.NodeSync.md)。

## 5. 配一个可以复测的第二阶段起点

1. 在 [HNC_Phases.xml](../Examples/HNC_Grayline/HNC_Phases.xml) 中找到阶段 `B`。它以 `ch1_done` 为条件，并让两个角色加载 [Sets/B.xml](../Examples/HNC_Grayline/Sets/B.xml)。
2. 在预设里用 `StartingMission` 指定开局的指引任务，用 `StartingActions` 显示合约板和发布合约，用 `Flags` 定义已完成的剧情标记。
3. 对主机直接从阶段 `B` 重开的场景，配置 `<FactionRank id="grayline" value="1" />`。终端以阶段预设初始化全局阵营等级。中途加入一局已经在运行的游戏时，玩家接收的是该局现有的全局等级。
4. 用测试服务器的 **Start from → Ch2 - Night Shift** 开一局，确认等级符合合约接取条件。另开一次正常首章，在剧情推进后以新账号检查阶段选项。指定阶段重开会备份上一局存档并重置当前世界状态。预设文件的默认值和覆盖规则见[阶段文档](../README.Phases.md)。

回归时至少保留两次开局记录，一次从第一章开始，一次从第二章开始。截图记录谁能看到角色节点、是否只有一份开场 IRC、合约的 Flag 和等级门槛，以及共享节点的端口状态。
