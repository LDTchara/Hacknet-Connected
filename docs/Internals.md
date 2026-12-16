# 系统原理与维护

[项目首页](../README.md) / [Wiki 首页](README.md)

查阅同步协议、底层插件和已知缺口。

- [共享节点同步](../README.NodeSync.md) · 端口、代理和防火墙进度
- [全局 Flag 与动作同步](../README.Flags.md) · Flag 的作用域和广播策略
- [阵营 Rank 同步](../README.Factions.md) · 贡献值累加、广播和本地晋升
- [同步层设计](../DESIGN.SyncLayer.md) · HNC.Sync 的模型、协议和设计边界
- [SeedSyncGlobal](../SeedSyncGlobal/README.md) · 全局随机种子插件
- [ServerClientEventsMod](../ServerClientEventsMod/README.md) · 事件检测、订阅和接口
- [可移除标签研究](../RESEARCH.RemovableConditionalActions.md) · 条件集和延时动作的实现依据
- [适配状态与缺口](../TODO.ScopeAdaptation.md) · 已实现、还开着、决定不做的项

## 进程与通信

```
 客户端游戏 ──┐
 客户端游戏 ──┼── LiteNetLib（UDP，端口取服务器配置，文本消息）── 终端 ── 命名管道 HacknetServerPipe（逐行文本）── 服务端游戏
 客户端游戏 ──┘                                       │
                                                      └─ Storage\：服务器配置、玩家名单、每个玩家的存档
```

- **服务端游戏**（ServerPlugin）：世界的权威。处理客户端转来的事件，判定阶段，发种子。
- **终端**：消息路由，按 playerId 定向或广播。它还持有**大厅**（LobbyManager）和**全员暂停**（PauseManager）的权威状态，并保存玩家存档。玩家身份由终端按连接盖章，客户端无法冒充别人。
- **客户端游戏**（ClientPlugin）：应用服务端的事件和同步，转发本机玩家的操作。

## 世界为什么一致
- **SeedSyncGlobal**（全局插件，最早加载）：在 `Utils.random` 初始化时就换成确定性种子，并维护 IP 计数器。
- **WorldSeedSync**：服务端开局时生成主种子（或用固定种子），把 `Utils.random` 的完整内部状态、子种子计数器、IP 计数器发给客户端（`WORLD_SEED`）。客户端开局前恢复这些状态，再加上其他插件里静态 `Random` 字段的子种子，生成同一个世界。
- **玩家节点**：IP 和位置由"主种子 + 节点 id"派生，不依赖随机数流。

## 运行时同步
- **玩家操作事件**：ServerClientEventsMod 的检测器产生 `EVENT:…`，经终端广播。**目前只有文件事件会被应用**，登录、连接、任务等事件会发出，但收到后不处理。应用时用 `Suppress` 标记防止事件被再次转发形成回环。动作不再复制（每人本机跑同一套剧情，复制会让公开动作执行多次）。
- **阵营 rank**：所有人共用一个值，增量经终端累加后广播，见 [README.Factions.md](../README.Factions.md)。
- **全局 flag**：按 flag 是在哪里增删的决定范围（剧情 → 所有人；带 Scope → 本人；引擎 → 本机），终端保存全局集合并转发，见 [README.Flags.md](../README.Flags.md)。
- **节点破解进度**：端口 / 代理 / 防火墙不走 `EVENT`。默认不同步；共享节点由服务端权威同步（`NODE_RPT` 上报、`NODE_STATE` 广播），见 [README.NodeSync.md](../README.NodeSync.md)。
- **状态同步**（HNC.Sync，`SYNC:…`）：引擎检测已注册对象的字段变化，发增量或全量。原版 Daemon（邮件服务器、留言板、IRC、上传服务器）按文件夹树同步。玩家加入时（`SYNC_JOIN`）服务端发全量。
- **存档**：终端按服务器、按玩家保存存档，带版本戳。客户端每次存档写完后上传（至少间隔 10 秒，冷却期内的延后补传）；服务端存档时也会通知所有客户端存一次（间隔 30 秒）。加入大厅时，终端告诉客户端有没有它的存档（`HAS_SAVE:{版本}:{哈希}` + 分块传输，或 `NO_SAVE`），客户端比较新旧，见 [README.Lobby.md](../README.Lobby.md)。

## 准备大厅
`start` 只开放大厅，不开局。客户端连接（`HELLO`）时只做临时登记并请求种子。点 Login 加入大厅（`LOBBY_JOIN`）时，终端才用真实账户名确定 PlayerId、处理存档、加入玩家列表。

全员准备后，终端发 `LAUNCH_SERVER`。服务端游戏加载完、种子发出后再等 1.5 秒，回 `LOBBY_GAME_READY`；终端随后给客户端发 `LOBBY_START`。所以客户端一定先拿到种子，再开局。

## 全员暂停
闸门取自 Freezer：`Game1.Update`、`Game1.Draw`、`TextInputHook.OnTextInput` 各有一个最先执行的前置补丁，暂停时跳过原方法。改成了按原因暂停，并且只在 `OS.isLoaded` 后生效。

关键在于 Harmony 的规则：**前置补丁跳过原方法时，后置补丁照样执行**。HNC 的网络轮询、管道、心跳都挂在 `Game1.Update` 的后置补丁上，所以暂停期间网络照常工作。

