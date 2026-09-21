#nullable enable

// -----------------------------------------------------------------------------
// 文件: Services/ConfigQuarantine.cs
// 层级: UI 层 — WPF 服务
// 作用: 配置文件读不出来时，先挪去存档再以空配置继续，并把存档位置写进日志那句话里。
//
// 为什么四个配置库（设备 / 产线 / 变量 / 模板）都要走这里：
//   它们读失败时都「以空配置继续」——配置写坏不该让程序打不开。
//   可空配置的下一次保存会把原文件整个盖掉：现场手改 json 多敲一个逗号，
//   整份设备表就被一张空表替换，而日志里只有一行「载入失败」。
//   此前各库的注释都写着「损坏文件刻意留在磁盘上便于排查」，
//   但留住它的前提是之后不再保存——而人发现设备没了，第一件事就是重新添加一台。
// -----------------------------------------------------------------------------

using CommunicationKernel.Hosting.Sdk;

namespace CommunicationKernel.UI.Wpf.Services;

/// <summary>把读不出来的配置文件挪去存档。</summary>
internal static class ConfigQuarantine
{
    /// <summary>
    /// 挪走读失败的文件，返回一句可以直接接在错误日志后面的说明。
    /// </summary>
    /// <param name="path">读失败的配置文件。</param>
    /// <returns>形如「。原文件已存为 …，改好后改回原名即可恢复」；挪不动时说明后果。</returns>
    public static string MoveAside(string path)
    {
        string? backup = JsonFileStore.Quarantine(path);

        return backup != null
            ? "。原文件已存为 " + backup + "，改好后改回原名即可恢复"
            : "。原文件未能另存（可能被占用），之后的保存会覆盖它——请先手工备份 " + path;
    }
}
