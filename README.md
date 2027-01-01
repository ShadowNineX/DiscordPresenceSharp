# DiscordPresenceSharp

Publish Rich Presence from a .NET app through Discord desktop IPC. DiscordPresenceSharp targets **.NET 10 and .NET 11**, uses a fluent async API, and has zero runtime NuGet dependencies.

| Platform | Transport |
| --- | --- |
| Windows | Named pipes |
| Linux | Unix sockets, including common Discord and Vesktop sandbox paths |
| macOS | Unix sockets |

## Quick start

1. Open the Discord desktop app.
2. Create an application in the [Discord Developer Portal](https://discord.com/developers/applications) and copy its **Application ID**.
3. From the repository root, run the example with the .NET 11 SDK.

```sh
dotnet run --project examples/QuickStart --framework net11.0 -- YOUR_APPLICATION_ID
```

The example displays the activity acknowledgement, reports disconnects and reconnects, and clears presence when you press Ctrl+C. Use `--framework net10.0` to run it with the .NET 10 runtime.

### Install the local package

From the repository root, build the package.

```sh
dotnet pack src/DiscordPresenceSharp -c Release -o artifacts/packages
```

From your application project, reference version `0.2.0` and add the package folder for the restore.

```sh
dotnet add package DiscordPresenceSharp --version 0.2.0 --no-restore
dotnet restore -p:RestoreAdditionalProjectSources="<absolute-path-to-artifacts/packages>"
```

### Publish and update presence

```csharp
using DiscordPresenceSharp;

const string applicationId = "YOUR_APPLICATION_ID";
var activity = DiscordActivity.Create()
    .WithDetails("Building a new project")
    .WithState("In the workshop")
    .WithTimestamps(DateTimeOffset.UtcNow)
    .WithButtons(new ActivityButton("Project site", "https://example.com"));

await using var client = new DiscordPresenceClient(applicationId, new()
{
    InitialPresence = activity
});

await client.ConnectAsync();
await client.UpdatePresenceAsync(current => current.WithState("Testing the build"));
await Task.Delay(TimeSpan.FromSeconds(30));
```

Use `SetPresenceAsync` to publish a new snapshot on an open connection and `ClearPresenceAsync` to remove it explicitly. Fluent methods return new snapshots. Update callbacks receive the last acknowledged activity and run under the client lock, so keep them synchronous and limit them to editing that snapshot.

## Rich Presence features

- **Display.** Playing, Listening, Watching, and Competing activities, with a choice of name, state, or details for the status text.
- **Links and artwork.** Clickable state and details, large and small images, hover text, image links, an invite cover image, and up to two buttons. Supply an uploaded asset key or a supported external image URL.
- **Timing and parties.** Start and end times, current and maximum party size, party privacy, and activity secrets. Pass `DateTimeOffset` values. The client sends Unix seconds as shown in Discord's desktop `SET_ACTIVITY` example.
- **Publication results.** `CurrentPresence` keeps your last acknowledged snapshot. `CurrentPresenceDetails` contains the optional activity object Discord returned, including resolved artwork, party metadata, and button data when available.

### Invites and join requests

Publish party metadata and a join secret to make an activity joinable. Keep secrets opaque and resolve them through your app's own session lookup.

```csharp
await client.SubscribeAsync(
    ActivitySubscription.Join | ActivitySubscription.JoinRequest | ActivitySubscription.Invite,
    cancellationToken);

await foreach (var notification in client.ReadEventsAsync(cancellationToken))
{
    switch (notification)
    {
        case DiscordEvent.Join join:
            await JoinSessionAsync(join.Secret, cancellationToken);
            break;
        case DiscordEvent.JoinRequest request:
            bool accept = await AskUserAsync(request.User.DisplayName, cancellationToken);
            await client.RespondToJoinRequestAsync(request.User, accept, cancellationToken);
            break;
        case DiscordEvent.ActivityInvite invite:
            Console.WriteLine($"{invite.User.DisplayName} invited you to {invite.Activity.Name}");
            break;
    }
}
```

`JoinSessionAsync` and `AskUserAsync` represent your application's session lookup and approval UI. Subscribe to `ActivitySubscription.Spectate` to receive `DiscordEvent.Spectate`. Discord and your application's configuration determine which events arrive and which activity fields other users can see.

## Connections and errors

- `ConnectAsync` waits for READY and any configured startup activity or subscriptions. Use `WaitForConnectionAsync` to retry transient failures while Discord is starting.
- An unexpected disconnect triggers automatic reconnect with backoff and restores acknowledged subscriptions and presence. `DisconnectAsync` stops automatic reconnects and attempts to clear presence. Disposing closes the client permanently.
- Awaited command rejections surface as `DiscordRpcException`, with Discord's error code and command when present. A command canceled or timed out after sending resets the session, so unacknowledged changes are not replayed.
- Read events from one `ReadEventsAsync` enumeration or poll `TryReadEvent` on your own loop. The bounded queue drops its oldest entry when full. `DroppedEvents` counts those entries. Event payloads can contain activity secrets, so redact those fields before logging.

### Configuration

| `DiscordIpcOptions` | Default | Purpose |
| --- | --- | --- |
| `PipeIndex`, `SocketDirectory` | Automatic | Pin a slot from 0 to 9, or point discovery at a Unix socket directory. |
| `Transport` | Platform transport | Supply a fresh duplex stream per connection. It must honor cancellation and unblock reads on disposal. |
| `ConnectTimeout`, `CommandTimeout` | 4 s, 5 s | Bound connection setup, including state restoration, and individual commands respectively. Both accept positive durations up to five minutes. |
| `AutoReconnect`, `ClearOnDisconnect`, `SkipIdenticalPresence` | Enabled | Control reconnect, shutdown cleanup, and duplicate suppression. |
| `InitialPresence`, `InitialSubscriptions` | Empty | Publish and subscribe during first connection setup. |
| `EventCapacity`, `ProcessId` | 128, current process | Control the event backlog and the process ID sent with presence commands. |

## Development

```sh
dotnet test --solution DiscordPresenceSharp.slnx -c Release
```

The xUnit v3 suite exercises both target frameworks with local IPC fixtures. CI runs on Windows, Ubuntu, and macOS. Live account behavior and activity rendering depend on Discord desktop and the application configuration.

See [Discord desktop RPC](https://docs.discord.com/developers/topics/rpc) and the [Discord activity object](https://docs.discord.com/developers/events/gateway-events#activity-object) for the wire format.

## Release provenance

The [publish workflow](.github/workflows/publish.yml) builds and attests the NuGet package, saves the attested file as the `nuget-package` workflow artifact, and publishes through NuGet Trusted Publishing.

Verify the package from the workflow artifact with the GitHub CLI.

```sh
gh attestation verify DiscordPresenceSharp.0.2.0.nupkg --repo ShadowNineX/DiscordPresenceSharp
```

NuGet.org adds a repository signature to its copy of the package. Verify that signature with `dotnet nuget verify --all DiscordPresenceSharp.0.2.0.nupkg` on the registry download.
