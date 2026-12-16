# 手把手把 C# Mod 接入 HNC

[项目首页](../README.md) · [作者索引](Authors.md) · [同步 API 参考](../GUIDE.SyncForModAuthors.md)

这个练习从一个可加一、可查看的计数器开始。场景是两端都安装同一个 Pathfinder Mod，在同一个联机世界里共享一个整数。本例使用宿主已经提供的同步引擎，随后加入角色门控。

## 1. 准备引用与部署目录

1. 从现有可运行的 Pathfinder Mod 项目开始，或新建与 HNC 插件一致的 `net472` 类库。保留项目已有的 Hacknet、BepInEx.Core、BepInEx.Hacknet 和 PathfinderAPI 引用。
2. 两端部署 HNC 普通多 DLL 版。自己构建时在仓库根目录运行 `build.bat normal`。
3. 在 Mod 项目里增加下列引用。把 `HintPath` 指到普通版部署目录中的 DLL，或将 DLL 放到项目的 `libs` 以便编译。运行时让同一份 HNC 提供 API DLL。

```xml
<ItemGroup>
  <Reference Include="HNC.Sync.Abstractions">
    <HintPath>libs\HNC.Sync.Abstractions.dll</HintPath>
    <Private>false</Private>
  </Reference>
</ItemGroup>
```

独立的 `HNC.Sync.Abstractions.dll` 包含 `HNC.Sync` 和 `HNC.Scope` 的公共 API。项目只需要用到公开接口时无需依赖 `HNC.Sync.Core`。单文件版里的 API 是嵌入插件的类型，外部 Mod 需要用普通版提供的独立程序集。

## 2. 添加一个可运行的计数器

将以下代码作为新插件类加入项目。若项目已有插件入口，可以保留那个入口，只在现有 `Load()` 注册命令并添加剩余逻辑。示例在 `init` 时注册，便于确认双方已经进入联机世界并且宿主可用。

```csharp
using BepInEx;
using BepInEx.Hacknet;
using Hacknet;
using HNC.Sync;
using Pathfinder.Command;

namespace HncTutorial
{
    [BepInPlugin("example.hnc.counter", "HNC Tutorial Counter", "1.0.0")]
    public sealed class CounterPlugin : HacknetPlugin
    {
        private const string SyncKey = "example.hnc.counter:world";
        private OS _world;
        private CounterState _counter;

        public override bool Load()
        {
            CommandManager.RegisterCommand("hnccounter", RunCounter);
            return true;
        }

        private void RunCounter(OS os, string[] args)
        {
            if (args.Length != 2)
            {
                os.write("Usage: hnccounter <init|add|show>");
                return;
            }

            if (args[1] == "init")
            {
                if (!HncSync.IsActive)
                {
                    os.write("Join the online game first.");
                    return;
                }

                if (_world != os || _counter == null)
                {
                    if (_counter != null) HncSync.Unregister(_counter);
                    _world = os;
                    _counter = new CounterState();
                    HncSync.Register(_counter, SyncKey);
                }

                os.write("HNC counter registered.");
                return;
            }

            if (_world != os || _counter == null)
            {
                os.write("Run hnccounter init on this instance first.");
                return;
            }

            if (args[1] == "add")
                _counter.Value++;

            if (args[1] == "add" || args[1] == "show")
                os.write("Counter: " + _counter.Value);
            else
                os.write("Usage: hnccounter <init|add|show>");
        }
    }

    [SyncType]
    public sealed class CounterState
    {
        [Sync]
        public int Value;
    }
}
```

`[SyncType]` 声明同步对象，`[Sync]` 标记成员。默认使用 `World`，客户端修改是提议，由服务端接收再广播。示例两边使用同一个固定的注册键；真实 Mod 有多个实例时，每个实例用双方都能确定的稳定标识，如节点 ID 和自定义槽位。对象构造并读完存档后在游戏主线程注册，对象离开世界后解除注册。

## 3. 双机验证宿主与同步

1. 编译 Mod，两台机器都把同一个 Mod DLL 放进测试扩展的 `Plugins`。两端保留各自的 HNC 插件和普通版 API DLL。
2. 进入同一局。双方先输入 `hnccounter init`，再输入 `hnccounter show`，初始值应为 0。
3. 主机输入 `hnccounter add`，稍后客户端输入 `hnccounter show`，预期为 1。再由客户端加 1，主机查看时预期为 2。
4. 若命令提示先联机，检查构建模式、API DLL 是否部署、当前是否已开局。若两端都注册却各算各的，核对两边的 key、类型和版本，并查看 BepInEx 的 `[Sync]` 日志。
5. 这个命令样例在双方手动注册后才交换状态。生产 Mod 的 Daemon 或其它对象应在各端加载完毕时自动注册，并单独验证读档和中途加入时的注册顺序。

## 4. 接上角色门控

在本例的加一分支换成以下代码，让主线角色 `p1` 能使用本 Mod 的命令，而所有人仍可查看同步后的世界值。文件顶部增加 `using HNC.Scope;`。

```csharp
if (args[1] == "add")
{
    if (!HncScope.Allows("p1"))
    {
        os.write("Only p1 may use this command.");
        return;
    }
    _counter.Value++;
}
```

两端用不同角色复测。本地命令门控是界面和剧情规则。重要的世界状态若需要主机验证操作，使用消息通道传请求，在主机检查后再更新共享字段。当前 `World` 成员允许客户端提议，`Player` 范围尚未完成，个人状态保留在各端本地。自定义 Action、Condition 和 Goal 已通过 Pathfinder 注册时，扩展作者通常可以直接在 XML 上写 `players` 和 `group`。详见 [Scope API](../README.ScopeApi.md)。

## 5. 加入到实际 Mod

- **持续状态**使用字段同步。只在明确写入时发送，可以用 `[Sync(Mode = SyncMode.Manual)]` 配合 `HncSync.MarkDirty`。
- **一次性事件**使用 `HncSync.Channel`。如果后加入玩家也需要知道结果，把结果写成可同步的对象状态。
- **写入后有副作用的 setter** 检查 `HncSync.ApplyingRemote`，避免重新发布已经收到的变化。
- **要兼容未安装 HNC 的单机**时，区分 API 程序集可加载与 `HncSync.Runtime` 可用。只有 API DLL 已可解析，`Runtime == null` 的空操作保证才适用。如果基础 Mod 需要在完全没有任何 HNC DLL 时加载，把静态引用 HNC API 的接入代码隔离到单独的可选程序集。
- **本地 UI、账户与私有数据**留在本机。原版 Daemon 的内置行为、支持的字段类型及自定义序列化见[同步 API 参考](../GUIDE.SyncForModAuthors.md)。
