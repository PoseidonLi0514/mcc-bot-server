using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using Mcc.BotServer.Bots;
using Mcc.BotServer.Protocol;
using Xunit;

namespace Mcc.BotServer.Tests;

public sealed class ControlDaemonTests
{
    [Fact]
    public async Task Daemon_AuthenticatesListsPingRejectsUnknownBotAndShutsDown()
    {
        const string token = "test-daemon-token";
        var shutdownTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var daemon = new ControlDaemon(
            new ControlDaemonConfig { Port = 0, Token = token },
            () => shutdownTcs.TrySetResult(),
            _ => { });
        daemon.Start();

        using var tcp = new TcpClient();
        await tcp.ConnectAsync(IPAddress.Loopback, daemon.BoundPort);
        using var reader = new StreamReader(tcp.GetStream(), Encoding.UTF8);
        using var writer = new StreamWriter(tcp.GetStream(), new UTF8Encoding(false)) { AutoFlush = true };

        // Unauthenticated request rejected.
        await writer.WriteLineAsync("""{"id":1,"op":"ping"}""");
        JsonObject denied = JsonNode.Parse((await reader.ReadLineAsync())!)!.AsObject();
        Assert.False(denied["ok"]!.GetValue<bool>());

        // Auth succeeds.
        await writer.WriteLineAsync($$"""{"id":2,"op":"auth","token":"{{token}}"}""");
        JsonObject authResp = JsonNode.Parse((await reader.ReadLineAsync())!)!.AsObject();
        Assert.True(authResp["ok"]!.GetValue<bool>());
        Assert.Equal("daemon", authResp["data"]!["mode"]!.GetValue<string>());

        // Ping and list_bots succeed.
        await writer.WriteLineAsync("""{"id":3,"op":"ping"}""");
        JsonObject pingResp = JsonNode.Parse((await reader.ReadLineAsync())!)!.AsObject();
        Assert.True(pingResp["ok"]!.GetValue<bool>());
        Assert.True(pingResp["data"]!["pong"]!.GetValue<bool>());
        Assert.Equal(0, pingResp["data"]!["botCount"]!.GetValue<int>());

        await writer.WriteLineAsync("""{"id":4,"op":"list_bots"}""");
        JsonObject listResp = JsonNode.Parse((await reader.ReadLineAsync())!)!.AsObject();
        Assert.True(listResp["ok"]!.GetValue<bool>());
        Assert.Empty(listResp["data"]!["bots"]!.AsArray());

        // Unknown bot returns clean error.
        await writer.WriteLineAsync("""{"id":5,"op":"status","bot":"NoSuchBot"}""");
        JsonObject missingResp = JsonNode.Parse((await reader.ReadLineAsync())!)!.AsObject();
        Assert.False(missingResp["ok"]!.GetValue<bool>());

        // Shutdown triggers host shutdown callback.
        await writer.WriteLineAsync("""{"id":6,"op":"shutdown"}""");
        JsonObject shutResp = JsonNode.Parse((await reader.ReadLineAsync())!)!.AsObject();
        Assert.True(shutResp["ok"]!.GetValue<bool>());

        await shutdownTcs.Task.WaitAsync(TimeSpan.FromSeconds(2));
    }

    [Fact]
    public void OfflineProfile_MatchesJavaVanillaOfflineUuid()
    {
        // Java UUID.nameUUIDFromBytes("OfflinePlayer:Steve".getBytes(UTF_8)) == 5627dd98-e6be-3c21-b8a8-e92344183641
        var profile = BotSession.CreateOfflineProfile("Steve");
        Assert.Equal("Steve", profile.Name);
        Assert.Equal(Guid.Parse("5627dd98-e6be-3c21-b8a8-e92344183641"), profile.Id);
    }
}
