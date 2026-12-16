# 玩家与服主

[项目首页](../README.md) · [文档索引](README.md)

## 需要准备
- Hacknet，装好 Pathfinder（BepInEx）。
- **所有人都装同一个扩展、同一个 HNC 版本和同一种构建模式。** [下载发布包](https://github.com/LDTchara/Hacknet-Connected/releases)。
- 终端需要 **.NET 8 运行时**。
- 用 `build.bat` 编译（Windows，需要 .NET SDK）：

```bat
build.bat            :: 默认：每个插件合并成一个 dll
build.bat normal     :: 普通的多 dll 构建
```

- 扩展里有**用到 HNC.Sync、HncScope 或 ChatBus 的第三方 mod** 时，必须用 `build.bat normal`：默认的单 dll 模式把这些类型编进了插件，第三方 mod 绑不到。
- 服务端和客户端要用**同一种**构建模式，否则 Plugins 里的 dll 不一样，扩展文件校验会拒绝加入。

发布包顶层有 `Server` 和 `Client`，源码构建则在 `Output` 下生成同样的结构。以下以源码构建为例：

```
Output\Server\Plugins\          → 服务端游戏的 Extensions\<扩展>\Plugins\
Output\Server\BepInEx\plugins\  → 服务端游戏的 BepInEx\plugins\   （SeedSyncGlobal.dll）
Output\Server\Terminal\         → 保留整个目录，运行其中的 HacknetServerTerminal.exe
Output\Client\Plugins\          → 客户端游戏的 Extensions\<扩展>\Plugins\
Output\Client\BepInEx\plugins\  → 客户端游戏的 BepInEx\plugins\   （SeedSyncGlobal.dll）
```

> - **三端必须一起更新**（服务端插件、客户端插件、终端），新旧混用会连不上大厅。
> - 切换构建模式前，先备份并移走扩展 Plugins 里上一版 HNC 的 DLL，包括此前留下的 `ServerClientEventsMod.dll` 和 `HNC.*.dll`。
> - `SeedSyncGlobal.dll` 要放在 `BepInEx\plugins`，**不要**放进扩展目录。它必须在游戏代码之前加载。

## 扩展目录里的配置文件
扩展作者通常会随扩展提供以下文件，玩家要确认它们存在：

| 文件 | 放在 | 内容 |
|---|---|---|
| `Players-Ser.xml`（或 `Players.xml`） | 服务端的扩展根目录 | `<PlayersCount num="N">` = **客户端**名额；大厅里可选的角色列表 |
| `Players-Cli.xml` | **服务端和所有客户端**的扩展根目录 | 角色占位符、玩家节点、组队任务的位置。服务端主机也读这一份，缺了主机的占位符就不替换 |
| `.ign`（可选） | 服务端的扩展根目录 | 客户端加入时会比对扩展文件，不一致就拒绝加入。这里写不参与比对的路径，见[扩展文件一致性检查](../README.Lobby.md#扩展文件一致性检查) |
| `Config.tmp` | 每台机器的扩展根目录 | **通过准备大厅联机时主线角色在大厅里选，不用手写**。文件仍用于：主机不选角色时的默认角色（如 `p0`）、`@P` 支线预设、单机测试。见[大厅主线角色](../README.Lobby.md#主线角色) |

## 开服
1. 先打开终端 `HacknetServerTerminal.exe`，它会等待游戏连接。
2. 启动 Hacknet，进入扩展详情页，点 **[ Start Server ]**。
3. 回到终端按 **Y** 确认。
4. 第一次需要先建一个服务器配置：`create <名字>` → `set port <端口，如 9050>` → `set hostaccountname <主机账户>` → `set hostaccountpassword <密码>` → `save`。
5. `login <名字>` → `start`：游戏里弹出**准备大厅**，等客户端加入。已登录时可以用 `set port <端口>`、`set playerscount <人数>` 修改配置（下次 `start` 生效）。
6. 所有人都点 **Ready** 后开局：满员直接开局；人数不足时主机会被问是否强制开始。
7. 游戏中：**F8** 全员暂停，**F9** 强制继续。终端也可以用 `pause`、`resume`、`lobby`、`status`、`help`。输入 `firewallwait off` 可让同一共享防火墙上的不同玩家并行分析，`firewallwait on` 恢复等待。`porthackadmin off` 关闭共享节点的管理员授权同步，`porthackadmin on` 重新启用。

> **端口**：终端在 `start` 时按服务器配置的 `Port` 开始监听 **UDP**（`start` 之前不监听），客户端添加服务器时填同一个端口。
> 局域网内联机时，服务端的防火墙要允许这个 UDP 端口入站。公网 / 异地联机不在支持范围内（见上方"使用范围"）。

终端在**工作目录**下的 `Storage\` 里保存服务器配置（`Storages.ini`）、玩家名单和每个玩家的存档。日志写在工作目录的 `net_log.txt` 和桌面的 `TerminalLog_日期.txt`。

## 加入
1. 启动 Hacknet，进入**同一个扩展**的详情页，点 **[ Connect to Server ]**。
2. **Add Server**：填名字、服务器 IP、服务器配置里的端口。
3. 选中服务器 → **Add Account**：填显示名和密码。这是你在这个服务器上的身份，服务端按这个名字保存你的存档。
4. 点账户的 **Login**，进入准备大厅，点 **Ready** 等待开局。开局后会自动进入游戏。
5. 游戏开始后才加入的人：未提供适用预设时点 **Start Game**。有适用预设时，可选当前阶段的 **Join now**、未来阶段的 **Wait for it** 或已有存档的 **Continue from save**。见[阶段预设](../README.Phases.md)。

客户端的服务器列表、账户和存档版本戳保存在游戏程序目录下的 `OnlineSaves\`。以前按工作目录保存；从别的工作目录启动过的话，第一次启动时会把那里的数据复制过来（旧目录保留）。

## 常见问题
- **一直停在 "Connecting to the lobby"**：终端没开或者是旧版本，或者端口填错 / 不通（终端 `status` 可以看到实际监听的端口）。
- **"The server has not opened the lobby yet"**：终端还没 `start`，开放后会自动加入。
- **"Your extension files do not match the server's"**：界面会列出不同的文件。先核对版本和目录。可手动修正后点 **Check Again**，也可从可信主机点 **Download from server**。需要排除的路径由主机在扩展根目录的 `.ign` 配置，再重新开放大厅。
- **同一台电脑上同时跑服务端和客户端测试**：两个游戏共用同一个存档目录（`我的文档\My Games\HacknetPathfinder\Accounts\…`），存档可能互相覆盖。存档或世界看起来不对时，先怀疑这一点。


## 联机功能

- [大厅与全员暂停](../README.Lobby.md)
- [组队任务](../README.Teams.md)
- [IRC / DHS 聊天](../README.IrcChat.md)
- [玩家邮件](../README.PlayerMail.md)
- [共享节点与 share](../README.NodeSync.md)
