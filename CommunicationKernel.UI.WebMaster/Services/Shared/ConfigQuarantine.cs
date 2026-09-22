// -----------------------------------------------------------------------------
// 文件: Services/Shared/ConfigQuarantine.cs
// 层级: UI 层 — Blazor Server
// 作用: 配置文件读不出来时，先挪去存档再以空配置继续，并把存档位置写进日志那句话里。
//
// 为什么设备 / 产线 / 变量 / 模板四个库都要走这里：
//   它们读失败时都「以空配置继续」——配置写坏不该让服务起不来。
//   可空配置的下一次保存会把原文件整个盖掉：现场手改 json 多敲一个逗号，
//   整份设备表就被一张空表替换，而日志里只有一行「载入失败」。
//   此前的注释写着「损坏文件保留在磁盘上便于排查」，但留住它的前提是之后不再保存——
//   而人发现设备没了，第一件事就是重新添加一台。
//
// 与 WPF 端 Services/ConfigQuarantine.cs 同一套规则，文件挪动本身在 Hosting.Sdk 的
// JsonFileStore.Quarantine 里，两端共用。
// -----------------------------------------------------------------------------

using CommunicationKernel.Hosting.Sdk;

namespace CommunicationKernel.UI.WebMaster.Services;

/// <summary>把读不出来的配置文件挪去存档。</summary>
internal static class ConfigQuarantine
{
    /// <summary>
    /// 挪走读失败的文件，返回一句可以直接接在错误日志后面的说明。
    /// </summary>
    /// <param name="path">读失败的配置文件。</param>
    /// <returns>形如「。原文件已存为 …，改好后改回原名即可恢复」；挪不动时说明后果。</returns>
    /// <remarks>
    /// 调用方必须<b>先</b>调它、把结果存进局部变量，再写日志——不要把它写进
    /// <c>logger?.Warn(...)</c> 的参数里：<c>?.</c> 在日志器为 null 时会连参数一起跳过，
    /// 文件就不会被挪走。
    /// </remarks>
    public static string MoveAside(string path)
    {
        string? backup = JsonFileStore.Quarantine(path);

        return backup is not null
            ? "。原文件已存为 " + backup + "，改好后改回原名即可恢复"
            : "。原文件未能另存（可能被占用），之后的保存会覆盖它——请先手工备份 " + path;
    }
}
