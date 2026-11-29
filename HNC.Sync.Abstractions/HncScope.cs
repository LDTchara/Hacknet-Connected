using System;
using System.Collections.Generic;
using System.Reflection;
using System.Xml;
using System.Xml.Linq;

namespace HNC.Scope
{
    /// <summary>
    /// 一个对象的执行范围：players / group 两个属性，和 HNC 扩展 XML 里的写法完全一样。
    /// <list type="bullet">
    /// <item><c>players="p1"</c>（不带 group）：只有主线角色是 p1 的玩家。</item>
    /// <item><c>group="heist" players="1"</c>：只有在组队任务 heist 里分到 1 号位置的玩家。</item>
    /// <item><c>players="PUBLIC"</c> 或空：所有人（等于没有 scope）。</item>
    /// </list>
    /// </summary>
    public sealed class ScopeTag
    {
        public string Players { get; private set; }
        public string Group { get; private set; }

        public ScopeTag(string players, string group = null)
        {
            Players = (players ?? "").Trim();
            Group = (group ?? "").Trim();
        }

        public static readonly ScopeTag Public = new ScopeTag("PUBLIC");

        public bool IsPublic
        {
            get { return Players.Length == 0 || string.Equals(Players, "PUBLIC", StringComparison.OrdinalIgnoreCase); }
        }

        // ── 从 XML 读：没有 players 属性时返回 null（= 没有 scope） ──

        /// <summary>读当前元素的 players / group 属性。读完复位到元素上，不改变 reader 的位置。</summary>
        public static ScopeTag Read(XmlReader rdr)
        {
            if (rdr == null) return null;
            string players = null, group = null;
            if (rdr.MoveToAttribute("players")) players = rdr.Value;
            if (rdr.MoveToAttribute("group")) group = rdr.Value;
            rdr.MoveToElement();
            return players == null ? null : new ScopeTag(players, group);
        }

        public static ScopeTag Read(XElement e)
        {
            if (e == null) return null;
            var p = e.Attribute("players");
            if (p == null) return null;
            var g = e.Attribute("group");
            return new ScopeTag(p.Value, g != null ? g.Value : null);
        }

        /// <summary>属性字典，例如 Pathfinder 的 <c>ElementInfo.Attributes</c>。</summary>
        public static ScopeTag Read(IDictionary<string, string> attributes)
        {
            if (attributes == null) return null;
            string players, group;
            if (!attributes.TryGetValue("players", out players)) return null;
            attributes.TryGetValue("group", out group);
            return new ScopeTag(players, group);
        }

        // ── 写回存档 ──

        /// <summary>写进 XElement；PUBLIC 不写。</summary>
        public void WriteTo(XElement e)
        {
            if (e == null || IsPublic) return;
            e.SetAttributeValue("players", Players);
            e.SetAttributeValue("group", Group);
        }

        /// <summary>拼存档字符串用：<c> players="p1" group=""</c>（前面带空格；PUBLIC 返回空串）。</summary>
        public string ToAttributes()
        {
            if (IsPublic) return "";
            return " players=\"" + Escape(Players) + "\" group=\"" + Escape(Group) + "\"";
        }

        private static string Escape(string s)
        {
            return s.Replace("&", "&amp;").Replace("\"", "&quot;").Replace("<", "&lt;").Replace(">", "&gt;");
        }

        public override string ToString()
        {
            return IsPublic ? "PUBLIC" : Group.Length == 0 ? "players=" + Players : "group=" + Group + ", players=" + Players;
        }
    }

    /// <summary>宿主（ClientPlugin / ServerPlugin）提供的实现。mod 不需要实现它。</summary>
    public interface IHncScopeRuntime
    {
        /// <summary>本机的主线角色（p1 / p2 …）；服务端主机是它自己选的角色。</summary>
        string MyRole { get; }

        /// <summary>本机在组队任务 group 里的位置；没参加返回 null。</summary>
        string MySlot(string group);

        /// <summary>本机参加的所有组队任务：group → 位置。</summary>
        IDictionary<string, string> MySlots();

        bool Allows(ScopeTag tag);

        void Register(object item, ScopeTag tag);
        ScopeTag GetScope(object item);
        void Unregister(object item);

        bool Gate(MethodBase method);
        int GateSubclasses(Type baseType, string methodName, Type[] parameterTypes);
    }

