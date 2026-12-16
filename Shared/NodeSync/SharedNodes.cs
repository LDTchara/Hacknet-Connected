using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Xml.Linq;
using Hacknet;
using Hacknet.Extensions;
using HarmonyLib;
using Pathfinder.Port;

namespace HNC.NodeSync;

/// <summary>节点哪些项全局共享</summary>
internal sealed class SharedFlags
{
    public bool Ports;
    public bool Proxy;
    public bool Firewall;

    public bool Any => Ports || Proxy || Firewall;
}

/// <summary>
/// 共享节点配置：扫描扩展 Nodes 目录里所有 &lt;Computer&gt;，找带 &lt;HNCShared .../&gt; 的。
///
///   &lt;Computer id="bankMain" …&gt;
///     &lt;HNCShared /&gt;                                         端口、代理、防火墙全部共享
///     &lt;HNCShared ports="true" proxy="false" firewall="true" /&gt;   只共享部分（没写的属性 = true）
///   &lt;/Computer&gt;
///
/// 为什么扫描文件而不是在加载节点时读：读档时电脑是从存档恢复的，不会再读节点 XML 里的这个标签。
/// 扫描文件对新游戏和旧存档结果一样；作者改了节点文件，旧存档也生效。
/// 限制：只认 Nodes 目录下文件里的节点；用动作动态添加的节点不认。
/// Pathfinder 遇到不认识的 &lt;Computer&gt; 子元素会直接忽略，所以这个标签不需要注册。
/// </summary>
internal static class SharedNodeConfig
{
    private static Dictionary<string, SharedFlags>? _cache;
    private static string _cacheFolder = "";

    /// <summary>节点 id（Computer 的 id）→ 共享项</summary>
    public static Dictionary<string, SharedFlags> Get()
    {
        string folder = ExtensionLoader.ActiveExtensionInfo?.GetFullFolderPath() ?? "";
        if (_cache != null && folder == _cacheFolder) return _cache;

        _cacheFolder = folder;
        _cache = new Dictionary<string, SharedFlags>(StringComparer.Ordinal);
        string nodes = Path.Combine(folder, "Nodes");
        if (folder.Length == 0 || !Directory.Exists(nodes)) return _cache;

        foreach (var file in Directory.GetFiles(nodes, "*.xml", SearchOption.AllDirectories))
        {
            try
            {
                var root = XDocument.Load(file).Root;
                if (root == null || !root.Name.LocalName.Equals("Computer", StringComparison.OrdinalIgnoreCase)) continue;
                var tag = root.Elements().FirstOrDefault(e => e.Name.LocalName.Equals("HNCShared", StringComparison.OrdinalIgnoreCase));
                string? id = (string?)root.Attribute("id");
                if (tag == null || string.IsNullOrEmpty(id)) continue;

                var flags = new SharedFlags
                {
                    Ports = Flag(tag, "ports"),
                    Proxy = Flag(tag, "proxy"),
                    Firewall = Flag(tag, "firewall")
                };
                if (flags.Any) _cache[id!] = flags;
            }
            catch
            {
                // 节点文件不是合法 XML（Hacknet 本身也宽松）：跳过，不影响加载
            }
        }
        Console.WriteLine($"[NodeSync] 共享节点 {_cache.Count} 个" +
                          (_cache.Count > 0 ? ": " + string.Join(", ", _cache.Keys) : ""));
        return _cache;
    }

    public static void Invalidate() => _cache = null;

    private static bool Flag(XElement tag, string name)
    {
        var v = (string?)tag.Attribute(name);
        if (v == null) return true;
        v = v.Trim();
        return !(v.Equals("false", StringComparison.OrdinalIgnoreCase) || v == "0" || v.Equals("no", StringComparison.OrdinalIgnoreCase));
    }
}

/// <summary>共享节点的状态：编码 / 解码 / 应用，以及几个游戏对象的小工具</summary>
internal static class NodeState
{
    /// <summary>Firewall.analysisPasses 是私有字段</summary>
    private static readonly AccessTools.FieldRef<Firewall, int> PassesRef =
        AccessTools.FieldRefAccess<Firewall, int>("analysisPasses");

    public static int GetPasses(Firewall fw) => PassesRef(fw);
    public static void SetPasses(Firewall fw, int value) => PassesRef(fw) = value;

    public static Computer? Find(OS os, string id, string? ip = null)
    {
        var nodes = os.netMap?.nodes;
        if (nodes == null) return null;
        return nodes.FirstOrDefault(c => c.idName == id)
            ?? (string.IsNullOrEmpty(ip) ? null : nodes.FirstOrDefault(c => c.ip == ip));
    }

    public static HashSet<string> OpenPorts(Computer c) =>
        new HashSet<string>(c.GetPortStateDict().Where(port => port.Value.Cracked).Select(port => port.Key),
            StringComparer.Ordinal);

