# Scope 通用层：给自定义 mod 用的 players / group

[Wiki 首页](docs/README.md) / [扩展与 Mod 作者](docs/Authors.md)

> 状态：已写完，编译通过，**未实测**。

HNC 的剧情对象（Action、Condition、Goal、任务函数）可以写 `players="p1"` 或 `group="heist" players="1"`，决定"谁执行"。现在这套判断对外开放：你的 mod 可以问"这件事归不归我"，可以给自己的对象登记范围，也可以让 HNC 替你门控方法。

## 先看：哪些不用你做

只要你的 Action / Condition / Goal 是**在 Pathfinder 注册的**，在 XML 上直接写 `players` / `group` 就行，HNC 会自动读取、门控、写回存档，代码一行都不用改：

```xml
<MyMod.SpawnDrone players="p2" Target="relay" />
<MyMod.HasDroneCondition group="heist" players="1" />
```

自动覆盖的范围：
- Hacknet 本体所有 `SerializableAction.Trigger` / `SerializableCondition.Check` / `MisisonGoal.isComplete`。
- 在 PostLoad 时已加载的所有其它程序集（Pathfinder、第三方 mod）里这三个方法的实现。
- 客户端和服务端主机都生效。

下面的 API 是给其它东西用的：自定义 Daemon、Exe、命令、自己解析的 XML 等等。

## 引用

> HNC 要用 **`build.bat normal`** 构建。默认的单 dll 模式下这套 API 不起作用，见文末"注意"。

和 HNC.Sync 一样，只引用 **`HNC.Sync.Abstractions.dll`**，并且不要打包进你的 mod（引用方法、软依赖写法见 [GUIDE.SyncForModAuthors.md](GUIDE.SyncForModAuthors.md) 第 2 节）。命名空间是 `HNC.Scope`。

API DLL 已经能加载，但宿主未设置 `HncScope.Runtime` 时：
- `Allows(...)` 永远是 true，也就是"都归我"；
- 登记、门控都是空操作。

要支持完全没有 HNC DLL 的单机环境，请把接入代码放在可选程序集。见[手把手教程](docs/ModTutorial.md)。

`Runtime` 在 HNC 插件的 `Load()` 里设置。请在你的 `PostLoad()` 或进入游戏之后再调用这些 API；`GateSubclasses` 必须在 PostLoad 之后调用。

## API 一览

```csharp
using HNC.Scope;

// ── 我是谁 ──
string role = HncScope.MyRole;               // 主线角色，如 "p1"；服务端主机是它自己选的角色
string slot = HncScope.MySlot("heist");      // 在组队任务 heist 里的位置，如 "1"；没参加返回 null
var all     = HncScope.MySlots();            // group → 位置

// ── 归不归我 ──
HncScope.Allows("p1");                       // 主线角色是 p1 吗
HncScope.Allows("1", "heist");               // 在 heist 里是 1 号吗
HncScope.Allows(tag);                        // ScopeTag；null / PUBLIC → true
HncScope.AllowsItem(obj);                    // 按 obj 登记的范围判断；没登记 → true

// ── 读 XML ──
ScopeTag tag = ScopeTag.Read(xmlReader);     // 读当前元素的属性，不移动 reader；没有 players 返回 null
ScopeTag tag = ScopeTag.Read(xElement);
ScopeTag tag = ScopeTag.Read(info.Attributes);   // Pathfinder ElementInfo

// ── 给对象登记范围（弱引用，对象回收后自动清掉） ──
HncScope.Register(obj, "p1");
HncScope.Register(obj, tag);                 // null / PUBLIC = 清除登记
HncScope.RegisterFrom(obj, xmlReader);       // 读 + 登记，一行搞定
HncScope.GetScope(obj);                      // HNC 自动登记的 Action / Condition 也能查到
HncScope.Unregister(obj);

// ── 写回存档 ──
tag.WriteTo(xElement);                       // PUBLIC 不写
string attrs = tag.ToAttributes();           // " players=\"p1\" group=\"\""，拼字符串存档用

// ── 门控：方法调用时，实例登记的范围不包含本机就跳过 ──
HncScope.Gate(AccessTools.Method(typeof(MyDaemon), "navigatedTo"));
HncScope.GateSubclasses(typeof(MyExeBase), "Update", typeof(float));
```