    /// <summary>
    /// HNC 的 Scope 通用层：让自定义 mod 也能用 players / group 决定"谁执行"。
    /// <para>
    /// Runtime 为 null（单机 / 没装 HNC）时：<see cref="Allows(ScopeTag)"/> 永远是 true，
    /// 注册和门控都是空操作，mod 照常单机运行。
    /// </para>
    /// HNC 已经自动处理的不用再管：原版 / Pathfinder 的 Action、Condition、Goal，
    /// 以及在 Pathfinder 注册的自定义 Action、Condition、Goal（XML 上直接写 players / group 就行）。
    /// </summary>
    public static class HncScope
    {
        public static IHncScopeRuntime Runtime { get; set; }

        /// <summary>装了 HNC 且 Scope 层可用。</summary>
        public static bool IsAvailable { get { return Runtime != null; } }

        public static string MyRole { get { return Runtime != null ? Runtime.MyRole ?? "" : ""; } }

        public static string MySlot(string group)
        {
            return Runtime != null && !string.IsNullOrEmpty(group) ? Runtime.MySlot(group) : null;
        }

        public static IDictionary<string, string> MySlots()
        {
            return Runtime != null ? Runtime.MySlots() : new Dictionary<string, string>();
        }

        // ── 判断 ──

        /// <summary>这个范围包含本机吗？null / PUBLIC → true。</summary>
        public static bool Allows(ScopeTag tag)
        {
            if (tag == null || tag.IsPublic || Runtime == null) return true;
            return Runtime.Allows(tag);
        }

        public static bool Allows(string players, string group = null)
        {
            return Allows(new ScopeTag(players, group));
        }

        /// <summary>按对象登记的范围判断；没登记过 → true。</summary>
        public static bool AllowsItem(object item)
        {
            return Allows(GetScope(item));
        }

        // ── 给对象登记范围 ──

        /// <summary>给对象登记范围（弱引用，对象被回收后自动清掉）。tag 为 null / PUBLIC 时清除登记。</summary>
        public static void Register(object item, ScopeTag tag)
        {
            if (Runtime == null || item == null) return;
            if (tag == null || tag.IsPublic) Runtime.Unregister(item);
            else Runtime.Register(item, tag);
        }

        public static void Register(object item, string players, string group = null)
        {
            Register(item, new ScopeTag(players, group));
        }

        /// <summary>从 XML 读属性并登记：反序列化自定义对象时一行搞定。返回读到的范围（可能为 null）。</summary>
        public static ScopeTag RegisterFrom(object item, XmlReader rdr)
        {
            var tag = ScopeTag.Read(rdr);
            if (tag != null) Register(item, tag);
            return tag;
        }

        public static ScopeTag RegisterFrom(object item, XElement e)
        {
            var tag = ScopeTag.Read(e);
            if (tag != null) Register(item, tag);
            return tag;
        }

        /// <summary>对象登记的范围；没登记过返回 null。HNC 自动登记的 Action / Condition / Goal 也能查到。</summary>
        public static ScopeTag GetScope(object item)
        {
            return Runtime != null && item != null ? Runtime.GetScope(item) : null;
        }

        public static void Unregister(object item)
        {
            if (Runtime != null && item != null) Runtime.Unregister(item);
        }

        // ── 门控 ──

        /// <summary>
        /// 给一个实例方法加门控：调用时如果实例登记的范围不包含本机，就跳过原方法（返回值为默认值）。
        /// 没登记范围的实例照常执行。静态方法不支持。重复调用不会重复打补丁。返回是否生效。
        /// </summary>
        public static bool Gate(MethodBase method)
        {
            return Runtime != null && method != null && Runtime.Gate(method);
        }

        /// <summary>
        /// 给所有已加载程序集里 baseType 的子类（含 baseType 自己）上声明的同名方法加门控，
        /// 例如你的 mod 定义的一整类 Daemon / Exe。要在 PostLoad 之后调用（其它 mod 都已加载）。返回打了几个。
        /// </summary>
        public static int GateSubclasses(Type baseType, string methodName, params Type[] parameterTypes)
        {
            if (Runtime == null || baseType == null || string.IsNullOrEmpty(methodName)) return 0;
            return Runtime.GateSubclasses(baseType, methodName, parameterTypes ?? Type.EmptyTypes);
        }
    }
}
