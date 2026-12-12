using System.Net;
using CommunicationKernel.Core.Abstractions.Errors;
using CommunicationKernel.Core.Abstractions.Results;
using CommunicationKernel.Core.EngineRuntime;
using CommunicationKernel.Core.EngineRuntime.Models;
using CommunicationKernel.Core.Protocol.Abstractions;
using CommunicationKernel.Core.Transport.Abstractions;
using CommunicationKernel.Hosting.App;
using CommunicationKernel.Hosting.App.Services;
using CommunicationKernel.Hosting.Sdk;
using Grpc.Core;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace CommunicationKernel.Tests.WebMaster;

[TestClass]
public class SharedHostRouteTests
{
    [TestMethod]
    public async Task TwoClientsSharePauseAndFramingAcrossGrpc()
    {
        var dir = Directory.CreateTempSubdirectory();
        string path = Path.Combine(dir.FullName, "paused.json");
        try
        {
            var builder = WebApplication.CreateBuilder();
            builder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, 0, HostingComposition.ListenGrpc));
            builder.Configuration["EngineRuntime:PausedRoutesFile"] = path;
            HostingComposition.AddServices(builder.Services, builder.Configuration);
            var probe = new RecordingAssembly();
            builder.Services.AddSingleton<IRouteAssemblyService>(probe);
            await using var app = builder.Build();
            HostingComposition.MapEndpoints(app);
            await app.StartAsync();
            var address = app.Urls.Single();
            await using var operatorClient = new HostingClient(address);
            await using var background = new HostingClient(address);
            Assert.IsTrue((await operatorClient.PauseRouteAsync("PLC")).Success);
            CollectionAssert.AreEqual(new[] { "PLC" }, new RouteConnectionControl(path).PausedRoutes());
            var snapshot = await background.QueryRouteSnapshotAsync();
            Assert.IsEmpty(snapshot.Routes);
            CollectionAssert.AreEqual(new[] { "PLC" }, snapshot.PausedRouteIds.ToArray());

            var held = await background.RegisterRouteAsync("plc", "test", "Serial", "", 0, "1", "COM3", 19200);
            Assert.AreEqual("RoutePaused", held.ErrorCode);
            Assert.IsNull(probe.Command);

            await operatorClient.RegisterRouteAsync(new("Even", 7, "Two", ResumeManually: true),
                "PLC", "test", "Serial", "", 0, "1", "COM3", 19200);
            Assert.IsNotNull(probe.Command);
            Assert.AreEqual("Even", probe.Command.Parity);
            Assert.AreEqual(7, probe.Command.DataBits);
            Assert.AreEqual("Two", probe.Command.StopBits);
            Assert.IsEmpty((await background.QueryRouteSnapshotAsync()).PausedRouteIds);
            Assert.IsEmpty(new RouteConnectionControl(path).PausedRoutes());

            await app.StopAsync();
            await Assert.ThrowsExactlyAsync<RpcException>(() => background.QueryRoutesAsync());
        }
        finally { dir.Delete(recursive: true); }
    }

    [TestMethod]
    public async Task LegacyRemoveReplyConfirmsDisconnectOnly()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, 0, HostingComposition.ListenGrpc));
        await using var app = builder.Build();
        app.MapPost("/communicationkernel.hosting.v1.HostingApi/RemoveRoute", async (HttpContext http) =>
        {
            await http.Request.Body.CopyToAsync(Stream.Null);
            http.Response.ContentType = "application/grpc";
            http.Response.DeclareTrailer("grpc-status");
            // 旧 RemoveRouteResponse 只有 success=true。前五字节是 gRPC 帧头。
            await http.Response.Body.WriteAsync(new byte[] { 0, 0, 0, 0, 2, 8, 1 });
            http.Response.AppendTrailer("grpc-status", "0");
        });
        await app.StartAsync();
        await using var client = new HostingClient(app.Urls.Single());
        Assert.IsTrue((await client.RemoveRouteAsync("plc")).Success);
        var pause = await client.PauseRouteAsync("plc");
        Assert.IsFalse(pause.Success);
        Assert.AreEqual("LOCAL_PAUSE_ONLY", pause.ErrorCode);
        StringAssert.Contains(pause.ErrorMessage, "其他客户端仍可重连");
    }

    [TestMethod]
    public async Task PauseWaitsForInflightRegistrationAndBlocksTheNextOne()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var control = new RouteConnectionControl(Path.Combine(dir.FullName, "paused.json"));
            var finish = new TaskCompletionSource<OperationResult<string>>(TaskCreationOptions.RunContinuationsAsynchronously);
            var registration = control.RegisterAsync("one", false, () => finish.Task, default);
            var duplicate = await control.RegisterAsync("one", false, () => throw new InvalidOperationException(), default);
            Assert.AreEqual(KernelErrorCode.RouteRegistering, duplicate.ErrorCode);
            bool removed = false;
            var pause = control.RemoveAsync("one", true, () => { removed = true; return Task.FromResult(OperationResult.Ok); }, default);
            Assert.IsFalse(removed);
            finish.SetResult(OperationResult<string>.Ok("one"));
            await registration;
            Assert.IsTrue((await pause).Success);
            Assert.IsTrue(removed);
            var next = await control.RegisterAsync("one", false, () => throw new InvalidOperationException(), default);
            Assert.AreEqual(KernelErrorCode.RoutePaused, next.ErrorCode);
        }
        finally { dir.Delete(recursive: true); }
    }

    private sealed class RecordingAssembly : IRouteAssemblyService
    {
        public RegisterRouteCommand? Command { get; private set; }
        public Task<OperationResult<RouteAssemblyResult>> AssembleAsync(RegisterRouteCommand command, CancellationToken ct)
        {
            Command = command;
            return Task.FromResult(OperationResult<RouteAssemblyResult>.Fail("test device is offline", KernelErrorCode.Timeout));
        }

        public IReadOnlyList<ProtocolMetadata> GetAvailableProtocols() => [];
        public IReadOnlyList<SerialPortInfo> GetAvailableSerialPorts() => [];
    }
}