    public static string EncodePorts(IEnumerable<string> protocols) =>
        string.Join(";", protocols.OrderBy(protocol => protocol, StringComparer.Ordinal).Select(NodeProtocol.ToB64));

    public static HashSet<string> DecodePorts(string data) =>
        new HashSet<string>(data.Split(';').Select(NodeProtocol.FromB64).Where(protocol => protocol.Length > 0),
            StringComparer.Ordinal);

    /// <summary>NODE_STATE:{b64 id}:{已开端口的 b64 协议列表}:{分析次数}:{已破解}:{代理剩余}:{代理开启}:{共享管理员}</summary>
    public static string Encode(string id, Computer c, bool sharedAdmin)
    {
        var fw = c.firewall;
        return NodeProtocol.State + string.Join(":",
            NodeProtocol.ToB64(id),
            EncodePorts(OpenPorts(c)),
            fw != null ? GetPasses(fw).ToString(CultureInfo.InvariantCulture) : "-1",
            fw?.solved == true ? "1" : "0",
            c.proxyOverloadTicks.ToString("R", CultureInfo.InvariantCulture),
            c.proxyActive ? "1" : "0",
            sharedAdmin ? "1" : "0");
    }

    public sealed class Decoded
    {
        public string Id = "";
        public HashSet<string> Ports = new(StringComparer.Ordinal);
        public int Passes = -1;
        public bool Solved;
        public float Ticks;
        public bool ProxyActive;
        public bool SharedAdmin;
    }

    public static Decoded? Decode(string msg)
    {
        if (!msg.StartsWith(NodeProtocol.State, StringComparison.Ordinal)) return null;
        var p = msg.Substring(NodeProtocol.State.Length).Split(':');
        if (p.Length < 6) return null;
        var d = new Decoded { Id = NodeProtocol.FromB64(p[0]), Ports = DecodePorts(p[1]) };
        int.TryParse(p[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out d.Passes);
        d.Solved = p[3] == "1";
        float.TryParse(p[4], NumberStyles.Float, CultureInfo.InvariantCulture, out d.Ticks);
        d.ProxyActive = p[5] == "1";
        d.SharedAdmin = p.Length > 6 && p[6] == "1";
        return d;
    }

    /// <summary>把权威状态写到本机电脑上（只写共享的项）</summary>
    public static void Apply(Computer c, SharedFlags flags, Decoded s)
    {
        if (flags.Ports)
            foreach (var port in c.GetPortStateDict())
                port.Value.Cracked = s.Ports.Contains(port.Key);
        if (flags.Firewall && c.firewall != null && s.Passes >= 0)
        {
            SetPasses(c.firewall, s.Passes);
            c.firewall.solved = s.Solved;
        }
        if (flags.Proxy && c.hasProxy)
        {
            c.proxyOverloadTicks = s.Ticks;
            c.proxyActive = s.ProxyActive;
        }
    }
}

/// <summary>
/// 分享破解进度（share 命令）的两端共用逻辑：组装"我在这个节点上已破解了什么"，以及把收到的分享应用到本机。
/// 节点总会分享。共享节点上已自动同步的项不会作为额外进展分享。
///
/// 载荷：{b64 节点id}:{b64 IP}:{打开的 b64 端口协议;分隔}:{代理已打掉 0/1}:{防火墙已破 0/1}
/// </summary>
internal static class NodeShare
{
    public static void Command(OS os, string[] args, bool connected, IReadOnlyDictionary<int, string> players,
        int localId, Action<string> send)
    {
        bool list = args.Length == 2 && args[1].Equals("list", StringComparison.OrdinalIgnoreCase);
        if (!list && args.Length is not (4 or 5))
        {
            WriteError(os, "请填写节点、接收人和分享类型。");
            return;
        }

        if (!connected)
        {
            WriteError(os, "未连接到联机服务器。");
            return;
        }

        if (list)
        {
            os.write("[分享] 在线玩家");
            if (localId == 0) os.write("  [0] Server（你）");
            foreach (var player in players.OrderBy(player => player.Key))
                os.write($"  [{player.Key}] {player.Value}{(player.Key == localId ? "（你）" : "")}");
            return;
        }

        string kind = args[3].ToLowerInvariant();
        if (kind is not ("node" or "all" or "ports" or "port" or "proxy" or "firewall" or "fw"))
        {
            WriteError(os, $"未知的分享类型：{args[3]}。");
            return;
        }

        int? portNumber = null;
        if (args.Length == 5)
        {
            if (kind is not ("ports" or "port") ||
                !int.TryParse(args[4], NumberStyles.None, CultureInfo.InvariantCulture, out int port))
            {
                WriteError(os, "只有 ports 可以再指定一个数字端口号。");
                return;
            }
            portNumber = port;
        }

        bool current = args[1] == "`";
        var node = current ? os.connectedComp : FindDiscovered(os, args[1]);
        if (node == null)
        {
            WriteError(os, current ? "当前没有连接到节点。" : $"找不到已发现的节点 {args[1]}。");
            return;
        }

        var payload = BuildPayload(node, kind, portNumber);
        if (payload == null)
        {
            WriteError(os, $"当前节点没有已打开的 {portNumber} 号端口。");
            return;
        }

        send($"{NodeProtocol.Share}{NodeProtocol.ToB64(args[2])}:{payload}");
    }

