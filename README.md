# DiscordPresenceSharp

DiscordPresenceSharp publishes Rich Presence through the running Discord desktop app. The runtime library has no NuGet dependencies and targets .NET 10 and .NET 11.

## Quick start

Create an application in the [Discord Developer Portal](https://discord.com/developers/applications), copy its numeric **Application ID**, and open the Discord desktop app. Run the example from the repository root with the .NET 11 SDK.

```sh
dotnet run --project examples/QuickStart -f net11.0 -- YOUR_APPLICATION_ID
```

You can run the same example with `-f net10.0` when the .NET 10 runtime is installed. Press Ctrl+C to clear the activity.

```csharp
using DiscordPresenceSharp;

await using var client = new DiscordPresenceClient("YOUR_APPLICATION_ID");
await client.ConnectAsync();

var activity = DiscordActivity.Create()
    .WithDetails("Building a new project")
    .WithState("In the workshop")
    .WithTimestamps(DateTimeOffset.UtcNow)
    .WithButtons(new ActivityButton("Project site", "https://example.com"));

await client.SetPresenceAsync(activity);
await client.UpdatePresenceAsync(current => current.WithState("Testing the build"));
await Task.Delay(TimeSpan.FromSeconds(30));
await client.ClearPresenceAsync();
```

The fluent methods return immutable snapshots. You can also configure display type, name, details and state URLs, uploaded asset keys or supported external image URLs, timestamps, party size and privacy, join/spectate/match secrets, and up to two buttons. Discord controls feature visibility and may ignore fields for some applications. For example, check buttons from a second account.

## Connections and events

Windows uses named pipes. Linux and macOS use Unix sockets. Automatic discovery checks slots 0 through 9 and common sandbox paths, including Discord Flatpak, Snap, and Vesktop. Set `DiscordIpcOptions.PipeIndex` to pin a slot, `SocketDirectory` to use an explicit Unix socket directory, or `Transport` to supply a fresh full-duplex stream per connection. Custom transports must honor cancellation and unblock reads on disposal. The client contacts the desktop app in the same operating system by default.

`ConnectAsync` returns after READY and throws on an initial connection failure. To start alongside Discord, use `WaitForConnectionAsync(cancellationToken)` to retry transient connection failures until Discord becomes available or the token is canceled. After a successful connection the client automatically retries unexpected disconnects with bounded backoff and restores acknowledged subscriptions and presence. Calls that need a live connection throw while disconnected. If an in-flight command times out or is canceled after transmission, the connection is reset and only previously acknowledged state is restored. `DisconnectAsync` stops automatic reconnects and attempts to clear presence. Reconnecting the same client restores its last acknowledged state. Dispose the client to stop it permanently.

Consume `ReadEventsAsync` in one task, or drain `TryReadEvent` on your game thread. The queue retains 128 messages by default and drops the oldest on overflow. `DroppedEvents` counts them. Incoming raw RPC messages and typed notifications share that queue. Treat join secrets in event payloads as sensitive and avoid logging them. Awaited commands surface Discord rejections as `DiscordRpcException` with its code and command. Connection failures and disconnects also appear in the event stream.

```csharp
await client.SubscribeAsync(ActivitySubscription.Join | ActivitySubscription.JoinRequest);
await foreach (var notification in client.ReadEventsAsync(cancellationToken))
{
    if (notification is DiscordEvent.JoinRequest request)
    {
        // Ask the local user before accepting. Here we decline.
        await client.RespondToJoinRequestAsync(request.User, accept: false, cancellationToken);
    }

    if (notification is DiscordEvent.Join join)
    {
        // Pass join.Secret to your own validated session lookup.
    }
}
```

Publish party metadata and a join secret for joinable activities. `RegisterLaunchAsync(DiscordLaunchTarget.ForExecutable(path))` or `DiscordLaunchTarget.ForSteam("12345")` configures per-user launch handling when explicitly called. Windows uses the current user's registry, Linux uses a desktop entry and `xdg-mime`, and macOS writes launch metadata for installed Discord channels. Discord may restrict launch behavior, especially on macOS. Spectate messages and payloads are supported at the protocol level, while current desktop clients may no longer emit spectate events. A separate account and supported Discord client are needed to verify the join flow end to end.

## Migrating from Discord RPC C#

| What you used before | DiscordPresenceSharp |
|---|---|
| Initialize, deinitialize, shutdown-only and dispose | `ConnectAsync` or `WaitForConnectionAsync`, `DisconnectAsync`, `ClearOnDisconnect`, `await using` |
| Set, clear, clone or update presence | `SetPresenceAsync`, `ClearPresenceAsync`, immutable fluent edits and atomic `UpdatePresenceAsync` |
| Set presence or subscriptions before starting | `DiscordIpcOptions.InitialPresence` and `InitialSubscriptions` |
| Synchronize state, duplicate suppression and automatic reconnect | `SynchronizeAsync`, `SkipIdenticalPresence`, and `AutoReconnect` |
| Subscribe, unsubscribe, and answer join requests | `SetSubscriptionsAsync`, `SubscribeAsync`, `UnsubscribeAsync`, and `RespondToJoinRequestAsync` |
| Callback events, manual `Invoke()`, and loggers | `ReadEventsAsync` for background consumption and logging, or `TryReadEvent` for polling |
| Current user, client configuration and avatar links | `Connection`, `DiscordUser.GetAvatarUrl`, and `GetAvatarDecorationUrl` |
| Pipe selection, process ID, custom transport and queue size | `PipeIndex`, `ProcessId`, `Transport`, and `EventCapacity` |
| Launch registration for an executable or Steam title | `RegisterLaunchAsync` with an explicit `DiscordLaunchTarget` |

`ConnectTimeout` bounds discovery, READY, and state restoration. Its default is four seconds. `CommandTimeout` bounds each request and defaults to five seconds. Both accept positive `TimeSpan` values up to five minutes. Reconnect, duplicate suppression, and clear on disconnect are enabled by default. Update callbacks run under the client lock, so keep them synchronous and limit them to transforming the activity.

## Build, test and pack

```sh
dotnet test --solution DiscordPresenceSharp.slnx -c Release
dotnet pack src/DiscordPresenceSharp -c Release -o artifacts/packages
```

To install the local package in an existing project, add the reference and restore with the local feed alongside your configured sources.

```sh
dotnet add package DiscordPresenceSharp --version 0.1.0 --no-restore
dotnet restore -p:RestoreAdditionalProjectSources="<absolute-path-to-artifacts/packages>"
```

Based on the protocol and feature surface documented by [Discord RPC](https://docs.discord.com/developers/topics/rpc) and [Lachee's Discord RPC C#](https://github.com/Lachee/discord-rpc-csharp). Porting requires changing API calls to the async API.
