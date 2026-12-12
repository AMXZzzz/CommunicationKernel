namespace CommunicationKernel.Hosting.Sdk;

/// <summary>串口帧格式的显示与兼容转换。</summary>
public static class SerialFraming
{
    /// <summary>将串口校验位转换为配置下拉显示的标准名称。</summary>
    public static string NormalizeParity(string? value) => value?.Trim().ToUpperInvariant() switch
    {
        "EVEN" => "Even",
        "ODD" => "Odd",
        "MARK" => "Mark",
        "SPACE" => "Space",
        _ => "None"
    };

    /// <summary>将数值及旧配置的枚举名称转换为停止位数。</summary>
    public static string NormalizeStopBits(string? value) => value?.Trim().ToUpperInvariant() switch
    {
        "TWO" or "2" => "2",
        "ONEPOINTFIVE" or "1.5" => "1.5",
        _ => "1"
    };
}
