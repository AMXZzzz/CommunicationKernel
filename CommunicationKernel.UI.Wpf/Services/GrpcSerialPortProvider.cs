#nullable disable

// -----------------------------------------------------------------------------
// 文件: Services/GrpcSerialPortProvider.cs
// 层级: UI 层 — WPF 服务实现
// 作用: 通过 gRPC 向 Hosting.App 查询其所在机器上的串口，供设备编辑面板下拉框使用。
// -----------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Threading;
using System.Linq;
using System.Threading.Tasks;
using CommunicationKernel.Hosting.Sdk;
using CommunicationKernel.UI.Wpf.Domain.Interfaces;
using CommunicationKernel.UI.Wpf.Services.Logging;

namespace CommunicationKernel.UI.Wpf.Services
{
    /// <summary>
    /// <see cref="ISerialPortProvider"/> 的 gRPC 实现。
    /// </summary>
    /// <remarks>
    /// 刻意不做缓存：USB 转串口设备可以随时插拔，缓存会让操作员
    /// 插上线后仍然看不到新串口，只能重启上位机。
    /// 这个调用很轻（一次 5 秒截止时间的查询 RPC），每次打开面板拉一遍即可。
    /// </remarks>
    public sealed class GrpcSerialPortProvider : ISerialPortProvider
    {
        /// <summary>gRPC 客户端。串口清单来自<b>宿主机器</b>，不是本机。</summary>
        private readonly HostingClient _client;

        /// <summary>应用日志，可为 null。</summary>
        private readonly IAppLogger _log;

        /// <summary>构造。</summary>
        /// <param name="client">gRPC 客户端，不可为 null。</param>
        /// <param name="log">应用日志，可为 null。</param>
        /// <exception cref="ArgumentNullException"><paramref name="client"/> 为 null。</exception>
        public GrpcSerialPortProvider(HostingClient client, IAppLogger log = null)
        {
            // gRPC 客户端必填，串口清单一律来自宿主机器
            _client = client ?? throw new ArgumentNullException(nameof(client));
            _log    = log;
        }

        /// <inheritdoc />
        /// <remarks>
        /// 结果要记一条日志：客户端把 RPC 失败与「真的没有串口」<b>都降级成空列表</b>，
        /// 界面拿到的是同一个结果，说不出是哪一种。现场配不出串口设备时，
        /// 这条日志是唯一能区分「引擎那台机器上没插串口」和「这次查询根本没成功」的线索。
        /// </remarks>
        public async Task<IReadOnlyList<SerialPortDto>> GetPortsAsync(CancellationToken ct)
        {
            IReadOnlyList<SerialPortDto> ports =
                await _client.QuerySerialPortsAsync(ct).ConfigureAwait(false);

            if (ports.Count == 0)
                _log?.Warn("Device", "宿主返回的串口清单是空的（那台机器上没有串口，或这次查询没成功——"
                    + "查询失败时引擎侧会另有一条记录）");
            else
                _log?.Info("Device", "宿主串口: " + string.Join("、", ports.Select(p => p.PortName)));

            return ports;
        }
    }
}
