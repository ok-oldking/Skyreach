using System.Net;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Logging;
using Skyreach.Core.Chat;

namespace Skyreach.Tests;

public sealed class ObsScaleFilterTests : IDisposable
{
    private readonly string _config = Path.GetTempFileName();
    public void Dispose() => File.Delete(_config);

    [Fact]
    public async Task DisabledOrInvalidRequestsDoNotAct()
    {
        File.WriteAllText(_config, """{"server_enabled":false,"server_password":"private"}""");
        foreach (var filter in new[] { "lanczos", "invalid" })
        {
            var result = await ObsScaleFilter.RunAsync(JsonSerializer.SerializeToElement(new { scene = "test", source = "camera", filter }),
                _config, _ => throw new Exception(), default);
            Assert.True(result.Error);
            Assert.DoesNotContain("private", result.Text);
        }
    }

    [Theory]
    [InlineData("read")]
    [InlineData("set")]
    [InlineData("unchanged")]
    [InlineData("missing bridge")]
    [InlineData("ambiguous")]
    [InlineData("wrong item")]
    [InlineData("mismatch")]
    public async Task VendorProtocolRequiresExactReadback(string scenario)
    {
        var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions());
        builder.Logging.ClearProviders();
        builder.WebHost.UseKestrelCore().ConfigureKestrel(k => k.Listen(IPAddress.Loopback, 0));
        await using var mock = builder.Build();
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = limit.Token;
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bool writes = scenario is "set" or "mismatch";
        mock.UseWebSockets();
        mock.Run(async context =>
        {
            try
            {
                using var socket = await context.WebSockets.AcceptWebSocketAsync();
                Task Send(int op, object d) => socket.SendAsync(new ArraySegment<byte>(JsonSerializer.SerializeToUtf8Bytes(new { op, d })),
                    WebSocketMessageType.Text, true, ct);
                async Task<JsonElement> Receive(int op)
                {
                    var bytes = new byte[4096];
                    var frame = await socket.ReceiveAsync(bytes.AsMemory(), ct);
                    var packet = JsonSerializer.Deserialize<JsonElement>(bytes.AsSpan(0, frame.Count));
                    Assert.Equal(op, packet.Num("op"));
                    return packet.Prop("d");
                }
                await Send(0, new { rpcVersion = 1, authentication = new { salt = "salt", challenge = "challenge" } });
                var identify = await Receive(1);
                static string Hash(string s) => Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(s)));
                Assert.Equal(Hash(Hash("privatesalt") + "challenge"), identify.Str("authentication"));
                await Send(2, new { negotiatedRpcVersion = 1 });
                for (int step = 0; step < (writes ? 2 : 1); ++step)
                {
                    var request = await Receive(6);
                    Assert.Equal("CallVendorRequest", request.Str("requestType"));
                    var vendor = request.Prop("requestData");
                    Assert.Equal("skyreach", vendor.Str("vendorName"));
                    Assert.Equal("ScaleFilter", vendor.Str("requestType"));
                    var data = vendor.Prop("requestData");
                    Assert.Equal(("test", "camera"), (data.Str("scene"), data.Str("source")));
                    Assert.Equal(step == 0 ? 0 : 17, data.Num("itemId"));
                    Assert.Equal(step == 0 ? "" : "lanczos", data.Str("filter"));
                    await Send(7, new
                    {
                        requestId = request.Str("requestId"), requestType = "CallVendorRequest",
                        requestStatus = new { result = scenario != "missing bridge", comment = "private" },
                        responseData = new { responseData = new
                        {
                            error = scenario == "ambiguous" ? "ambiguous" : "",
                            source = scenario == "wrong item" ? "other" : "camera", scene = "test", itemId = 17,
                            filter = scenario == "unchanged" || step == 1 && scenario == "set" ? "lanczos" : "area"
                        } }
                    });
                }
                done.TrySetResult();
            }
            catch (Exception ex) { done.TrySetException(ex); }
        });
        await mock.StartAsync(ct);
        var port = new Uri(mock.Urls.Single()).Port;
        File.WriteAllText(_config, JsonSerializer.Serialize(new { server_enabled = true, server_port = port, auth_required = true, server_password = "private" }));
        int actions = 0;
        var args = JsonSerializer.SerializeToElement<object>(scenario == "read"
            ? new { scene = "test", source = "camera" }
            : new { scene = "test", source = "camera", filter = "lanczos" });
        var result = await ObsScaleFilter.RunAsync(args, _config, _ => actions++, ct);
        await done.Task.WaitAsync(ct);
        Assert.Equal(writes ? 1 : 0, actions);
        Assert.Equal(scenario is not ("read" or "set" or "unchanged"), result.Error);
        if (!result.Error) Assert.Contains(scenario == "read" ? "area" : "lanczos", result.Text);
        Assert.DoesNotContain("private", result.Text);
    }
}
