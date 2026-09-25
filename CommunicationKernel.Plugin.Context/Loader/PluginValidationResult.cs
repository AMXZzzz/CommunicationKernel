// -----------------------------------------------------------------------------
// 文件: PluginValidationResult.cs
// 层级: Plugin.Context / Loader
// 作用: 表示单个插件程序集在“发现/校验”阶段的结果。
// 说明:
// - IsValid=true 表示可参与加载。
// - ErrorCode/Message 用于诊断失败原因。
// - Descriptor 在校验成功或部分失败（如版本不匹配）时可携带上下文。
// -----------------------------------------------------------------------------

using CommunicationKernel.Core.Abstractions.Errors;
using CommunicationKernel.Plugin.Context.Abstractions;

namespace CommunicationKernel.Plugin.Context;

/// <summary>
/// -----------------------------------------------------------------------------
/// 文件: PluginValidationResult.cs
/// 层级: Plugin.Context / Loader
/// 作用: 表示单个插件程序集在“发现/校验”阶段的结果。
/// 说明:
/// - IsValid=true 表示可参与加载。
/// - ErrorCode/Message 用于诊断失败原因。
/// - Descriptor 在校验成功或部分失败（如版本不匹配）时可携带上下文。
/// -----------------------------------------------------------------------------
/// </summary>
/// <remarks>
/// 属于一个设计过、但从未实现的「插件校验阶段」：没有任何 API 返回或接收它，
/// 与 KernelErrorCode 的 400–403 是同一批残留。引擎库对外发布，先标 Obsolete，2.0 移除。
/// </remarks>
[Obsolete("插件校验阶段从未实现，没有任何 API 返回或接收此类型；将在 2.0 移除。")]
public sealed class PluginValidationResult {
    /// <summary>
    /// 被校验的插件程序集路径。
    /// </summary>
    public required string AssemblyPath { get; init; }

    /// <summary>
    /// 校验是否通过。
    /// </summary>
    public bool IsValid { get; init; }

    /// <summary>
    /// 失败或状态对应的统一内核错误码。
    /// </summary>
    public KernelErrorCode ErrorCode { get; init; }

    /// <summary>
    /// 人类可读的校验消息。
    /// </summary>
    public string Message { get; init; } = string.Empty;

    /// <summary>
    /// 校验过程提取到的插件描述信息。
    /// </summary>
    public PluginDescriptor? Descriptor { get; init; }
}
