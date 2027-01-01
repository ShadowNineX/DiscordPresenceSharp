using System.Buffers.Binary;
using System.Text.Json;
using static DiscordPresenceSharp.Tests.PresenceTests;

namespace DiscordPresenceSharp.Tests;

public sealed class SessionTests
{
    [Fact]
    public async Task JoinsSpectatesAndAnswersRequests()
    {
        await using var server = new Fixture();
        await using var client = CreateClient(server);
        await ConnectAsync(client, server);
        Task subscribing = client.SetSubscriptionsAsync(ActivitySubscription.Join | ActivitySubscription.Spectate |
            ActivitySubscription.JoinRequest, server.Token);
        foreach (string kind in new[] { "ACTIVITY_JOIN", "ACTIVITY_SPECTATE", "ACTIVITY_JOIN_REQUEST" })
        {
            JsonElement command = await server.CommandAsync("SUBSCRIBE");
            Assert.Equal(kind, command.GetProperty("evt").GetString());
            await server.AckAsync(command);
        }

        await subscribing;
        await server.WriteAsync(1, """{"cmd":"DISPATCH","evt":"ACTIVITY_JOIN","data":{"secret":"join"}}""");
        await server.WriteAsync(1, """{"cmd":"DISPATCH","evt":"ACTIVITY_SPECTATE","data":{"secret":"spectate"}}""");
        await server.WriteAsync(1, """{"cmd":"DISPATCH","evt":"ACTIVITY_JOIN_REQUEST","data":{"user":{"id":"1234","username":"copilot"}}}""");
        await using var events = client.ReadEventsAsync(server.Token).GetAsyncEnumerator(TestContext.Current.CancellationToken);
        Assert.Equal("join", (await NextAsync<DiscordEvent.Join>(events)).Secret);
        Assert.Equal("spectate", (await NextAsync<DiscordEvent.Spectate>(events)).Secret);
        DiscordUser requester = (await NextAsync<DiscordEvent.JoinRequest>(events)).User;
        Assert.Equal("copilot", requester.Username);

        foreach ((bool accept, string name) in new[] { (true, "SEND_ACTIVITY_JOIN_INVITE"), (false, "CLOSE_ACTIVITY_REQUEST") })
        {
            Task respond = client.RespondToJoinRequestAsync(requester, accept, server.Token);
            JsonElement response = await server.CommandAsync(name);
            Assert.Equal("1234", response.GetProperty("args").GetProperty("user_id").GetString());
            await server.AckAsync(response);
            await respond;
        }

        Task unsubscribe = client.UnsubscribeAsync(ActivitySubscription.Spectate, server.Token);
        JsonElement cancel = await server.CommandAsync("UNSUBSCRIBE");
        Assert.Equal("ACTIVITY_SPECTATE", cancel.GetProperty("evt").GetString());
        await server.AckAsync(cancel);
        await unsubscribe;
        Assert.Equal(ActivitySubscription.Join | ActivitySubscription.JoinRequest, client.Subscription);
    }

    [Fact]
    public async Task RejectionLeavesAcknowledgedStateAndSessionIntact()
    {
        await using var server = new Fixture();
        await using var client = CreateClient(server);
        await ConnectAsync(client, server);
        Task publishing = client.SetPresenceAsync(DiscordActivity.Create().WithState("Rejected"), server.Token);
        JsonElement command = await server.CommandAsync("SET_ACTIVITY");
        await server.WriteAsync(1, $$"""{"cmd":"SET_ACTIVITY","evt":"ERROR","nonce":{{command.GetProperty("nonce").GetRawText()}},"data":{"code":4000,"message":"Invalid activity"} }""");
        var error = await Assert.ThrowsAsync<DiscordRpcException>(() => publishing);
        Assert.Equal(4000, error.Code);
        Assert.Equal("SET_ACTIVITY", error.Command);
        Assert.Null(client.CurrentPresence);
        Assert.True(client.IsConnected);

        Task clearing = client.ClearPresenceAsync(server.Token);
        await server.AckAsync(await server.CommandAsync("SET_ACTIVITY"));
        await clearing;
    }