    private static void WriteError(OS os, string message)
    {
        os.write("[分享] " + message);
        os.write(NodeProtocol.ShareUsage);
        os.write(NodeProtocol.ShareListUsage);
    }

    private static Computer? FindDiscovered(OS os, string token)
    {
        var c = NodeState.Find(os, token, token);
        if (c == null) return null;
        int idx = os.netMap.nodes.IndexOf(c);
        return os.netMap.visibleNodes.Contains(idx) ? c : null;
    }

    /// <summary>组装节点和已选进度。显式指定的端口未开启时返回 null。</summary>
    private static string? BuildPayload(Computer c, string what, int? portNumber)
    {
        bool wantPorts = what is "all" or "ports" or "port";
        bool wantProxy = what is "all" or "proxy";
        bool wantFw = what is "all" or "firewall" or "fw";

        SharedNodeConfig.Get().TryGetValue(c.idName, out var shared);

        var ports = new HashSet<string>(StringComparer.Ordinal);
        if (wantPorts && (shared?.Ports != true || portNumber.HasValue))
        {
            ports.UnionWith(c.GetPortStateDict().Where(p => p.Value.Cracked &&
                (!portNumber.HasValue || p.Value.PortNumber == portNumber.Value)).Select(p => p.Key));
            if (portNumber.HasValue && ports.Count == 0) return null;
            if (shared?.Ports == true) ports.Clear();
        }
        bool proxyDown = wantProxy && shared?.Proxy != true && c.hasProxy && !c.proxyActive;
        bool fwSolved = wantFw && shared?.Firewall != true && c.firewall?.solved == true;

        return string.Join(":",
            NodeProtocol.ToB64(c.idName), NodeProtocol.ToB64(c.ip),
            NodeState.EncodePorts(ports), proxyDown ? "1" : "0", fwSolved ? "1" : "0");
    }

    /// <summary>
    /// 应用收到的分享（NODE_SHARED 去掉前缀后的部分：{发送者id}:{b64 名}:{载荷}），
    /// 让节点出现在地图上，并在游戏终端提示收到的节点或破解进度。
    /// </summary>
    public static bool Receive(OS os, string sharedPayload)
    {
        var p = sharedPayload.Split(':');
        if (p.Length < 7) return false;

        string from = NodeProtocol.FromB64(p[1]);
        var c = NodeState.Find(os, NodeProtocol.FromB64(p[2]), NodeProtocol.FromB64(p[3]));
        if (c == null) return false;
        SharedNodeConfig.Get().TryGetValue(c.idName, out var shared);

        var got = new List<string>();
        if (shared?.Ports != true)
        {
            var ports = c.GetPortStateDict();
            var received = new List<int>();
            foreach (string protocol in NodeState.DecodePorts(p[4]))
            {
                if (!ports.TryGetValue(protocol, out var port)) continue;
                port.Cracked = true;
                received.Add(port.PortNumber);
            }
            if (received.Count > 0) got.Add("端口 " + string.Join(",", received));
        }
        if (shared?.Proxy != true && p[5] == "1" && c.hasProxy)
        {
            c.proxyOverloadTicks = 0f;
            c.proxyActive = false;
            got.Add("代理");
        }
        if (shared?.Firewall != true && p[6] == "1" && c.firewall != null)
        {
            c.firewall.solved = true;
            got.Add("防火墙");
        }
        os.netMap.discoverNode(c);
        os.write(got.Count == 0
            ? $"[分享] {from} 分享了节点 {c.name} ({c.ip})。"
            : $"[分享] {from} 分享了 {c.name} ({c.ip}) 的破解进度：{string.Join("、", got)}");
        return true;
    }
}

/// <summary>调试命令 fh 在共享节点上也完成已配置为共享的项目，随后走普通进展同步。</summary>
[HarmonyPatch(typeof(Programs), nameof(Programs.fastHack))]
internal static class SharedNodeFastHackPatch
{
    private static void Postfix(OS os)
    {
        var c = os.connectedComp;
        if (!OS.DEBUG_COMMANDS || c == null || !SharedNodeConfig.Get().TryGetValue(c.idName, out var flags))
            return;

        SharedPortHack.KeepLocalAdmin(c);
        if (flags.Ports)
            foreach (var port in c.GetPortStateDict().Values)
                port.Cracked = true;
        if (flags.Firewall && c.firewall != null)
            c.firewall.solved = true;
        if (flags.Proxy && c.hasProxy)
        {
            c.proxyOverloadTicks = 0f;
            c.proxyActive = false;
        }
    }
}
