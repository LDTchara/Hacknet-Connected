using System;

namespace HNC.NodeSync;

/// <summary>
/// 不跨机器同步的文件（文件事件 EVENT:FILE 的发送、接收和服务端的整盘同步都跳过）。
///
/// 原版延时动作的队列（DelayableActionSystem）放在名为 runtime 的目录里：
/// IRC 的 IRC/runtime、DHS 的 HomeBase/runtime、FastActionHost 的根目录 runtime。
/// 每台机器都在各自跑同一份剧情，队列各管各的：互相镜像会让延时动作被覆盖、重复或丢失；
/// 计时期间队列文件每帧都在变，两边来回发还会刷爆网络、导致断线。
/// HNC.Sync 的 Daemon 适配器同样排除了这个目录。
/// </summary>
internal static class LocalOnlyFiles
{
    public static bool Is(string? path)
    {
        if (string.IsNullOrEmpty(path)) return false;
        foreach (var seg in path!.Split('/', '\\'))
            if (seg.Equals("runtime", StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }
}
