using Mcc.BotServer.Bots;
using Umpk.Client.Events;
using Umpk.Text;
using Xunit;

namespace Mcc.BotServer.Tests;

public sealed class AutoTpAcceptTests
{
    [Fact]
    public async Task ClickPrompt_AcceptsAllowedSenderAndIgnoresPlayerChatSpoof()
    {
        var sent = new List<string>();
        await using var tp = new AutoTpAccept(
            new AutoTpAcceptConfig { Enabled = true, AcceptTpahere = true, AllowList = ["Owner"], DelayMs = 0 },
            (cmd, _) => { sent.Add(cmd); return Task.CompletedTask; },
            _ => { },
            fallbackDelay: TimeSpan.FromMilliseconds(50));

        var clickPrompt = new Component(
            new TextContent("[Accept]"),
            Style.Empty with { ClickEvent = new ClickEvent(ClickEventAction.RunCommand, "/tpaccept Owner") });

        // Player-authored spoof must be ignored.
        tp.HandleMessage(new ChatMessageReceived(clickPrompt, ChatCategory.Player, null, null, false, ChatVerification.Verified));
        await Task.Delay(80);
        Assert.Empty(sent);

        // Server system prompt is accepted.
        tp.HandleMessage(new ChatMessageReceived(clickPrompt, ChatCategory.System, null, null, false, ChatVerification.NotApplicable));
        await Task.Delay(80);
        Assert.Single(sent);
        Assert.Equal("/tpaccept Owner", sent[0]);
    }

    [Fact]
    public void RequestClassification_HandlesEnZhCnZhTwAndTranslatableKeys()
    {
        Assert.True(AutoTpAccept.TryClassifyRequestMessage("Alice has requested to teleport to you.", out var k1, out var s1));
        Assert.Equal(AutoTpAccept.RequestKind.Tpa, k1);
        Assert.Equal("Alice", s1);

        Assert.True(AutoTpAccept.TryClassifyRequestMessage("Bob has requested that you teleport to them.", out var k2, out var s2));
        Assert.Equal(AutoTpAccept.RequestKind.TpaHere, k2);
        Assert.Equal("Bob", s2);

        Assert.True(AutoTpAccept.TryClassifyRequestMessage("Steve 请求传送到你这里。", out var k3, out var s3));
        Assert.Equal(AutoTpAccept.RequestKind.Tpa, k3);
        Assert.Equal("Steve", s3);

        Assert.True(AutoTpAccept.TryClassifyRequestMessage("Alex 请求你传送到对方。", out var k4, out var s4));
        Assert.Equal(AutoTpAccept.RequestKind.TpaHere, k4);
        Assert.Equal("Alex", s4);

        Component tr = Component.Translatable("cmd.tpaskhere.receive", [Component.Text("Owner")]);
        Assert.True(AutoTpAccept.TryClassifyComponent(tr, out var k5, out var s5));
        Assert.Equal(AutoTpAccept.RequestKind.TpaHere, k5);
        Assert.Equal("Owner", s5);
    }

    [Fact]
    public async Task WaypointMode_SkipsTpahereWhenDisabled()
    {
        var sent = new List<string>();
        await using var tp = new AutoTpAccept(
            new AutoTpAcceptConfig { Enabled = true, AcceptTpahere = false, DelayMs = 0 },
            (cmd, _) => { sent.Add(cmd); return Task.CompletedTask; },
            _ => { },
            fallbackDelay: TimeSpan.FromMilliseconds(50));

        tp.HandleMessage(new ChatMessageReceived(
            Component.Text("Owner has requested that you teleport to them."),
            ChatCategory.System, null, null, false, ChatVerification.NotApplicable));

        var clickPrompt = new Component(
            new TextContent("[Accept]"),
            Style.Empty with { ClickEvent = new ClickEvent(ClickEventAction.RunCommand, "/tpaccept Owner") });
        tp.HandleMessage(new ChatMessageReceived(clickPrompt, ChatCategory.System, null, null, false, ChatVerification.NotApplicable));

        await Task.Delay(100);
        Assert.Empty(sent);
    }

