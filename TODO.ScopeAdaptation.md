# 适配状态与缺口

[Wiki 首页](docs/README.md) / [系统原理与维护](docs/Internals.md)

> 2026-11-29 按当前代码重新核对。之前的版本是 2026-09-25 的静态对比清单加逐条补记，已全部并入本页。
>
> **"已实现"只表示代码写好并编译通过。** 在游戏里确认过的目前只有 `sendmail`。

## 还开着的

| 缺口 | 影响 | 说明 |
|---|---|---|
| Pathfinder 其余子系统（自定义 Executable、Daemon、Administrator、Port 等）的状态归属 | 第三方 mod 的这些对象默认每人一份 | 范围太大，按需处理：状态用 [HNC.Sync](GUIDE.SyncForModAuthors.md)，分流用 [HncScope](README.ScopeApi.md) |
| 任务类 Daemon（合约板、任务中心、DHS 的任务部分）内容不同步 | 各人的任务板各自一份 | 组队任务由终端加锁，见 [README.Teams.md](README.Teams.md) |
| Faction 动作（`<Action ValueRequired>`）触发一次就消失，也只能要求"有某个 flag" | 做不了重复触发、"没有某个 flag 时触发" | 原版限制 |
| 直接写 `Faction.playerValue` 的改动不同步 | 原版有两处把 rank 重置成 2 | 见 [README.Factions.md](README.Factions.md) |
| HNC.Sync 的 `Player` 范围没打通 | 不能做"每玩家一份、由服务端保管"的字段 | 见 [GUIDE.SyncForModAuthors.md](GUIDE.SyncForModAuthors.md) |
| HNC.Sync 单条全量没有分块 | 很大的邮件服务器可能有问题，没测过上限 | 同上 |
| 子类重写 `GetSaveElement` 且不调用 base 时，scope 不会写回存档 | 个别第三方动作 / 条件 | Harmony 补的是基类方法 |
| 大厅里连不上终端会一直重试 | 要手动点 Back | 见 [README.Lobby.md](README.Lobby.md) |
| 登录、连接、断开、任务、邮件、函数、命令事件会在网络上发出，但没有任何一方处理 | 白占流量；邮件和命令的内容会被广播出去 | 只有 `EVENT:FILE` 生效，见 [README.md](README.md) |
| `ServerProfile.GetStoragePath` 没有调用者 | 无，死代码 | |
| `Port` 在终端配置里是字符串，在客户端是整数 | 无，`start` 时会校验 | |
| 仓库根目录 `Players*.xml` 里 `PlayersCount` 旁的注释写"必须为 3"，值是 2 | 会误导人 | 只是样例 |

## 决定不做

| 项 | 原因 |
|---|---|
| 动态添加的节点共享、管理员权限共享 | 暂无需要 |
| 离线邮件、jmail 同步 | 邮箱本来就是每人一份 |
| `isPublic` / `filter` 属性（按 rank、flag、连接状态筛选） | 早期设计，实际用 `players` / `group`；筛选用条件写。没有完全等价的实现 |
| 按玩家编号的占位符（`#PLAYER_0#`、`#PLAYER_IP_0#`） | 实际按角色（`#P1NAME#`、`#P1_IP#`）。没有等价实现 |
| 局内分支身份占位符（`#P1_M1_BRANCH#`） | 由组队任务的位置代替（`group` + 位置） |
| `ISyncableState` 扩展点 | 由 HNC.Sync 的 `ISyncable` / `ISyncAdapter` 代替 |

## 已实现，待实测

| 项 | 说明 | 文档 |
|---|---|---|
| Scope 门控：原版和第三方程序集的 Action / Condition / Goal、任务函数，客户端和服务端主机都生效 | `players` 可以写多个角色 | [README.ScopeSystem.md](README.ScopeSystem.md) |
| scope 写回存档（原版和 Pathfinder 的 Action / Condition） | 已防止重复写属性（`Shared/Scope/ScopeXml.cs`）。挂着的条件动作集里的原版动作 / 条件走 Pathfinder 的 `SaveWriter`，以前会丢 scope，已补（`ScopeSaveWriterPatches`） | 同上 |
| `<OnConnect>` 的 scope | Pathfinder 5.3.0 改写了 `SCOnConnect.Check`，不能打前置；带 scope 的 OnConnect 读入时换成 HNC 的子类（`Shared/Scope/GatedOnConnect.cs`） | 同上 |
| Faction 动作门控、阵营 rank 全局共享、公共剧情加分去重 | | [README.Factions.md](README.Factions.md) |
| Sequencer：按玩家配置、多人启动、多个、禁止退出、快照回档 | 回档风险最大 | [README.Sequencer.md](README.Sequencer.md) |
| HackScript 逐条命令的 scope | | [README.ScopeSystem.md](README.ScopeSystem.md) |
| 给自定义 mod 的 Scope API | 需要普通构建 | [README.ScopeApi.md](README.ScopeApi.md) |
| 组队任务、全局 flag、共享节点、阶段预设 | | [Wiki 首页](docs/README.md) |
| 大厅、选角色、扩展文件校验、全员暂停、管道重连、存档版本戳 | | [README.Lobby.md](README.Lobby.md) |
| 邮件写信界面、IRC 提及提示 | | [README.PlayerMail.md](README.PlayerMail.md)、[README.IrcChat.md](README.IrcChat.md) |
| 客户端数据目录统一（`OnlineSaves`） | 旧位置的数据自动迁移一次 | [README.Lobby.md](README.Lobby.md) |
| 主机开局前选阶段，所有人从这个阶段重开世界 | 终端的全局状态备份后清空 | [README.Phases.md](README.Phases.md) |
| 客户端从服务端下载不一致的扩展文件 | dll / exe 单独确认，原文件移到备份 | [README.Lobby.md](README.Lobby.md) |

## 验收提示

"静默不生效"的问题静态分析容易漏掉，建议各写一个最小扩展实测：
- Pathfinder 自定义 Condition / Action 带 `players="p2"`，在 p1 那里确认不触发；
- 带 scope 的 Pathfinder **延时动作**：存档、读档、等它到点，确认仍按玩家分流；
- Faction 动作带 scope，确认按玩家分流。

## 相关文档

- [Scope 与支线身份](README.ScopeSystem.md)
