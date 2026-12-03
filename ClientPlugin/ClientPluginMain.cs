using BepInEx;
using BepInEx.Hacknet;
using ClientPlugin.Listing;
using Hacknet;
using HarmonyLib;

namespace ClientPlugin;

[BepInPlugin(ModGUID, ModName, ModVer)]
public class ClientPluginMain : HacknetPlugin
{
    public const string ModGUID = "com.ClientPlugin.AP";
    public const string ModName = "ClientPlugin";
    public const string ModVer = "1.0.0";

    /// <summary>游戏根目录</summary>
    public static string EnvPath => Environment.CurrentDirectory;

    // ── 选择状态（GUI 层传递） ──
    public static AvailableServer? SelectedServer;
    public static ClientAccountStructure? SelectedAccount;
    
    // ── 角色选择配置 ──
    /// <summary>
    /// 客户端当前选择的角色标识（如 "p1"、"p2"、"p3"）。
    /// 对应 Players-Cli.xml 中 Globle SelectedName 的值，
    /// 由角色选择界面设定，并通过 PlayerDataManager 持久化。
    /// </summary>
    public static string? SelectPlayerConfig = null;

    // ── 世界种子 ──
    /// <summary>从服务端接收的世界种子（由 EventReceiver 设置）</summary>
    public static int? WorldSeed = null;

    /// <summary>服务端 Utils.random 的完整内部状态，用于精确恢复而非 ReSeed</summary>
    public static string? RandomState = null;

    /// <summary>服务端的 _childSeedCounter，确保 new Random() 子种子分配一致</summary>
    public static int ChildSeedCounter = 0;

    /// <summary>服务端的 GlobalIpCounter，对齐 NetworkMap.generateRandomIP()</summary>
    public static int IpCounter = 0;

    /// <summary>从服务端接收的存档文件原始字节，GameLauncher 会用到</summary>
    public static byte[]? PendingSaveFile = null;

    /// <summary>存档文件分块接收：{seq → base64部分}</summary>
    public static Dictionary<int, string>? PendingSaveChunks = null;
    public static int PendingSaveTotal = 0;
    public static string? PendingSaveFileB64 = null;

    /// <summary>存档文件是否已完整接收，GameLauncher 等待此标志</summary>
    public static volatile bool IsSaveFileReady = false;

    /// <summary>服务端是否有该玩家的存档（HELLO 握手时由 HAS_SAVE/NO_SAVE 设置）</summary>
    public static volatile bool HasServerSave = false;

    /// <summary>服务端在握手时明确回复了 NO_SAVE（区别于"还没收到回复"）</summary>
    public static volatile bool ServerReportedNoSave = false;

    private static Harmony? _harmony;

    // 必须先于任何 HNC.Sync 类型的加载（PatchAll 会枚举程序集里所有类型，其中 ClientSync 引用了 HNC.Sync）
    static ClientPluginMain()
    {
        HncAssemblyResolver.Install(typeof(ClientPluginMain).Assembly);
    }

    public override bool Load()
    {
        // 整个进程只加载一次：Pathfinder 再次进入扩展时不再重新加载这个插件（见 PluginKeepAlive）
        ServerClientEventsMod.Events.PluginKeepAlive.Keep(this, ModGUID);
        _harmony = new Harmony(ModGUID);
        // 单 dll 合并构建时，ServerClientEventsMod 的 Load 也会 PatchAll 同一个程序集；这里去重
        ServerClientEventsMod.Events.HarmonyPatchOnce.PatchAll(_harmony, typeof(ClientPluginMain).Assembly);
        // 原版动作 / 条件 / 任务目标的 scope 门控：逐个方法打，个别打不上不影响其余
        ScopeGatePatches.Apply(_harmony);
        HNC.Scope.Gated.OnConnectGate.Allows = ScopeGatePatches.ScopeGatePrefix;

        // Scope 通用层：其他 mod 通过 HNC.Scope.HncScope 使用（和剧情对象走同一套门控）
        HNC.Scope.HncScope.Runtime = new HNC.Scope.ScopeHost(_harmony,
            typeof(ScopeGatePatches).GetMethod(nameof(ScopeGatePatches.ScopeGatePrefix))!)
        {
            Role = () => SelectPlayerConfig ?? "",
            Slots = () => ScopePatches.MyPrivateIdentities,
            Get = o => ScopeManager.GetScope(o) is { } s ? new HNC.Scope.ScopeTag(s.Players, s.Group) : null,
            Put = (o, t) => ScopeManager.Register(o, new ScopeInfo { Players = t.Players, Group = t.Group }),
            Remove = ScopeManager.Remove,
        };

        // 加载配置
        ClientProfileStorage.Load();

        // HNC.Sync：尽早创建引擎，其他 mod 在 PostLoad 里就能看到 HncSync.Runtime
        ClientSync.Init();

        Console.WriteLine($"[ClientPlugin] Loaded. EnvPath={EnvPath}");
        return true;
    }

