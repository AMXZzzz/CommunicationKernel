// 宿主控制接口的本地监听范围和跨机认证规则。测试使用内存请求。
using System.Net;
using System.Security.Cryptography.X509Certificates;
using CommunicationKernel.Hosting.App;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace CommunicationKernel.Tests.WebMaster;

[TestClass]
public sealed class GrpcControlAccessTests
{
    [TestMethod]
    [DataRow(5000, true, 5000, false, "", 200)]
    [DataRow(5000, true, 64000, true, "configured", 404)]
    [DataRow(5000, false, 5000, true, "configured", 404)]
    [DataRow(null, true, 5000, false, "", 200)]
    [DataRow(null, false, 5000, false, "configured", 401)]
    [DataRow(null, false, 5000, true, "", 401)]
    [DataRow(null, false, 5000, true, "incorrect", 401)]
    [DataRow(null, false, 5000, true, "configured", 200)]
    public async Task AdmissionUsesSocketAndConfiguredCredential(int? embedded, bool local, int port, bool tls, string token, int expected)
    {
        var http = new DefaultHttpContext();
        http.Connection.LocalPort = port;
        http.Connection.LocalIpAddress = local ? IPAddress.Loopback : IPAddress.Parse("192.0.2.1");
        http.Connection.RemoteIpAddress = local ? IPAddress.Loopback : IPAddress.Parse("192.0.2.2");
        http.Request.Scheme = "https";
        if (tls) http.Features.Set<ITlsConnectionFeature>(new TlsFeature());
        if (token.Length > 0) http.Request.Headers.Authorization = "Bearer " + token;
        bool called = false;
        await new GrpcControlAccess(embedded, "configured").DispatchAsync(http, _ => {
            called = true;
            return Task.CompletedTask;
        });
        Assert.AreEqual(expected, http.Response.StatusCode);
        Assert.AreEqual(expected == StatusCodes.Status200OK, called);
    }

    private sealed class TlsFeature : ITlsConnectionFeature
    {
        public X509Certificate2? ClientCertificate { get; set; }
        public Task<X509Certificate2?> GetClientCertificateAsync(CancellationToken token) => Task.FromResult(ClientCertificate);
    }
}
