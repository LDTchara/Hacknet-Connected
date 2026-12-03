# Hacknet-Connected — Scope 系统与支线角色分配

[Wiki 首页](docs/README.md) / [扩展与 Mod 作者](docs/Authors.md)

## 概述

**Scope（执行范围）系统**允许在 Hacknet 的 Action、Condition、Mission、Goal 上标记 `players` 和 `group` 属性，实现**多玩家协作时各客户端只执行自己的那部分逻辑**。

私有支线的角色由组队任务（`team`）分配，见 [README.Teams.md](README.Teams.md)。

---

## 一、Scope 系统

### 1.1 基本概念

每个 Action/Condition/Mission 元素默认对所有玩家可见（PUBLIC）。通过添加 `players` 和 `group` 属性，可以限定其只对特定玩家执行。

```
无属性 → 默认 PUBLIC，所有人都执行
players="PUBLIC" → 显式全局，所有人都执行
players="p1" → 只有主线角色是 p1 的玩家执行（可以写多个："p1,p2"）
players="1" group="mission1-private" → 只有在这个组队任务里分到 1 号位置的玩家执行
```

### 1.2 支持的 XML 元素

| 元素类型 | 示例 | 门控含义 |
|----------|------|----------|
| Action | `<RunFunction FunctionName="..." players="PUBLIC" />` | 谁执行这个动作 |
| Condition | `<HasFlags flag="X" group="m1" players="1" />` | 谁检查这个条件 |
| Goal | `<goal type="hasflag" target="X" group="m1" players="1" />` | 谁检查这个目标 |
| missionStart | `<missionStart val="0" name="addFlags:X" group="m1" players="1" />` | 谁的启动函数 |
| missionEnd | `<missionEnd val="5" name="addRank" players="PUBLIC" />` | 谁的完成函数 |
| nextMission | `<nextMission group="m1" players="1">Missions/Private/Next.xml</nextMission>` | 谁加载下一任务 |
| Sequencer（ExtensionInfo.xml） | `<SequencerTargetID players="p1">p1_final</SequencerTargetID>` | 每个玩家用哪份 Sequencer 配置，见 1.2.1 |

### 1.2.0 一次写多个角色

所有 scope 的 `players` 都可以写多个，用逗号或分号分隔，本机是其中任何一个就算匹配：

```xml
<RunFunction FunctionName="addFlags:x" FunctionValue="0" players="p1,p2" />
<RunFunction FunctionName="…" group="heist" players="1,2" />
```

`group` 只能写一个。带多个角色的动作会在每个人那里各执行一次，里面的阵营加分也会各算一次（私有剧情不去重，见 README.Factions.md）。

### 1.2.1 Sequencer 的 scope 配置

> 多人一起启动、多个 Sequencer、快照回档见 [README.Sequencer.md](README.Sequencer.md)。

`ExtensionInfo.xml` 里的四个 Sequencer 元素可以按玩家各写一份：

```xml
<SequencerTargetID players="p1">p1_final_target</SequencerTargetID>
<SequencerTargetID players="p2">p2_final_target</SequencerTargetID>
<ActionsToRunOnSequencerStart players="p1">Actions/SeqP1.xml</ActionsToRunOnSequencerStart>
<ActionsToRunOnSequencerStart players="p2">Actions/SeqP2.xml</ActionsToRunOnSequencerStart>
<SequencerFlagRequiredForStart>final_ready</SequencerFlagRequiredForStart>
<SequencerSpinUpTime group="heist" players="1">12</SequencerSpinUpTime>
```

- **匹配**：`players="p1"`（不带 `group`）匹配主线角色；`group="x" players="1"` 匹配组队任务 `x` 里的位置。
- **取值**：每个元素先找匹配自己的那份，没有就用不带 scope 的那份（`players="PUBLIC"` 也算不带）。
- **某个元素只写了别人的**：回到原版默认值：
  - flag：不需要 flag；
  - 启动动作：不执行动作；
  - 启动时长：17 秒。
