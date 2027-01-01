using System.Text.Json;

namespace DiscordPresenceSharp.Tests;

public sealed class PresenceTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PublishesUpdatesAndClearsThroughRealIpc(bool useUnixSocket)
    {
        await using var server = new Fixture(useUnixSocket);
        await using var client = CreateClient(server);
        await ConnectAsync(client, server, fragmented: true);

        await server.WriteAsync(3, "ping-data");
        (int opcode, byte[] pong) = await server.ReadAsync();
        Assert.Equal(4, opcode);
        Assert.Equal("ping-data"u8.ToArray(), pong);

        var activity = DiscordActivity.Create()
            .WithName("Pilot")
            .WithDetails("In the workshop", "https://example.com/details")
            .WithState("Building", "https://example.com/state")
            .WithType(ActivityType.Competing, StatusDisplayType.Details)
            .WithTimestamps(DateTimeOffset.UnixEpoch.AddMilliseconds(10_001), DateTimeOffset.UnixEpoch.AddSeconds(12))
            .WithLargeImage(new("workshop", "The workshop", "https://example.com/workshop"))
            .WithSmallImage(new("https://example.com/plane.png", "Plane", "https://example.com/plane"))
            .WithInviteCoverImage("hangar-banner")
            .WithParty(new("team", 2, 4, PartyPrivacy.Public))
            .WithSecrets(new("join-me", "spectate-me", "match-me"))
            .WithInstance()
            .WithButtons(new ActivityButton("Visit", "https://example.com"));

        Task publish = client.SetPresenceAsync(activity, server.Token);
        JsonElement command = await server.CommandAsync("SET_ACTIVITY");
        JsonElement arguments = command.GetProperty("args");
        Assert.Equal(4321, arguments.GetProperty("pid").GetInt32());
        JsonElement payload = arguments.GetProperty("activity");
        Assert.Equal("Pilot", payload.GetProperty("name").GetString());
        Assert.Equal("In the workshop", payload.GetProperty("details").GetString());
        Assert.Equal("Building", payload.GetProperty("state").GetString());
        Assert.Equal("https://example.com/details", payload.GetProperty("details_url").GetString());
        Assert.Equal("https://example.com/state", payload.GetProperty("state_url").GetString());
        Assert.Equal(5, payload.GetProperty("type").GetInt32());
        Assert.Equal(2, payload.GetProperty("status_display_type").GetInt32());
        Assert.Equal(10, payload.GetProperty("timestamps").GetProperty("start").GetInt64());
        Assert.Equal(12, payload.GetProperty("timestamps").GetProperty("end").GetInt64());
        Assert.Equal("https://example.com/plane.png", payload.GetProperty("assets").GetProperty("small_image").GetString());
        Assert.Equal("Plane", payload.GetProperty("assets").GetProperty("small_text").GetString());
        Assert.Equal("https://example.com/plane", payload.GetProperty("assets").GetProperty("small_url").GetString());
        Assert.Equal("workshop", payload.GetProperty("assets").GetProperty("large_image").GetString());
        Assert.Equal("The workshop", payload.GetProperty("assets").GetProperty("large_text").GetString());
        Assert.Equal("https://example.com/workshop", payload.GetProperty("assets").GetProperty("large_url").GetString());
        Assert.Equal("hangar-banner", payload.GetProperty("assets").GetProperty("invite_cover_image").GetString());
        Assert.Equal("team", payload.GetProperty("party").GetProperty("id").GetString());
        Assert.Equal(2, payload.GetProperty("party").GetProperty("size")[0].GetInt32());
        Assert.Equal(4, payload.GetProperty("party").GetProperty("size")[1].GetInt32());
        Assert.Equal(1, payload.GetProperty("party").GetProperty("privacy").GetInt32());
        Assert.Equal("join-me", payload.GetProperty("secrets").GetProperty("join").GetString());
        Assert.Equal("spectate-me", payload.GetProperty("secrets").GetProperty("spectate").GetString());
        Assert.Equal("match-me", payload.GetProperty("secrets").GetProperty("match").GetString());
        Assert.True(payload.GetProperty("instance").GetBoolean());
        Assert.Equal("Visit", payload.GetProperty("buttons")[0].GetProperty("label").GetString());
        Assert.Equal("https://example.com", payload.GetProperty("buttons")[0].GetProperty("url").GetString());
        Assert.Null(client.CurrentPresence);
        // A wrong nonce and an unrelated event with the right nonce cannot complete a request.
        await server.WriteAsync(1, """{"cmd":"SET_ACTIVITY","nonce":"stale","data":null}""");
        await server.WriteAsync(1, $$"""{"cmd":"SET_ACTIVITY","evt":"ACTIVITY_JOIN","nonce":{{command.GetProperty("nonce").GetRawText()}},"data":{"secret":"a"} }""");
        await server.WriteAsync(1, $$"""{"cmd":"SUBSCRIBE","evt":"ERROR","nonce":{{command.GetProperty("nonce").GetRawText()}},"data":{"code":4000} }""");
        await server.WriteAsync(1, $$"""{"cmd":"DISPATCH","evt":"ACTIVITY_JOIN","nonce":{{command.GetProperty("nonce").GetRawText()}},"data":{"secret":"a"} }""");
        await server.WriteAsync(3, "barrier");
        Assert.Equal(4, (await server.ReadAsync()).Opcode);
        Assert.False(publish.IsCompleted);
        await server.AckAsync(command, """
            {"name":"Pilot","application_id":"123456789","type":5,
             "timestamps":{"start":10000,"end":12000},
             "assets":{"large_image":"1234","small_image":"mp:external/image.png","invite_cover_image":"5678"},
             "party":{"id":"team","size":[2,4],"privacy":1},
             "buttons":["Visit",{"label":"Map","url":"https://example.com/map"}]}
            """);
        await publish;
        Assert.Same(activity, client.CurrentPresence);
        DiscordActivityDetails details = Assert.IsType<DiscordActivityDetails>(client.CurrentPresenceDetails);
        Assert.Equal("123456789", details.ApplicationId);
        Assert.Equal(ActivityType.Competing, details.Type);
        Assert.Equal("1234", details.Assets?.LargeImage);
        Assert.Equal("mp:external/image.png", details.Assets?.SmallImage);
        Assert.Equal("5678", details.Assets?.InviteCoverImage);
        Assert.Equal(10000L, details.StartTimestamp);
        Assert.Equal(new DiscordActivityParty("team", 2, 4, PartyPrivacy.Public), details.Party);
        Assert.Equal(new DiscordActivityButton("Visit", null), details.Buttons[0]);
        Assert.Equal(new DiscordActivityButton("Map", "https://example.com/map"), details.Buttons[1]);
        DiscordEvent.PresenceUpdated? updated = null;
        while (client.TryReadEvent(out DiscordEvent? notification))
            updated ??= notification as DiscordEvent.PresenceUpdated;
        Assert.Same(details, Assert.IsType<DiscordEvent.PresenceUpdated>(updated).Details);

        await client.SetPresenceAsync(activity.WithButtons(new ActivityButton("Visit", "https://example.com")), server.Token);
        Task first = client.UpdatePresenceAsync(current => current.WithState("Testing"), server.Token);
        Task second = client.UpdatePresenceAsync(current => current.WithDetails("Finished"), server.Token);
        JsonElement update = await server.CommandAsync("SET_ACTIVITY");
        Assert.Equal("Testing", update.GetProperty("args").GetProperty("activity").GetProperty("state").GetString());
        await server.AckAsync(update);
        update = await server.CommandAsync("SET_ACTIVITY");
        JsonElement final = update.GetProperty("args").GetProperty("activity");
        Assert.Equal("Testing", final.GetProperty("state").GetString());
        Assert.Equal("Finished", final.GetProperty("details").GetString());
        await server.AckAsync(update);
        await Task.WhenAll(first, second);

        Task clearing = client.ClearPresenceAsync(server.Token);
        JsonElement clear = await server.CommandAsync("SET_ACTIVITY");
        Assert.Equal(JsonValueKind.Null, clear.GetProperty("args").GetProperty("activity").ValueKind);
        await server.AckAsync(clear);
        await clearing;
        Assert.Null(client.CurrentPresence);
        Assert.Null(client.CurrentPresenceDetails);
    }

    [Fact]
    public void ActivityDetailsToleratesMalformedOptionalFields()
    {
        using JsonDocument document = JsonDocument.Parse("""
            {
                "name": "Pilot",
                "type": "5",
                "created_at": 9223372036854775808,
                "timestamps": {"start": false, "end": 12000},
                "assets": {"large_image": ["unexpected"], "small_image": "icon"},
                "party": {"id": "team", "size": ["2", 4], "privacy": 1},
                "secrets": ["unexpected"],
                "flags": 15,
                "buttons": [null, 8, "Visit", {"label": "Map", "url": 42}, {"label": false}],
                "unknown": {"nested": ["ignored"]}
            }
            """);

        DiscordActivityDetails details = Assert.IsType<DiscordActivityDetails>(DiscordActivityDetails.Read(document.RootElement));
        Assert.Equal("Pilot", details.Name);
        Assert.Null(details.Type);
        Assert.Null(details.CreatedAtUnixMilliseconds);
        Assert.Null(details.StartTimestamp);
        Assert.Equal(12000L, details.EndTimestamp);
        Assert.Null(details.Assets?.LargeImage);
        Assert.Equal("icon", details.Assets?.SmallImage);
        Assert.Equal(new DiscordActivityParty("team", null, 4, PartyPrivacy.Public), details.Party);
        Assert.Null(details.Secrets);
        Assert.Equal(15, details.Flags);
        Assert.Equal([new("Visit", null), new("Map", null)], details.Buttons);
    }

    [Fact]
    public async Task PublishesInviteCoverAsTheOnlyAsset()
    {
        await using var server = new Fixture();
        await using var client = CreateClient(server);
        await ConnectAsync(client, server);
        var activity = DiscordActivity.Create().WithInviteCoverImage("https://example.com/banner.png");
        Task setting = client.SetPresenceAsync(activity, server.Token);
        JsonElement command = await server.CommandAsync("SET_ACTIVITY");
        JsonElement assets = command.GetProperty("args").GetProperty("activity").GetProperty("assets");
        Assert.Equal("https://example.com/banner.png", assets.GetProperty("invite_cover_image").GetString());
        Assert.False(assets.TryGetProperty("large_image", out _));
        await server.AckAsync(command);
        await setting;
        Assert.Null(client.CurrentPresenceDetails);
    }

    [Fact]
    public void TypeAndDisplayCanBeEditedIndependently()
    {
        const StatusDisplayType display = StatusDisplayType.State;
        const ActivityType type = ActivityType.Watching;
        var activity = DiscordActivity.Create().WithStatusDisplay(display).WithType(type);
        Assert.Equal(DiscordActivity.Create().WithType(type).WithStatusDisplay(display), activity);
        Assert.Equal(display, activity.StatusDisplay);
        Assert.Null(activity.WithType(type, null).StatusDisplay);
        Assert.Null(activity.WithStatusDisplay(null).StatusDisplay);
    }

    [Fact]
    public async Task ClearsOwnedPresenceOnDispose()
    {
        await using var server = new Fixture();
        await using var client = CreateClient(server);
        await ConnectAsync(client, server);
        Task publishing = client.SetPresenceAsync(DiscordActivity.Create().WithState("Testing"), server.Token);
        await server.AckAsync(await server.CommandAsync("SET_ACTIVITY"));
        await publishing;

        Task disposing = client.DisposeAsync().AsTask();
        JsonElement clear = await server.CommandAsync("SET_ACTIVITY");
        Assert.Equal(JsonValueKind.Null, clear.GetProperty("args").GetProperty("activity").ValueKind);
        await server.AckAsync(clear);
        (int opcode, JsonElement close) = await server.ReadJsonAsync();
        Assert.Equal(2, opcode);
        Assert.Equal("123456789", close.GetProperty("client_id").GetString());
        await disposing;
        Assert.False(client.IsConnected);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => client.ConnectAsync(server.Token));
    }

    [Fact]
    public async Task RejectedShutdownClearReportsOneError()
    {
        await using var server = new Fixture();
        await using var client = CreateClient(server);
        await ConnectAsync(client, server);
        Task publishing = client.SetPresenceAsync(DiscordActivity.Create().WithState("Testing"), server.Token);
        await server.AckAsync(await server.CommandAsync("SET_ACTIVITY"));
        await publishing;

        Task closing = client.DisconnectAsync(server.Token);
        JsonElement clear = await server.CommandAsync("SET_ACTIVITY");
        string nonce = clear.GetProperty("nonce").GetRawText();
        await server.WriteAsync(1, $$"""{"cmd":"SET_ACTIVITY","evt":"ERROR","nonce":{{nonce}},"data":{"code":4000,"message":"Rejected clear"} }""");
        Assert.Equal(2, (await server.ReadAsync()).Opcode);
        await server.Stream.DisposeAsync();
        await closing;

        var errors = new List<DiscordRpcException>();
        while (client.TryReadEvent(out DiscordEvent? notification))
        {
            if (notification is DiscordEvent.Error error)
                errors.Add(error.Exception);
            if (notification is DiscordEvent.Disconnected disconnected)
                Assert.Null(disconnected.Reason);
        }
        Assert.Equal("Rejected clear", Assert.Single(errors).Message);
        Assert.False(client.IsConnected);
    }

    [Fact]
    public async Task RejectsInvalidPresenceAndSnapshotsButtons()
    {
        var activity = DiscordActivity.Create();
        Assert.Throws<ArgumentException>("details", () => activity.WithDetails(new string('é', 65)));
        Assert.Throws<ArgumentException>("url", () => activity.WithState("Running", "file:///test"));
        Assert.Throws<ArgumentException>("secrets.Match", () => activity.WithSecrets(new(Match: new string('é', 65))));
        Assert.Throws<ArgumentException>("SmallImage.Text", () => activity.WithSmallImage(new("plane", new string('é', 65))));
        Assert.Throws<ArgumentException>(() => activity.WithParty(new("party", 2, 1)));
        Assert.Throws<ArgumentException>(() => activity.WithTimestamps(DateTimeOffset.UnixEpoch.AddSeconds(1), DateTimeOffset.UnixEpoch));
        var button = new ActivityButton("Site", "https://example.com");
        Assert.Throws<ArgumentException>(() => activity.WithButtons(button, button, button));
        ActivityButton[] buttons = [button];
        DiscordActivity snapshot = activity.WithButtons(buttons);
        buttons[0] = button with { Label = "Changed" };
        Assert.Same(button, Assert.Single(snapshot.Buttons));
        Assert.Empty(activity.Buttons);
        await using var client = new DiscordPresenceClient("123");
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.SetPresenceAsync(snapshot, TestContext.Current.CancellationToken));
    }

    internal static DiscordPresenceClient CreateClient(Fixture fixture, TimeSpan? commandTimeout = null) =>
        new("123456789", new()
        {
            Transport = fixture.Transport,
            AutoReconnect = false,
            ProcessId = 4321,
            CommandTimeout = commandTimeout ?? TimeSpan.FromSeconds(2)
        });

    internal static async Task ConnectAsync(DiscordPresenceClient client, Fixture server, bool fragmented = false,
        string cdnHost = "cdn.discordapp.com")
    {
        Task<DiscordConnection> connecting = client.ConnectAsync(server.Token);
        await server.AcceptAsync();
        await server.ReadyAsync(fragmented, cdnHost);
        DiscordConnection connection = await connecting;
        Assert.Equal("Pilot", connection.User.DisplayName);
        Assert.Equal("pilot", connection.User.Username);
        Assert.Equal(cdnHost, connection.Configuration?.CdnHost);
        Assert.True(client.IsConnected);
    }
}