    [Fact]
    public async Task ReconnectRestoresOnlyAcknowledgedState()
    {
        await using var first = new Fixture();
        await using var second = new Fixture();
        int opened = 0;
        await using var client = new DiscordPresenceClient("123456789", new()
        {
            Transport = token => (Interlocked.Increment(ref opened) == 1 ? first : second).Transport(token),
            ClearOnDisconnect = false
        });
        await ConnectAsync(client, first);
        Task subscribe = client.SubscribeAsync(ActivitySubscription.Join, first.Token);
        await first.AckAsync(await first.CommandAsync("SUBSCRIBE"));
        await subscribe;
        Task initial = client.SetPresenceAsync(DiscordActivity.Create().WithState("Acknowledged"), first.Token);
        await first.AckAsync(await first.CommandAsync("SET_ACTIVITY"));
        await initial;
        Task interrupted = client.SetPresenceAsync(DiscordActivity.Create().WithState("Unacknowledged"), first.Token);
        await first.CommandAsync("SET_ACTIVITY");
        await first.WriteAsync(2, """{"code":1000,"message":"Restarting"}""");
        var failure = await Assert.ThrowsAsync<DiscordRpcException>(() => interrupted);
        Assert.Equal(1000, failure.Code);

        await second.AcceptAsync();
        await second.ReadyAsync();
        await second.AckAsync(await second.CommandAsync("SUBSCRIBE"));
        JsonElement restored = await second.CommandAsync("SET_ACTIVITY");
        Assert.Equal("Acknowledged", restored.GetProperty("args").GetProperty("activity").GetProperty("state").GetString());
        await second.AckAsync(restored);
        await using var events = client.ReadEventsAsync(second.Token).GetAsyncEnumerator(TestContext.Current.CancellationToken);
        await NextAsync<DiscordEvent.Ready>(events);
        await NextAsync<DiscordEvent.Disconnected>(events);
        await NextAsync<DiscordEvent.Ready>(events);
        Assert.True(client.IsConnected);
        Assert.Equal(2, opened);
    }

    [Fact]
    public async Task RequestTimeoutResetsTheSession()
    {
        await using var server = new Fixture();
        await using var client = CreateClient(server, TimeSpan.FromMilliseconds(500));
        await ConnectAsync(client, server);
        Task pending = client.ClearPresenceAsync(server.Token);
        await server.CommandAsync("SET_ACTIVITY");
        await Assert.ThrowsAsync<TimeoutException>(() => pending);
        Assert.False(client.IsConnected);
    }

    [Fact]
    public async Task InFlightCancellationResetsTheSession()
    {
        await using var server = new Fixture();
        await using var client = CreateClient(server);
        await ConnectAsync(client, server);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(server.Token);
        Task pending = client.ClearPresenceAsync(cancellation.Token);
        await server.CommandAsync("SET_ACTIVITY");
        await cancellation.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        Assert.False(client.IsConnected);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(65537)]
    public async Task MalformedFrameTerminatesTheSession(int length)
    {
        await using var server = new Fixture();
        await using var client = CreateClient(server);
        await ConnectAsync(client, server);
        var header = new byte[8];
        BinaryPrimitives.WriteInt32LittleEndian(header, 1);
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(4), length);
        await server.Stream.WriteAsync(header, server.Token);

        await using var events = client.ReadEventsAsync(server.Token).GetAsyncEnumerator(TestContext.Current.CancellationToken);
        DiscordEvent.Disconnected disconnected = await NextAsync<DiscordEvent.Disconnected>(events);
        Assert.IsType<InvalidDataException>(disconnected.Reason);
        Assert.False(client.IsConnected);
    }

    [Fact]
    public async Task ReportsUnresponsiveHandshakeAndCanRetry()
    {
        await using var silent = new Fixture();
        await using var next = new Fixture();
        int attempts = 0;
        await using var client = new DiscordPresenceClient("123456789", new()
        {
            ConnectTimeout = TimeSpan.FromMilliseconds(750),
            Transport = token => (Interlocked.Increment(ref attempts) == 1 ? silent : next).Transport(token)
        });
        Task<DiscordConnection> connecting = client.ConnectAsync(silent.Token);
        await silent.AcceptAsync();
        Assert.Equal(0, (await silent.ReadAsync()).Opcode);
        await Assert.ThrowsAsync<TimeoutException>(() => connecting);
        Assert.False(client.IsConnected);
        await ConnectAsync(client, next);
    }

    private static async Task<T> NextAsync<T>(IAsyncEnumerator<DiscordEvent> events) where T : DiscordEvent
    {
        while (await events.MoveNextAsync())
            if (events.Current is T result)
                return result;
        throw new InvalidOperationException($"Event stream closed before receiving {typeof(T).Name}.");
    }
}