- **`SequencerTargetID` 全都带 scope，而且没有一份是你的**：这个 Sequencer 不属于你。运行时会显示 `SEQUENCER ERROR: This sequencer is not configured for you.`，然后关闭。
- **启动动作文件里的动作**：每个仍可单独带 `players` / `group`，和其它动作一样门控。
- **启动动作写 `NONE` 或留空**：表示这个玩家没有启动动作。原版在这种情况下点 ACTIVATE 会崩溃，HNC 会跳过。
- **生效时机**：每次打开 Sequencer 时重新计算。所以中途组队、换角色后再打开就会用新的那份。
- **完全不写 scope**：HNC 不干预，行为和原版一致。
- **Stuxnet 的 `ChangeSequencerFromID`**：只要写了带 scope 的 Sequencer 元素，HNC 每次打开 Sequencer 都会按 `ExtensionInfo.xml` 重新设置，`ChangeSequencerFromID` 改的值会被覆盖。两者不要混用。
- **效果广播**：有人点了 ACTIVATE，其他所有人（包括服务端主机）也会执行**他那份**启动动作文件，终端里会提示 `[Sequencer] xxx activated the sequencer.`。
  - 文件里的每个动作照常按 `players` / `group` 门控，不写就是所有人都执行（默认 PUBLIC，和其它 scope 一致）。
  - 只想让某个玩家那边删文件、崩节点，就在那个动作上写 `players="p1"`。
  - 音乐、闪屏、自动连接目标是本机的表现，不广播。
  - 激活时不在线的人不会补执行。
  - 会加阵营 rank 的公共动作：虽然每个人那里都会执行，但同一个动作的加分全队只算一次（见 README.Factions.md）。

### 1.2.2 HackScript 逐条命令的 scope

HackScript（`<LaunchHackScript>` 启动的反黑客脚本）每条命令后面都有分隔符 `$#%#$`。在分隔符后面紧跟 `{scope}`，这条命令就只对匹配的玩家执行：

```
config playerComp hackerComp 0.5 $#%#$
writel Hello, operator. $#%#$
writel This line is only for p1. $#%#${p1}
writel Heist slot 2 sees this. $#%#${heist:2}
delete /home/secret.txt $#%#${players="p2"}
```

- **写法**（三种等价）：
  - `{p1}`：主线角色；
  - `{heist:1}`：组队任务 heist 里的 1 号位置；
  - `{players="1" group="heist"}`：和 XML 属性相同的写法。
- **默认**：不写 scope，或写 `{PUBLIC}`，所有人都执行。
- **整份脚本**：启动脚本的动作本身也可以带 scope（`<LaunchHackScript players="p1" …/>`），决定谁会跑这份脚本。
- **`config` 这类设置命令**：一般不要加 scope，否则别人那边脚本的目标电脑没设置好。
- **单机 / 没装 HNC 时**：所有命令照常执行，只是去掉 `{scope}`。
- **实现**：原版按"分隔符 + 换行"切命令，分隔符后面多了 `{scope}` 时这一行会和下一行粘在一起。HNC 在脚本开始执行前按 `$#%#${…}` 重新切开再过滤（`Shared/Scope/HackScriptScope.cs`）。

### 1.2.3 自定义 mod 使用 Scope

- **在 Pathfinder 注册的自定义 Action / Condition / Goal**：直接在 XML 上写 `players` / `group`，HNC 会自动门控。
- **其它对象**（Daemon、Exe、命令、自己解析的 XML 等）：用 `HNC.Scope.HncScope`，详见 [README.ScopeApi.md](README.ScopeApi.md)。

### 1.3 怎么判断

- **无 `group`**：`players` 和本机的主线角色（大厅里选的）比。
- **有 `group`**：`players` 和本机在这个组队任务里的位置比。
- **没写 `players`、空、`PUBLIC`**：所有人。只写 `group` 不写 `players` 也算公开。
- 每台机器自己判断、自己过滤；服务端主机也是一名玩家，按它自己的角色和位置判断。

```
XML（players / group）
  → 反序列化时读出来，登记到 ScopeManager（ConditionalWeakTable 挂在对象上）
  → Trigger / Check / isComplete 的前置补丁 ScopeGatePrefix
      没登记 / PUBLIC → 放行；匹配本机 → 放行；否则跳过
  → 存档时把 players / group 写回去
```

