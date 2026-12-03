# Sequencer：按玩家配置、多人一起启动、多个 Sequencer

[Wiki 首页](docs/README.md) / [扩展与 Mod 作者](docs/Authors.md)

> 状态：已写完，编译通过，**未实测**。回档是这里面风险最大的一块，建议最先单独测。

## 1. 按玩家写配置

`ExtensionInfo.xml` 的 `SequencerTargetID`、`SequencerFlagRequiredForStart`、`ActionsToRunOnSequencerStart`、`SequencerSpinUpTime` 都可以按玩家写多份，规则见 [README.ScopeSystem.md](README.ScopeSystem.md) 1.2.1。`players` 可以写多个角色：`players="p1,p2"`。

## 2. 多人一起启动

```xml
<!-- ExtensionInfo.xml，也可以写成 <Group players="…"/> -->
<SequencerGroup players="p1,p2,p3" />
```

只认主线角色，不认组队位置。不写就是单人启动。

没有 Group 的 Sequencer 每个人各开各的，互不影响，也不会 LOCKED。

1. **任意玩家点 ACTIVATE**：成为发起者，进入等待。这个人可以不在名单里。
2. **拍快照**：第一个人进入等待时全员短暂暂停，存档并拍快照，收齐（或满 30 秒）后自动解除。
3. **组员加入**：名单里的人各自打开自己的 Sequencer，点 JOIN。程序里会列出谁已就位。
4. **启动**：人齐后发起者的按钮变成 START，点了所有就位的人同时开始倒计时，各自执行自己那份启动动作。
5. **不在名单里的人**：这时打开会看到 **LOCKED**，没有任何按钮。

等待中关掉程序就退出等待；发起者关掉，等待解散。

**启动动作的广播**：没有参与的人会执行发起者那份启动动作文件，里面每个动作照常按 `players` / `group` 门控（默认 PUBLIC）。参与者只执行自己那份。

## 3. 多个 Sequencer

配置放在 `扩展根/Sequencer/{名字}.xml`：

```xml
<CustomSequencer>
  <TargetID players="p1">node_a</TargetID>
  <TargetID players="p2">node_b</TargetID>
  <SpinUpTime>17</SpinUpTime>
  <ActionsOnStart>Actions/Seq1.xml</ActionsOnStart>
  <FlagRequired>a_ready</FlagRequired>   <!-- 可选 -->
  <Group players="p1,p2" />              <!-- 可选 -->
</CustomSequencer>
```

| 动作 | 作用 |
|---|---|
| `<ActivateCustomSeq Name="Name1" players="p1,p2" />` | 让这些玩家可以使用。谁能用由 scope 决定，不写就是所有人 |
| `<CompleteCustomSeq Name="Name1" />` | 完成。不写 `Name` = 本机当前启动的那个，**包括 ExtensionInfo 里的默认 Sequencer** |

两个动作都支持 `Delay` / `DelayHost`。想用 flag 判断完成，就在条件里检测 flag，再触发 `CompleteCustomSeq`。

**flag**（只在本机，不走全局同步）：`CustomSeq_Name1` → 启动后 `CustomSeq_Name1_Activated` → 完成后移除。

**完成时关闭窗口**：原版的 Sequencer 进入运行状态后关不掉（被关掉会立刻重建）。执行 `CompleteCustomSeq` 时，HNC 会把本机对应的 Sequencer 程序关掉：断开连接，恢复地图的暗化。

**本机才有**：开放标记只加在执行 `ActivateCustomSeq` 的那台机器上。别人开放了不代表你也能用，作者要保证每个需要的人都执行到这个动作。调试时可以用原版的 `addflag CustomSeq_名字`（需要 `-enabledebug` 启动）。

**用哪个**：只有一个可用时直接用；有多个时在程序界面里列出来选；也可以带参数运行，指定名字。

## 4. 进行中不允许退出

联机时，从进入等待（或启动）到完成，顶部栏的按钮会隐藏，退出也会被拦下。单机不受影响。

**重要**：默认 Sequencer 也一样，作者必须在结束处执行 `<CompleteCustomSeq />`，否则玩家一直不能正常退出。隐藏顶部栏用的是原版开关，邮件图标会一起隐藏。

## 5. 快照与回档

- **什么时候拍**：联机时任何 Sequencer 启动前都拍。有 Group 的在第一个人进入等待时；没有 Group 的点 ACTIVATE 后先拍，拍完自动启动（通常 2～3 秒）。
- **已有 Sequencer 在进行时**：沿用之前那份，不覆盖，回档会回到所有 Sequencer 开始之前。
- **内容**：每个在游戏中的玩家的存档、服务端主机的存档，以及终端的全局 flag、阵营值、组队状态。
- **只保留一份**：在 `Storage/Snapshots/{服务器}/`，主机那份在游戏程序目录的 `HNC_Snapshots/`。
- **什么时候问**：等待或运行中有客户端断开。全员暂停，主机画面提示：
  - **F10**：从快照回档；
  - **F9**：不等了，继续；
  - 不按：继续等他重连。
- **回档**：存档和全局状态换成快照，所有人退回准备大厅，重新准备后从快照继续。客户端会被强制使用快照存档。
- **终端命令**：`seq` 查看状态，`seq restore` 回档。

**不覆盖的情况**：
- 服务端游戏自己崩溃：重开游戏连上后所有人退回大厅，再在终端 `seq restore` 回档（见 README.Lobby.md）。
- 30 秒内没交快照的人（终端会打印还差几人）：回档时他的存档不变。
- 参与者崩溃后重新进来、主机没有选回档：他再打开 Sequencer 可以直接重新启动，不再等组员，也不再广播启动动作。

## 代码位置

| 位置 | 内容 |
|---|---|
| `Shared/Sequencer/SequencerConfig.cs` | 读配置、本机取值、写进 ExtensionInfo |
| `Shared/Sequencer/SequencerScope.cs` | 选择列表、组等待、按钮拦截、广播、快照、禁止退出、两个动作 |
| `Shared/Sequencer/SequencerProtocol.cs` | 协议 |
| `HacknetServerTerminal/Lobby/SequencerRelay.cs` | 终端：会话、快照、回档 |
| `ServerPlugin/Lobby/ServerLobby.cs` | 主机的快照和回档 |

## 相关文档

- [Scope 与支线身份](README.ScopeSystem.md)