    /// <summary>
    /// PostLoad 在所有插件的 Load() 执行完毕后调用。
    /// 尝试修复已存在的 static Random 字段。
    /// 注意：此时种子可能还没从服务端收到，
    /// FixAllStaticRandomFields 会判断 IsInitialized，未就绪则延迟。
    /// </summary>
    /// <summary>
    /// 不卸载：基类的 Unload 会触发 Pathfinder 的卸载事件，删掉本程序集注册的命令、动作和事件处理器，
    /// 而 HNC 的退回大厅 / 回档流程会退出游戏却不重新加载插件。见 PluginKeepAlive。
    /// </summary>
    public override bool Unload() => true;

    private static bool _postLoaded;

    public override void PostLoad()
    {
        // Pathfinder 每次进入扩展都会对所有插件再调用一次 PostLoad。命令、动作、补丁只做一次；
        // 只有外部门控要重跑：别的扩展插件会被重新加载成新的程序集，新类型需要补门控（已补过的会跳过）
        if (_postLoaded)
        {
            if (_harmony != null) ScopeGatePatches.PatchExternalGates(_harmony);
            return;
        }
        _postLoaded = true;

        // 注册命令
        SendMailCommand.Register();
        PlayerMail.Setup();
        ClientTeams.RegisterCommand();
        ClientNodeSync.RegisterCommand();
        HNC.IrcChat.IrcChatFeature.Register();
        HNC.RemovableTags.RemovableTagsFeature.Register();

        // Sequencer 的 scope 配置：主线角色 + 组队任务里的位置
        HNC.Sequencer.SequencerScope.MyRole = () => (ClientPluginMain.SelectPlayerConfig ?? ClientPhases.Role).Trim().TrimEnd(';');
        HNC.Sequencer.SequencerScope.MySlot = g => ScopePatches.MyPrivateIdentities.TryGetValue(g, out var slot) ? slot : null;
        HNC.Players.IpPlaceholders.NodeOfRole = PlayerNodeManager.GetNodeForPlayer;
        HNC.Players.IpPlaceholders.DeriveIp = node => WorldSeedSync.IsInitialized ? PlayerNodeManager.DeriveNodeIp(WorldSeedSync.MasterSeed, node) : null;
        HNC.Sequencer.SequencerScope.MyPlayerId = () => ClientNetworkManager.PlayerId;
        HNC.Sequencer.SequencerScope.IsHost = () => false;
        // 快照：存档读出来分段上传给终端
        HNC.Sequencer.SequencerScope.ReadSave = os => SaveStamps.ReadSave(os.SaveGameUserName);
        HNC.Sequencer.SequencerScope.SubmitSnapshot = (id, data) =>
        {
            foreach (var m in HNC.Sequencer.SequencerProtocol.EncodeSnapChunks(id, data)) ClientNetworkManager.Send(m);
            Console.WriteLine($"[Sequencer] 已上传快照存档（{data.Length} 字节）");
        };
        // 回档：退出游戏回到准备大厅；重新开局时终端会强制发快照存档（HAS_SAVE …:force）
        HNC.Sequencer.SequencerScope.OnRestore = () =>
        {
            HNC.Pause.HncPause.ClearAll();
            HNC.Pause.HncPause.HostHint = "";
            Console.WriteLine("[Sequencer] 从快照回档：回到准备大厅");
            HNC.Teams.TeamPlayer.ResetIdentities();
            ScopePatches.MyPrivateIdentities.Clear();
            if (ClientLobby.Active) ClientLobby.RejoinForRestore();   // 还在大厅界面
            else ClientLobby.ReturnToLobby();
        };
        HNC.Sequencer.SequencerScope.RegisterActions();

        // P0-1：此时所有插件已加载，给 PF/第三方程序集里的 Condition 补 scope 门控
        if (_harmony != null)
        {
            ScopeGatePatches.PatchExternalGates(_harmony);
            ScopeFactionPatches.Apply(_harmony);
            // 全局 flag：标记剧情执行入口（此时其它 mod 的动作类型都已加载）
            ClientFlags.Setup(_harmony);
        }

        Console.WriteLine("[ClientPlugin.PostLoad] Checking static Random fields...");
        WorldSeedSync.FixAllStaticRandomFields();
    }
}
