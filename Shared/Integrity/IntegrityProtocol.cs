using System;
using System.Collections.Generic;
using System.Text;

namespace HNC.Integrity;

// 扩展文件一致性检查协议：终端、ServerPlugin、ClientPlugin 共用。纯 C#。
//
// 服务端游戏 → 终端（开放大厅后，清单算好时）：EXT_MANIFEST:{b64 .ign 内容}:{b64 清单}
//     清单：每个文件一行 "{md5} {相对路径}"，按路径排序，'\n' 分隔；摘要 = 清单文本的 MD5。
// 客户端 → 终端（连上后、加入大厅前）：EXT_HELLO
// 终端 → 客户端：EXT_IGN:{b64 .ign 内容}     服务端的排除规则，客户端按它算自己的清单
//               EXT_WAIT                   服务端还没算好，稍后再问
//               EXT_OFF                    服务端没有提供清单（不检查）
// 客户端 → 终端：LOBBY_JOIN:{b64 账户名}::{摘要}   （掉线原地重连的 LOBBY_JOIN:…:resume 不检查）
// 摘要不一致时，终端 → 客户端：EXT_SERVER:{序号}:{总数}:{b64 片段}（服务端清单，分段）…，最后 EXT_MISMATCH
//     不加入大厅；客户端逐个文件比对后显示差异并断开。

internal static class IntegrityProtocol
{
    public const string Prefix = "EXT_";
    public const string Manifest = "EXT_MANIFEST:";
    public const string Hello = "EXT_HELLO";
    public const string Ign = "EXT_IGN:";
    public const string Wait = "EXT_WAIT";
    public const string Off = "EXT_OFF";
    public const string ServerPart = "EXT_SERVER:";
    public const string Mismatch = "EXT_MISMATCH";

    public const int ChunkSize = 50000;

    public static string ToB64(string s) => Convert.ToBase64String(Encoding.UTF8.GetBytes(s ?? ""));

    public static string FromB64(string s)
    {
        try { return Encoding.UTF8.GetString(Convert.FromBase64String(s)); }
        catch { return ""; }
    }

    /// <summary>把服务端清单切成 EXT_SERVER 片段</summary>
    public static List<string> EncodeServerParts(string manifest)
    {
        string b64 = ToB64(manifest);
        int total = Math.Max(1, (b64.Length + ChunkSize - 1) / ChunkSize);
        var list = new List<string>(total);
        for (int i = 0; i < total; i++)
        {
            int start = i * ChunkSize;
            int len = Math.Max(0, Math.Min(ChunkSize, b64.Length - start));
            list.Add($"{ServerPart}{i}:{total}:{b64.Substring(start, len)}");
        }
        return list;
    }
}