    [Fact]
    public async Task PublicTpa_AllowsEveryoneWhileRestrictingTpahereToAllowList()
    {
        var sent = new List<string>();
        await using var tp = new AutoTpAccept(
            new AutoTpAcceptConfig
            {
                Enabled = true,
                AcceptTpahere = true,
                AllowList = [],
                TpahereAllowList = ["Owner", "Friend"],
                DelayMs = 0,
            },
            (cmd, _) => { sent.Add(cmd); return Task.CompletedTask; },
            _ => { },
            fallbackDelay: TimeSpan.FromMilliseconds(50));

        // 1. Stranger /tpa -> accepted (public waypoint)
        tp.HandleMessage(new ChatMessageReceived(
            Component.Text("Stranger has requested to teleport to you."),
            ChatCategory.System, null, null, false, ChatVerification.NotApplicable));
        tp.HandleMessage(new ChatMessageReceived(
            new Component(new TextContent("[Accept]"), Style.Empty with { ClickEvent = new ClickEvent(ClickEventAction.RunCommand, "/tpaccept Stranger") }),
            ChatCategory.System, null, null, false, ChatVerification.NotApplicable));
        await Task.Delay(60);
        Assert.Single(sent);
        Assert.Equal("/tpaccept Stranger", sent[0]);

        // 2. Stranger /tpahere (two-message) -> blocked
        tp.HandleMessage(new ChatMessageReceived(
            Component.Text("Stranger2 请求你传送到对方。"),
            ChatCategory.System, null, null, false, ChatVerification.NotApplicable));
        tp.HandleMessage(new ChatMessageReceived(
            new Component(new TextContent("[同意]"), Style.Empty with { ClickEvent = new ClickEvent(ClickEventAction.RunCommand, "/tpaccept Stranger2") }),
            ChatCategory.System, null, null, false, ChatVerification.NotApplicable));
        await Task.Delay(80);
        Assert.Single(sent);

        // 3. Stranger /tpahere (single inline message with button) -> blocked
        var inlineTpahere = new Component(
            new TextContent("Stranger3 has requested that you teleport to them. "),
            Style.Empty,
            [
                new Component(new TextContent("[Accept]"), Style.Empty with { ClickEvent = new ClickEvent(ClickEventAction.RunCommand, "/tpaccept Stranger3") })
            ]);
        tp.HandleMessage(new ChatMessageReceived(inlineTpahere, ChatCategory.System, null, null, false, ChatVerification.NotApplicable));
        await Task.Delay(80);
        Assert.Single(sent);

        // 4. Friend /tpahere -> accepted
        tp.HandleMessage(new ChatMessageReceived(
            Component.Translatable("cmd.tpaskhere.receive", [Component.Text("Friend")]),
            ChatCategory.System, null, null, false, ChatVerification.NotApplicable));
        tp.HandleMessage(new ChatMessageReceived(
            new Component(new TextContent("[Accept]"), Style.Empty with { ClickEvent = new ClickEvent(ClickEventAction.RunCommand, "/tpaccept Friend") }),
            ChatCategory.System, null, null, false, ChatVerification.NotApplicable));
        await Task.Delay(60);
        Assert.Equal(2, sent.Count);
        Assert.Equal("/tpaccept Friend", sent[1]);

        // 5. Live UpdateConfig adds NewFriend -> immediately allowed for /tpahere
        tp.UpdateConfig(new AutoTpAcceptConfig
        {
            Enabled = true,
            AcceptTpahere = true,
            AllowList = [],
            TpahereAllowList = ["Owner", "Friend", "NewFriend"],
            DelayMs = 0,
        });
        tp.HandleMessage(new ChatMessageReceived(
            Component.Text("NewFriend has requested that you teleport to them."),
            ChatCategory.System, null, null, false, ChatVerification.NotApplicable));
        await Task.Delay(100);
        Assert.Equal(3, sent.Count);
        Assert.Equal("/tpaccept NewFriend", sent[2]);
    }
}
