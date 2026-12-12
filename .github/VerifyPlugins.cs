#:property TargetFramework=net10.0
#:project ../CommunicationKernel.Hosting.Sdk/CommunicationKernel.Hosting.Sdk.csproj

using System.Xml.Linq;
using CommunicationKernel.Hosting.Grpc.V1;
using Grpc.Net.Client;

if (args.Length is < 1 or > 2)
    throw new ArgumentException("用法：VerifyPlugins.cs <宿主输出目录> [gRPC 地址]");

string root = Path.GetFullPath(args[0]);
string plugins = Path.Combine(root, "plugins");
var projects = XDocument.Load("CommunicationKernel.Hosting.App/build/PluginDeployment.targets")
    .Descendants("PluginProject").ToList();
if (projects.Count == 0) throw new InvalidDataException("交付清单中没有插件");

// 主方案中的产品插件都必须列入交付清单。漏掉整个条目时，构建产物与清单可能一起少。
var productPlugins = XDocument.Load("CommunicationKernel.slnx").Descendants("Project")
    .Select(project => Path.GetFileNameWithoutExtension((string)project.Attribute("Path")!))
    .Where(name => name.StartsWith("CommunicationKernel.Plugins.", StringComparison.Ordinal))
    .ToHashSet(StringComparer.Ordinal);
var declaredPlugins = projects.Select(project =>
    Path.GetFileNameWithoutExtension(((string)project.Attribute("Include")!).Replace('\\', '/'))).ToArray();
if (declaredPlugins.Length != productPlugins.Count || !productPlugins.SetEquals(declaredPlugins))
    throw new InvalidDataException($"主方案产品插件 [{string.Join(", ", productPlugins.Order())}] 与交付清单 [{string.Join(", ", declaredPlugins.Order())}] 不一致。");

var expectedProtocols = new HashSet<string>(StringComparer.Ordinal);
foreach (var project in projects) {
    string include = (string)project.Attribute("Include")!;
    string name = Path.GetFileNameWithoutExtension(include.Replace('\\', '/'));
    string dll = Path.Combine(plugins, name + ".dll");
    if (!File.Exists(dll)) throw new FileNotFoundException("缺少交付插件", dll);

    if (!name.Contains(".Protocol.", StringComparison.Ordinal)) continue;
    var ids = (string?)project.Attribute("ProtocolIds") ?? throw new InvalidDataException($"未声明 {name} 的协议 ID");
    foreach (string id in ids.Split(',', StringSplitOptions.TrimEntries)) {
        if (id.Length == 0 || !expectedProtocols.Add(id))
            throw new InvalidDataException($"{name} 的协议 ID 为空或重复：{id}");
    }
}

foreach (string contract in new[] { "Core.Abstractions", "Core.Protocol", "Core.Transport", "Plugin.Context" }) {
    string dll = $"CommunicationKernel.{contract}.dll";
    if (!File.Exists(Path.Combine(root, dll))) throw new FileNotFoundException("宿主缺少共享契约", dll);
    if (File.Exists(Path.Combine(plugins, dll))) throw new InvalidDataException($"共享契约出现在插件目录：{dll}");
}
Console.WriteLine($"{projects.Count} 个插件程序集及共享契约校验通过。");

if (args.Length == 2) {
    using var channel = GrpcChannel.ForAddress(args[1]);
    var client = new HostingApi.HostingApiClient(channel);
    var reply = await client.QueryProtocolsAsync(new QueryProtocolsRequest(), deadline: DateTime.UtcNow.AddSeconds(10));
    var actual = reply.Protocols.Select(protocol => protocol.ProtocolId).Order(StringComparer.Ordinal).ToArray();
    var expected = expectedProtocols.Order(StringComparer.Ordinal).ToArray();
    if (!actual.SequenceEqual(expected))
        throw new InvalidDataException($"QueryProtocols 与交付清单不符。预期 [{string.Join(", ", expected)}]，实得 [{string.Join(", ", actual)}]");
    Console.WriteLine($"QueryProtocols 返回 {actual.Length} 种协议：{string.Join(", ", actual)}");
}