客户端每 2 秒 `PING`，终端回 `PONG`。终端发现游戏中的客户端 6 秒没心跳，就广播 `HNC_PAUSE:1`。掉线的客户端自己冻结、本地存档，重连后用 `LOBBY_JOIN:…:resume` 原地继续。

## 阶段预设
服务端每秒按自己的 flag 判定 `HNC_Phases.xml` 里的阶段，变化时报告 `HNC_PHASES`，终端转给大厅成员。新玩家选好阶段后，开新游戏前把预设的起始任务 / 起始动作写进 `ExtensionInfo`（做法同 StuxnetHN 的 Gamemode），进入游戏后再加 flag。

## Scope 门控
反序列化时读出 `players` / `group`，存进 `ScopeManager`（`ConditionalWeakTable` 挂在对象上）。Harmony 自动枚举原版所有 `SA*` / `SC*` / `MisisonGoal` 子类的 `Trigger` / `Check` / `isComplete` 打前置补丁，不属于本机玩家就跳过。Pathfinder 和第三方程序集里的子类，在 `PostLoad` 时再补。

## 消息前缀速查
| 前缀 | 方向 | 用途 |
|---|---|---|
| `HELLO` / `WELCOME` / `PLAYER_DATA` / `PLAYER_LIST` | 客户端 ↔ 终端 | 连接与身份 |
| `WORLD_SEED` / `REQUEST_SEED` / `GET_WORLD_SEED` | 三方 | 世界种子 |
| `EVENT:…` | 三方 | 玩家操作事件（只有 `FILE` 会被应用） |
| `SYNC:…` / `SYNC_FROM` / `SYNC_JOIN` | 三方 | HNC.Sync 状态同步 |
| `HAS_SAVE` / `NO_SAVE` / `S_FILE…` / `SAVE_DATA_CHUNK…` / `SAVE_REQUIRED` | 客户端 ↔ 终端 | 存档下发 / 上传 |
| `LOBBY_…` | 三方 | 准备大厅、选角色、聊天、开局失败、退回大厅 |
| `HOST_STATE` | 服务端 → 终端 | 管道连上后报告自己的状态，决定原地继续还是回大厅 |
| `EXT_…` | 三方 | 扩展文件校验 |
| `PING` / `PONG` / `HNC_PAUSE…` | 三方 | 心跳与全员暂停 |
| `HNC_PHASES` | 服务端 → 终端 → 客户端 | 阶段进度 |
| `TEAM_…` | 三方 | 组队任务：锁定、team 命令、开始 |
| `NODE_…` | 三方 | 共享节点的上报 / 权威状态、`share` 分享 |
| `FLAG_SET` / `FLAG_ALL` | 三方 | 全局 flag 的增删与补发 |
| `FACTION_…` | 三方 | 阵营 rank 的增量、总值与补发 |
| `SEQ_…` | 三方 | Sequencer 的等待、启动、效果广播、快照与回档 |
| `MAIL…` / `PLAYERS` | 三方 | 玩家邮件 |
| `LAUNCH_SERVER` / `CREATE_ACCOUNT` / `GET_PLAYERS_COUNT` / `SYNC_FILES` … | 终端 → 服务端 | 终端命令 |

## 项目结构
| 项目 | 内容 |
|---|---|
| `ServerPlugin/` | 服务端游戏插件：`Network/`（管道、事件转发、同步）、`Lobby/`（大厅界面、暂停）、`Phases/`、`Scope/`、`Seed/`、`Patches/`、`Mail/`… |
| `ClientPlugin/` | 客户端游戏插件：`Network/`、`Lobby/`（大厅界面、掉线重连）、`Phases/`、`Gui/Listing/`（服务器 / 账户列表）、`Scope/`、`Players/`、`Persistence/`（存档、数据目录）、`Mail/`、`Seed/`… |
| `HacknetServerTerminal/` | 终端（net8）：`Network/`（连接、存档）、`Lobby/`（大厅、暂停、组队、flag、阵营、节点、Sequencer、扩展校验）、`Commands/`、`Players/`、`Persistence/` |
| `ServerClientEventsMod/` | 玩家事件检测与事件总线（两个插件共用）、运行时替换 |
| `SeedSyncGlobal/` | 全局种子插件 |
| `HNC.Sync.*` | 同步层：`Abstractions`（给 mod 作者引用）、`Core`（引擎、协议）、`Adapters`（原版 Daemon） |
| `HNC.Chat.Core/` | IRC / DHS 发言的纯逻辑 |
| `Shared/` | 两个插件各编译一份的源码：`Lobby/`、`Pause/`、`Phases/`、`Teams/`、`Flags/`、`Factions/`、`NodeSync/`、`Sequencer/`、`Scope/`、`Integrity/`、`Players/`、`Mail/`、`IrcChat/`、`RemovableTags/`（终端只编译其中的协议文件） |

## 构建细节
- 插件是 net472。`build.bat` 默认用单 dll 模式（`-p:SingleDll=true`），把 ServerClientEventsMod、HNC.Sync.*、HNC.Chat.Core 的源码直接编进插件。
- 普通模式下，`HNC.Sync.*` 不嵌入（Costura `ExcludeAssemblies`），保持为独立 dll，保证全进程只有一个 `HncSync.Runtime`。`HncAssemblyResolver` 负责从扩展的 Plugins 目录找到它们，因为 BepInEx 不会去扩展目录里找依赖。
- 游戏程序集引用在各项目的 `libs\` 里。