## 判断规则

和剧情对象完全一样，用的是同一个门控前置。

| 写法 | 谁算"归我" |
|---|---|
| 没有 `players`、`players="PUBLIC"`、空 | 所有人 |
| `players="p1"` | 主线角色是 p1 的玩家（大厅里选的） |
| `players="p1,p2"` | 主线角色是其中任何一个的玩家 |
| `group="heist" players="1"` | 在组队任务 heist 里分到 1 号位置的玩家（`team` 提交后分配） |

服务端主机当玩家时，用的是它自己在大厅里选的角色，以及它在组队任务里的位置。

## 门控的细节

- **只对登记过范围的实例生效**：没登记的实例照常执行。所以 `Gate` 可以放心地打在整个类上，再按实例 `Register`。
- **跳过时的返回值**：原方法不执行，返回值是默认值（`false` / `0` / `null`）。需要"跳过时返回别的值"的话，别用 `Gate`，在你自己的代码里用 `HncScope.AllowsItem(this)` 判断。
- **不支持**：静态方法、抽象方法（返回 false / 跳过）。
- **重复调用**：不会重复打补丁。已经被 HNC 门控的方法（比如你的 Action 的 `Trigger`）也不会再补一次。
- **`GateSubclasses` 的范围**：对象是 baseType 自己和它的所有子类，只补"在这个类上声明、有方法体"的同名方法。范围是当时已加载的所有程序集。

## 例子

**自定义 Daemon：每个玩家只看到属于自己的内容**

```csharp
public class BountyDaemon : BaseDaemon
{
    [XMLStorage] public string Players;   // 作者在节点 XML 上写 <BountyDaemon Players="p2" ... />

    public override void draw(Rectangle bounds, SpriteBatch sb)
    {
        if (!HncScope.Allows(Players)) { DrawLocked(bounds, sb); return; }
        ...
    }
}
```

**自己解析的 XML 对象：读、登记、门控、存档**

```csharp
// 解析
var trap = new Trap(...);
HncScope.RegisterFrom(trap, rdr);          // <Trap players="p1" .../>

// PostLoad 里补一次门控：别人的 Trap 不会对你触发
HncScope.Gate(AccessTools.Method(typeof(Trap), nameof(Trap.Fire)));

// 存档
var e = new XElement("Trap", ...);
HncScope.GetScope(trap)?.WriteTo(e);
```

**命令：只允许特定角色使用**

```csharp
CommandManager.RegisterCommand("overclock", (os, args) =>
{
    if (!HncScope.Allows("p3")) { os.write("Only the engineer can do that."); return; }
    ...
});
```

## 注意

- **Scope 只决定"本机执不执行"，不负责同步结果。** 一个只有 p1 执行的动作改了共享节点，其他人要靠 HNC 的节点同步或 HNC.Sync 才能看到。见 [README.NodeSync.md](README.NodeSync.md) 和 [GUIDE.SyncForModAuthors.md](GUIDE.SyncForModAuthors.md)。
- **身份会变**：角色在开局时确定，组队位置在 `team` 提交后才有、解散后消失。不要在加载时把 `Allows` 的结果缓存下来，用的时候再问。
- **必须用普通构建**：`build.bat` 默认是单 dll 模式，`HncScope` 会编进插件里，第三方 mod 引用的独立 dll 绑不到它（`HncScope.Runtime` 一直是 null，`Allows` 永远为 true，不会报错）。要用 `build.bat normal`。HNC.Sync 和 ChatBus 同理。

## 代码位置

| 位置 | 内容 |
|---|---|
| `HNC.Sync.Abstractions/HncScope.cs` | 公开 API：`HncScope`、`ScopeTag`、`IHncScopeRuntime` |
| `Shared/Scope/ScopeHost.cs` | 宿主实现（两个插件共用）；外部程序集的 Condition / Goal / Action 门控 |
| `ClientPlugin/ClientPluginMain.cs`、`ServerPlugin/ServerPlugin.cs` | `Load()` 里设置 `HncScope.Runtime`，接上各自的 ScopeManager 和身份 |

## 相关文档

- [Scope 与支线身份](README.ScopeSystem.md)
- [HNC.Sync 接入指南](GUIDE.SyncForModAuthors.md)