### 1.4 覆盖的类

| 体系 | 怎么门控 |
|---|---|
| 原版 Action（`SA*`）、Condition（`SC*`）、Goal（`MisisonGoal` 子类） | 启动时枚举 Hacknet 本体的 `Trigger` / `Check` / `isComplete`，逐个打前置 |
| `<OnConnect>` | 例外：Pathfinder 用 IL 改写了 `SCOnConnect.Check`，不能再打前置。带 scope 的 OnConnect 读入时换成 HNC 的子类，在子类里判断 |
| Pathfinder 的 `DelayablePathfinderAction` | 补它唯一的 `Trigger` |
| Pathfinder 和第三方程序集里的 Action、Condition、Goal | 所有插件加载完后再补（`Shared/Scope/ScopeHost.cs`） |
| Faction 动作（`CustomFactionAction`） | 单独补（`ScopeFactionPatches.cs`） |
| 任务：根元素、`missionStart` / `missionEnd` / `nextMission` | `ScopeMissionPatches.cs` |
| Sequencer、HackScript | 见 1.2.1、1.2.2 |
| 自定义对象 | 见 1.2.3 |

---

## 二、占位符

### 2.1 主线角色

`Players-Cli.xml` 的 `<Globle>`（服务端和客户端都要放这个文件）：

```xml
<Globle SelectedName="p1">
  <PlayerReplacementsGroup name="p1">
    <PTR Org="#PLAYERNAME#" Curr="#P1NAME#" />
    <PTR Org="#PLAYER_IP#"  Curr="#P1_IP#" />
  </PlayerReplacementsGroup>
</Globle>
```

- `#P1NAME#`：所有人那里都替换成扮演 p1 的玩家在游戏内显示的名字。
- `#P1_IP#`：所有人那里都替换成他的玩家节点的 IP。没有给 p1 配置玩家节点时，只在他自己那里替换。
- 其它 `Org`：只在扮演这个角色的玩家自己那里替换。

### 2.2 支线角色

`<Private>` 里同名的组，`num` 是人数，`<Player>` 的顺序是位置：

```xml
<Private>
  <PlayerReplacementsGroup name="mission1-private" num="2">
    <Player name="1">
      <PTR Org="#PLAYERNAME#" Curr="#M-P1NAME#" />
      <PTR Org="#PLAYER_IP#"  Curr="#M-P1_IP#" />
    </Player>
    <Player name="2">
      <PTR Org="#PLAYERNAME#" Curr="#M-P2NAME#" />
      <PTR Org="#PLAYER_IP#"  Curr="#M-P2_IP#" />
    </Player>
  </PlayerReplacementsGroup>
</Private>
```

组队任务提交、分到位置后生效，替换规则同上。位置由 `team` 命令、组队面板或任务界面的组队条分配，见 [README.Teams.md](README.Teams.md)。

### 2.3 实现

`ComputerLoader.filter` 的前置补丁里只做字符串替换，不会循环调用。顺序是：主线名字、支线名字、自己的其余占位符（换成 `#PLAYER_IP#` 等，再由原版解析）、别人的 IP。

---

## 三、代码位置

| 位置 | 内容 |
|---|---|
| `Shared/Scope/` | 多角色匹配、外部程序集门控、公开 API 的宿主、HackScript、写回存档 |
| `ClientPlugin/Scope/`、`ServerPlugin/Scope/` | 两端各自的登记、门控、任务函数、Faction 动作 |
| `ClientPlugin/Players/PlayerConfigLoader.cs`、`ServerPlugin/Patches/ServerPtrPatch.cs` | 占位符映射 |
| `Shared/Players/IpPlaceholders.cs` | IP 占位符 |
| `Shared/Teams/` | 组队任务 |

## 相关文档

- [组队任务](README.Teams.md)
- [Scope API](README.ScopeApi.md)
- [Sequencer](README.Sequencer.md)
- [适配状态与缺口](TODO.ScopeAdaptation.md)
- [阵营 Rank 同步](README.Factions.md)
