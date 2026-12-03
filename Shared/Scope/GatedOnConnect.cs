using System;

namespace HNC.Scope.Gated;

/// <summary>
/// 带 scope 的 &lt;OnConnect&gt; 条件。
///
/// 其它原版条件的 scope 靠给 Check 打前置（ScopeGatePatches），但 SCOnConnect.Check 不行：
/// Pathfinder（5.3.0）用 ILManipulator 改写了它并重定向了跳转标签，再加前置会编出非法 IL
/// （"Bad label content in ILGenerator"）。所以读到带 scope 的 OnConnect 时换成这个子类，在这里判断 scope，
/// 再调用原方法（含 Pathfinder 的修正）。
///
/// 类型名必须也叫 SCOnConnect：Pathfinder 存档时用"类型名去掉 SC"当标签名、公开字段当属性
/// （SaveWriter.GetConditionSaveElement），写出来仍是 &lt;OnConnect target=… /&gt;。
/// 所以这里不能有任何公开字段（静态的也不行，GetFields 会把它写进存档），判断用的委托放在 OnConnectGate 里。
/// </summary>
public class SCOnConnect : global::Hacknet.SCOnConnect
{
    public override bool Check(object os_obj) => OnConnectGate.Allows(this) && base.Check(os_obj);

    /// <summary>复制一个原版 OnConnect（所有公开字段）</summary>
    public static SCOnConnect From(global::Hacknet.SCOnConnect src)
    {
        var copy = new SCOnConnect();
        foreach (var f in typeof(global::Hacknet.SCOnConnect).GetFields())
            if (!f.IsStatic && !f.IsInitOnly) f.SetValue(copy, f.GetValue(src));
        return copy;
    }
}

/// <summary>由各插件在 Load 时接上自己的 scope 判断（客户端 / 服务端主机各一套 ScopeManager）</summary>
public static class OnConnectGate
{
    public static Func<object, bool> Allows = _ => true;
}
