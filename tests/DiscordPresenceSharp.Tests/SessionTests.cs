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
        await ConnectAsync(client, server, cdnHost: "assets.example.test");
        Assert.Equal("assets.example.test", client.Connection!.User.GetAvatarUrl().Host);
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
        Assert.Equal("assets.example.test", requester.GetAvatarUrl().Host);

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
    public async Task SubscribesToAndReceivesActivityInvites()
    {
        await using var server = new Fixture();
        await using var client = CreateClient(server);
        await ConnectAsync(client, server);
        Task subscribing = client.SubscribeAsync(ActivitySubscription.Invite, server.Token);
        JsonElement subscribe = await server.CommandAsync("SUBSCRIBE");
        Assert.Equal("ACTIVITY_INVITE", subscribe.GetProperty("evt").GetString());
        await server.AckAsync(subscribe);
        await subscribing;

        await server.WriteAsync(1, """
            {"cmd":"DISPATCH","evt":"ACTIVITY_INVITE","data":{
              "type":1,"user":{"id":"4321","username":"pilot"},
              "activity":{"application_id":"123456789","name":"Flight","party":{"id":"crew","size":[2,5]},
                          "assets":{"invite_cover_image":"cover123"}},
              "channel_id":"7654","message_id":"9876"}}
            """);
        await using var events = client.ReadEventsAsync(server.Token).GetAsyncEnumerator(TestContext.Current.CancellationToken);
        DiscordEvent.ActivityInvite invite = await NextAsync<DiscordEvent.ActivityInvite>(events);
        Assert.Equal(1, invite.Type);
        Assert.Equal("4321", invite.User.Id);
        Assert.Equal("7654", invite.ChannelId);
        Assert.Equal("9876", invite.MessageId);
        Assert.Equal("123456789", invite.Activity.ApplicationId);
        Assert.Equal("Flight", invite.Activity.Name);
        Assert.Equal(new DiscordActivityParty("crew", 2, 5, null), invite.Activity.Party);
        Assert.Equal("cover123", invite.Activity.Assets?.InviteCoverImage);

        Task unsubscribing = client.UnsubscribeAsync(ActivitySubscription.Invite, server.Token);
        JsonElement unsubscribe = await server.CommandAsync("UNSUBSCRIBE");
        Assert.Equal("ACTIVITY_INVITE", unsubscribe.GetProperty("evt").GetString());
        await server.AckAsync(unsubscribe);
        await unsubscribing;
        Assert.Equal(ActivitySubscription.None, client.Subscription);
    }

    [Fact]
    public async Task IgnoresAnAcknowledgementOfTheWrongSubscription()
    {
        await using var server = new Fixture();
        await using var client = CreateClient(server);
        await ConnectAsync(client, server);
        Task subscription = client.SubscribeAsync(ActivitySubscription.Join, server.Token);
        JsonElement command = await server.CommandAsync("SUBSCRIBE");
        await server.AckAsync(command, """{"evt":"ACTIVITY_SPECTATE"}""");
        await server.WriteAsync(3, "barrier");
        Assert.Equal(4, (await server.ReadAsync()).Opcode);
        Assert.False(subscription.IsCompleted);
        Assert.Equal(ActivitySubscription.None, client.Subscription);
        await server.AckAsync(command);
        await subscription;
        Assert.Equal(ActivitySubscription.Join, client.Subscription);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EmitsOneDisconnectWhenDisposedAfterPeerClose(bool reconnect)
    {
        await using var server = new Fixture();
        await using var client = new DiscordPresenceClient("123456789", new()
        {
            Transport = server.Transport,
            AutoReconnect = reconnect
        });
        await ConnectAsync(client, server);
        await server.Stream.DisposeAsync();
        await using var events = client.ReadEventsAsync(server.Token).GetAsyncEnumerator(TestContext.Current.CancellationToken);
        await NextAsync<DiscordEvent.Disconnected>(events);
        await client.DisposeAsync();
        while (await events.MoveNextAsync())
            Assert.IsNotType<DiscordEvent.Disconnected>(events.Current);
    }

    [Theory]
    [InlineData("missing data", "SET_ACTIVITY reply")]
    [InlineData("broken JSON", "malformed IPC JSON")]
    [InlineData("wrong event type", "field 'evt'")]
    [InlineData("wrong nonce type", "field 'nonce'")]
    [InlineData("wrong command type", "field 'cmd'")]
    public async Task MalformedPresenceReplyKeepsAcknowledgedState(string defect, string detail)
    {
        await using var server = new Fixture();
        await using var client = CreateClient(server);
        await ConnectAsync(client, server);
        var activity = DiscordActivity.Create().WithState("Last good state");
        Task setting = client.SetPresenceAsync(activity, server.Token);
        await server.AckAsync(await server.CommandAsync("SET_ACTIVITY"));
        await setting;

        Task clearing = client.ClearPresenceAsync(server.Token);
        JsonElement command = await server.CommandAsync("SET_ACTIVITY");
        string nonce = command.GetProperty("nonce").GetRawText();
        string payload = defect switch
        {
            "missing data" => $$"""{"cmd":"SET_ACTIVITY","nonce":{{nonce}}}""",
            "wrong event type" => $$"""{"cmd":"SET_ACTIVITY","nonce":{{nonce}},"evt":["ERROR"],"data":{"code":4000} }""",
            "wrong nonce type" => """{"cmd":"SET_ACTIVITY","nonce":5,"data":null}""",
            "wrong command type" => $$"""{"cmd":[],"nonce":{{nonce}},"data":null}""",
            _ => "{"
        };
        await server.WriteAsync(1, payload);
        var error = await Assert.ThrowsAsync<InvalidDataException>(() => clearing);
        Assert.Contains(detail, error.Message);
        Assert.Same(activity, client.CurrentPresence);
        Assert.False(client.IsConnected);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ShutdownCancelsInProgressReconnect(bool dispose)
    {
        await using var server = new Fixture();
        var retrying = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        int attempts = 0;
        await using var client = new DiscordPresenceClient("123456789", new()
        {
            ConnectTimeout = TimeSpan.FromSeconds(10),
            Transport = async token =>
            {
                if (Interlocked.Increment(ref attempts) == 1)
                    return await server.Transport(token);
                retrying.TrySetResult(token);
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
                throw new InvalidOperationException("The stalled connection should be canceled.");
            }
        });
        await ConnectAsync(client, server);
        await server.Stream.DisposeAsync();
        CancellationToken retryToken = await retrying.Task.WaitAsync(server.Token);

        Task stopping = dispose ? client.DisposeAsync().AsTask() : client.DisconnectAsync(server.Token);
        await stopping.WaitAsync(TimeSpan.FromSeconds(3), server.Token);
        Assert.True(retryToken.IsCancellationRequested);
        Assert.False(client.IsConnected);
        Assert.Equal(2, attempts);
        while (client.TryReadEvent(out DiscordEvent? notification))
            Assert.IsNotType<DiscordEvent.ConnectionFailed>(notification);
    }

    [Fact]
    public async Task SynchronizesStateAndSupportsBoundedManualPolling()
    {
        await using var server = new Fixture();
        await using var client = new DiscordPresenceClient("123456789", new()
        {
            Transport = server.Transport,
            ClearOnDisconnect = false,
            EventCapacity = 2,
            InitialSubscriptions = ActivitySubscription.Join,
            InitialPresence = DiscordActivity.Create().WithState("Initial")
        });
        Task<DiscordConnection> connecting = client.ConnectAsync(server.Token);
        await server.AcceptAsync();
        await server.ReadyAsync();
        await server.AckAsync(await server.CommandAsync("SUBSCRIBE"));
        await server.AckAsync(await server.CommandAsync("SET_ACTIVITY"));
        await connecting;
        Task sync = client.SynchronizeAsync(server.Token);
        await server.AckAsync(await server.CommandAsync("SUBSCRIBE"));
        JsonElement update = await server.CommandAsync("SET_ACTIVITY");
        Assert.Equal("Initial", update.GetProperty("args").GetProperty("activity").GetProperty("state").GetString());
        await server.AckAsync(update);
        await sync;

        while (client.TryReadEvent(out _)) { }
        long baseline = client.DroppedEvents;
        for (int i = 0; i < 5; i++)
            await server.WriteAsync(1, $$"""{"cmd":"DISPATCH","evt":"UNRECOGNIZED","data":{{i}}}""");
        await server.WriteAsync(3, "barrier");
        Assert.Equal(4, (await server.ReadAsync()).Opcode);
        Assert.Equal(baseline + 3, client.DroppedEvents);
        for (int i = 3; i < 5; i++)
        {
            Assert.True(client.TryReadEvent(out DiscordEvent? notification));
            Assert.Equal(i, Assert.IsType<DiscordEvent.Message>(notification).Data.GetInt32());
        }
        Assert.False(client.TryReadEvent(out _));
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
        await first.AckAsync(await first.CommandAsync("SET_ACTIVITY"), """{"assets":{"large_image":"first-id"}}""");
        await initial;
        Assert.Equal("first-id", client.CurrentPresenceDetails?.Assets?.LargeImage);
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
        await second.AckAsync(restored, """{"assets":{"large_image":"reconnected-id"}}""");
        await using var events = client.ReadEventsAsync(second.Token).GetAsyncEnumerator(TestContext.Current.CancellationToken);
        await NextAsync<DiscordEvent.Ready>(events);
        await NextAsync<DiscordEvent.Disconnected>(events);
        await NextAsync<DiscordEvent.Ready>(events);
        Assert.True(client.IsConnected);
        Assert.Equal("reconnected-id", client.CurrentPresenceDetails?.Assets?.LargeImage);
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
    public async Task InitialPresenceIsUnchangedWhenPeerClosesBeforeAcknowledgingIt()
    {
        await using var server = new Fixture();
        await using var client = new DiscordPresenceClient("123456789", new()
        {
            Transport = server.Transport,
            InitialPresence = DiscordActivity.Create().WithState("Starting")
        });
        Task<DiscordConnection> connecting = client.ConnectAsync(server.Token);
        await server.AcceptAsync();
        await server.ReadyAsync();
        await server.Stream.DisposeAsync();
        await Assert.ThrowsAnyAsync<IOException>(() => connecting);
        Assert.Null(client.CurrentPresence);
        Assert.False(client.IsConnected);
    }

    [Fact]
    public async Task WaitForConnectionRetriesAClientThatIsStillStarting()
    {
        await using var server = new Fixture();
        int attempts = 0;
        await using var client = new DiscordPresenceClient("123456789", new()
        {
            Transport = token => Interlocked.Increment(ref attempts) == 1
                ? ValueTask.FromException<Stream>(new IOException("Desktop is still starting."))
                : server.Transport(token)
        });
        Task<DiscordConnection> waiting = client.WaitForConnectionAsync(server.Token);
        await server.AcceptAsync();
        await server.ReadyAsync();
        Assert.Equal("Pilot", (await waiting).User.DisplayName);
        Assert.Equal(2, attempts);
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
