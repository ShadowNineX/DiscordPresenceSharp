using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading.Channels;

namespace DiscordPresenceSharp;

/// <summary>Controls Rich Presence through one local Discord desktop IPC connection.</summary>
public sealed class DiscordPresenceClient : IAsyncDisposable
{
    private sealed record AcknowledgedActivity(DiscordActivity Activity, DiscordActivityDetails? Details);
    private const int InitialRetryDelayMilliseconds = 250;
    private const int MaximumRetryDelayMilliseconds = 8_000;
    private static readonly (ActivitySubscription Flag, string Name)[] SubscriptionNames =
    [
        (ActivitySubscription.Join, "ACTIVITY_JOIN"),
        (ActivitySubscription.Spectate, "ACTIVITY_SPECTATE"),
        (ActivitySubscription.JoinRequest, "ACTIVITY_JOIN_REQUEST"),
        (ActivitySubscription.Invite, "ACTIVITY_INVITE")
    ];

    private readonly DiscordIpcOptions _options;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Channel<DiscordEvent> _events;
    private RpcSession? _session;
    private DiscordConnection? _connection;
    private CancellationTokenSource? _reconnectDelay;
    private AcknowledgedActivity? _presence;
    private byte[]? _lastActivity;
    private bool _hasSentActivity;
    private bool _hasConnected;
    private bool _disconnectReported;
    private bool _disposed;
    private int _subscriptions;
    private long _droppedEvents;

    public DiscordPresenceClient(string applicationId, DiscordIpcOptions? options = null)
    {
        ValidateId(applicationId, nameof(applicationId));
        ApplicationId = applicationId;
        _options = options ?? new();
        _options.Validate();
        _events = Channel.CreateBounded<DiscordEvent>(new BoundedChannelOptions(_options.EventCapacity)
        {
            FullMode = BoundedChannelFullMode.DropOldest
        }, _ => Interlocked.Increment(ref _droppedEvents));
    }

    public string ApplicationId { get; }
    public bool IsConnected => Connection is not null;
    public DiscordConnection? Connection => Volatile.Read(ref _session)?.IsOpen == true
        ? Volatile.Read(ref _connection) : null;
    public DiscordActivity? CurrentPresence => Volatile.Read(ref _presence)?.Activity;
    /// <summary>Activity data returned by Discord for the most recent successful publication, when supplied.</summary>
    public DiscordActivityDetails? CurrentPresenceDetails => Volatile.Read(ref _presence)?.Details;
    public ActivitySubscription Subscription => (ActivitySubscription)Volatile.Read(ref _subscriptions);
    public long DroppedEvents => Interlocked.Read(ref _droppedEvents);

    /// <summary>Reads queued events in order. Use one enumeration to receive every retained event.</summary>
    public IAsyncEnumerable<DiscordEvent> ReadEventsAsync(CancellationToken cancellationToken = default) =>
        _events.Reader.ReadAllAsync(cancellationToken);

    /// <summary>Retrieves a pending event for applications that poll from their own thread.</summary>
    public bool TryReadEvent(out DiscordEvent? notification) => _events.Reader.TryRead(out notification);

    /// <summary>Connects and waits for Discord READY. An already connected client returns its current connection.</summary>
    public Task<DiscordConnection> ConnectAsync(CancellationToken cancellationToken = default) =>
        LockedAsync(async token =>
        {
            if (Connection is { } connection)
                return connection;
            if (_session is { } previous)
                PublishDisconnected(await previous.Ended.ConfigureAwait(false));

            try
            {
                return await OpenAsync(token).ConfigureAwait(false);
            }
            catch (Exception error) when (!token.IsCancellationRequested)
            {
                Publish(new DiscordEvent.ConnectionFailed(error));
                throw;
            }
        }, cancellationToken);

    public Task SetPresenceAsync(DiscordActivity activity, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(activity);
        return LockedAsync(token => SetPresenceCoreAsync(activity, token), cancellationToken);
    }

    /// <summary>Waits for the Discord desktop app to become available, retrying transport failures until canceled.</summary>
    public async Task<DiscordConnection> WaitForConnectionAsync(CancellationToken cancellationToken)
    {
        int delay = InitialRetryDelayMilliseconds;
        while (true)
        {
            try
            {
                return await ConnectAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception error) when (!cancellationToken.IsCancellationRequested &&
                (error is IOException and not DiscordRpcException or TimeoutException))
            {
                await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
                delay = Math.Min(delay * 2, MaximumRetryDelayMilliseconds);
            }
        }
    }

    /// <summary>Atomically updates the last acknowledged activity using a synchronous transformation.</summary>
    public Task UpdatePresenceAsync(Func<DiscordActivity, DiscordActivity> update,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(update);
        return LockedAsync(token =>
        {
            RequireSession();
            DiscordActivity activity = update(CurrentPresence ?? DiscordActivity.Create())
                ?? throw new ArgumentException("Return an activity, or call ClearPresenceAsync.", nameof(update));
            return SetPresenceCoreAsync(activity, token);
        }, cancellationToken);
    }

    public Task ClearPresenceAsync(CancellationToken cancellationToken = default) =>
        LockedAsync(token => SetPresenceCoreAsync(null, token), cancellationToken);

    public Task SetSubscriptionsAsync(ActivitySubscription subscriptions, CancellationToken cancellationToken = default) =>
        ChangeSubscriptionsAsync(subscriptions, _ => subscriptions, cancellationToken);

    public Task SubscribeAsync(ActivitySubscription subscriptions, CancellationToken cancellationToken = default) =>
        ChangeSubscriptionsAsync(subscriptions, current => current | subscriptions, cancellationToken);

    public Task UnsubscribeAsync(ActivitySubscription subscriptions, CancellationToken cancellationToken = default) =>
        ChangeSubscriptionsAsync(subscriptions, current => current & ~subscriptions, cancellationToken);

    public Task RespondToJoinRequestAsync(DiscordUser user, bool accept, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(user);
        return RespondToJoinRequestAsync(user.Id, accept, cancellationToken);
    }

    public Task RespondToJoinRequestAsync(string userId, bool accept, CancellationToken cancellationToken = default)
    {
        ValidateId(userId, nameof(userId));
        return LockedAsync(async token =>
        {
            string command = accept ? "SEND_ACTIVITY_JOIN_INVITE" : "CLOSE_ACTIVITY_REQUEST";
            await RequestAsync(RequireSession(), command, null, nonce => JsonSerializer.SerializeToUtf8Bytes(
                new UserCommand(command, nonce, new(userId)), RpcJson.Default.UserCommand), token).ConfigureAwait(false);
        }, cancellationToken);
    }

    /// <summary>Reapplies the last acknowledged subscriptions and activity to the current session.</summary>
    public Task SynchronizeAsync(CancellationToken cancellationToken = default) =>
        LockedAsync(token => RestoreAsync(RequireSession(), token), cancellationToken);

    /// <summary>Stops reconnecting and closes the IPC connection, clearing presence when configured.</summary>
    public async Task DisconnectAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        await CancelReconnectAsync().ConfigureAwait(false);
        await LockedAsync(DisconnectCoreAsync, cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        await CancelReconnectAsync().ConfigureAwait(false);
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_disposed)
                return;
            _disposed = true;
            await DisconnectCoreAsync(CancellationToken.None).ConfigureAwait(false);
        }
        finally
        {
            if (_disposed)
                _events.Writer.TryComplete();
            _gate.Release();
        }
    }

    private async Task<DiscordConnection> OpenAsync(CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(_options.ConnectTimeout);
        RpcSession? candidate = null;
        try
        {
            Stream stream = _options.Transport is { } transport
                ? await transport(timeout.Token).ConfigureAwait(false)
                : await DiscordIpc.ConnectAsync(_options, timeout.Token).ConfigureAwait(false);
            candidate = new RpcSession(stream, Publish);
            Publish(new DiscordEvent.TransportConnected());
            DiscordConnection connection = await candidate.StartAsync(ApplicationId, timeout.Token).ConfigureAwait(false);
            if (_hasConnected)
                await RestoreAsync(candidate, timeout.Token).ConfigureAwait(false);
            else
                await ApplyInitialStateAsync(candidate, timeout.Token).ConfigureAwait(false);
            if (!candidate.IsOpen)
                throw await candidate.Ended.ConfigureAwait(false) ?? new IOException("Discord IPC closed during connection setup.");
            _disconnectReported = false;
            Volatile.Write(ref _connection, connection);
            Volatile.Write(ref _session, candidate);
            Publish(new DiscordEvent.Ready(connection));
            _ = ObserveSessionAsync(candidate);
            return connection;
        }
        catch (OperationCanceledException error) when (!token.IsCancellationRequested)
        {
            if (candidate is not null)
                await candidate.StopAsync().ConfigureAwait(false);
            throw new TimeoutException("Timed out connecting to Discord IPC. Check that the desktop app is running and responsive.", error);
        }
        catch
        {
            if (candidate is not null)
                await candidate.StopAsync().ConfigureAwait(false);
            throw;
        }
    }

    private async Task ObserveSessionAsync(RpcSession session)
    {
        Exception? reason = await session.Ended.ConfigureAwait(false);
        using var reconnect = new CancellationTokenSource();
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_disposed || _session != session)
                return;
            Volatile.Write(ref _connection, null);
            PublishDisconnected(reason);
            if (!_options.AutoReconnect)
                return;
            Volatile.Write(ref _reconnectDelay, reconnect);
        }
        finally
        {
            _gate.Release();
        }

        try
        {
            int delay = InitialRetryDelayMilliseconds;
            while (true)
            {
                await Task.Delay(delay, reconnect.Token).ConfigureAwait(false);
                await _gate.WaitAsync(reconnect.Token).ConfigureAwait(false);
                try
                {
                    if (_disposed || _session != session)
                        return;
                    try
                    {
                        await OpenAsync(reconnect.Token).ConfigureAwait(false);
                        return;
                    }
                    catch (Exception error)
                    {
                        if (reconnect.IsCancellationRequested)
                            return;
                        Publish(new DiscordEvent.ConnectionFailed(error));
                    }
                }
                finally
                {
                    _gate.Release();
                }
                delay = Math.Min(delay * 2, MaximumRetryDelayMilliseconds);
            }
        }
        catch (OperationCanceledException) when (reconnect.IsCancellationRequested)
        {
        }
        finally
        {
            await _gate.WaitAsync().ConfigureAwait(false);
            if (_reconnectDelay == reconnect)
                Volatile.Write(ref _reconnectDelay, null);
            _gate.Release();
        }
    }

    private async Task CancelReconnectAsync()
    {
        CancellationTokenSource? reconnect = Volatile.Read(ref _reconnectDelay);
        if (reconnect is null)
            return;

        try
        {
            await reconnect.CancelAsync().ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
            // The observer finished between reading and canceling its token source.
        }
    }

    private async Task DisconnectCoreAsync(CancellationToken token)
    {
        await CancelReconnectAsync().ConfigureAwait(false);
        RpcSession? session = _session;
        if (session is null)
            return;
        Volatile.Write(ref _session, null);
        Volatile.Write(ref _connection, null);

        try
        {
            if (session.IsOpen)
                await CloseSessionAsync(session, token).ConfigureAwait(false);
        }
        catch (DiscordRpcException)
        {
            // A command rejection is already in the event queue. A peer close is reported below.
        }
        catch (Exception error) when (error is IOException or TimeoutException or InvalidDataException)
        {
            if (!session.Ended.IsCompletedSuccessfully || session.Ended.Result is null)
                Publish(new DiscordEvent.Error(new DiscordRpcException(error.Message)));
        }
        finally
        {
            await session.StopAsync().ConfigureAwait(false);
            PublishDisconnected(await session.Ended.ConfigureAwait(false));
        }
    }

    private async Task CloseSessionAsync(RpcSession session, CancellationToken token)
    {
        try
        {
            if (_options.ClearOnDisconnect && CurrentPresence is not null)
                await SendActivityAsync(session, null, token).ConfigureAwait(false);
        }
        finally
        {
            if (session.IsOpen && !token.IsCancellationRequested)
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                timeout.CancelAfter(_options.CommandTimeout);
                try
                {
                    await session.CloseAsync(ApplicationId, timeout.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException error) when (!token.IsCancellationRequested)
                {
                    throw new TimeoutException("Timed out sending the Discord IPC close frame.", error);
                }
            }
        }
    }

    private async Task SetPresenceCoreAsync(DiscordActivity? activity, CancellationToken token)
    {
        RpcSession session = RequireSession();
        ActivityPayload? payload = activity?.ToPayload();
        byte[] key = JsonSerializer.SerializeToUtf8Bytes(payload, RpcJson.Default.ActivityPayload);
        if (_options.SkipIdenticalPresence && _hasSentActivity && key.AsSpan().SequenceEqual(_lastActivity))
            return;

        JsonElement data = await SendActivityAsync(session, payload, token).ConfigureAwait(false);
        _lastActivity = key;
        _hasSentActivity = true;
        AcknowledgePresence(activity, data);
    }

    private Task<JsonElement> SendActivityAsync(RpcSession session, ActivityPayload? activity, CancellationToken token) =>
        SendCommandAsync(session, "SET_ACTIVITY", null, new(_options.ProcessId, activity), token);

    private Task ChangeSubscriptionsAsync(ActivitySubscription input, Func<ActivitySubscription, ActivitySubscription> update,
        CancellationToken cancellationToken)
    {
        ValidateSubscriptions(input, "subscriptions");

        return LockedAsync(async token =>
        {
            RpcSession session = RequireSession();
            ActivitySubscription target = update(Subscription);
            foreach ((ActivitySubscription flag, string name) in SubscriptionNames)
            {
                bool subscribe = target.HasFlag(flag);
                if (Subscription.HasFlag(flag) == subscribe)
                    continue;
                await SendCommandAsync(session, subscribe ? "SUBSCRIBE" : "UNSUBSCRIBE", name, null, token).ConfigureAwait(false);
                Volatile.Write(ref _subscriptions, (int)(subscribe ? Subscription | flag : Subscription & ~flag));
                Publish(new DiscordEvent.SubscriptionChanged(flag, subscribe));
            }
        }, cancellationToken);
    }

    private async Task ApplyInitialStateAsync(RpcSession session, CancellationToken token)
    {
        await RestoreSubscriptionsAsync(session, _options.InitialSubscriptions, token).ConfigureAwait(false);
        if (_options.InitialPresence is { } initial)
        {
            ActivityPayload activity = initial.ToPayload();
            JsonElement data = await SendActivityAsync(session, activity, token).ConfigureAwait(false);
            _lastActivity = JsonSerializer.SerializeToUtf8Bytes(activity, RpcJson.Default.ActivityPayload);
            _hasSentActivity = true;
            AcknowledgePresence(initial, data);
        }
        Volatile.Write(ref _subscriptions, (int)_options.InitialSubscriptions);
        _hasConnected = true;
    }

    private async Task RestoreAsync(RpcSession session, CancellationToken token)
    {
        await RestoreSubscriptionsAsync(session, Subscription, token).ConfigureAwait(false);
        if (_hasSentActivity)
        {
            DiscordActivity? activity = CurrentPresence;
            JsonElement data = await SendActivityAsync(session, activity?.ToPayload(), token).ConfigureAwait(false);
            AcknowledgePresence(activity, data);
        }
    }

    private void AcknowledgePresence(DiscordActivity? activity, JsonElement data)
    {
        DiscordActivityDetails? details = activity is null ? null : DiscordActivityDetails.Read(data);
        Volatile.Write(ref _presence, activity is null ? null : new(activity, details));
        Publish(new DiscordEvent.PresenceUpdated(activity, data) { Details = details });
    }

    private async Task RestoreSubscriptionsAsync(RpcSession session, ActivitySubscription subscriptions, CancellationToken token)
    {
        foreach ((ActivitySubscription flag, string name) in SubscriptionNames)
        {
            if (subscriptions.HasFlag(flag))
                await SendCommandAsync(session, "SUBSCRIBE", name, null, token).ConfigureAwait(false);
        }
    }

    private Task<JsonElement> SendCommandAsync(RpcSession session, string command, string? kind, CommandArguments? arguments,
        CancellationToken token) => RequestAsync(session, command, kind, nonce => JsonSerializer.SerializeToUtf8Bytes(
            new Command(command, nonce, kind, arguments), RpcJson.Default.Command), token);

    private async Task<JsonElement> RequestAsync(RpcSession session, string command, string? kind, Func<string, byte[]> encode,
        CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(_options.CommandTimeout);
        try
        {
            return await session.RequestAsync(command, kind, encode, timeout.Token).ConfigureAwait(false);
        }
        catch (CommandRejectedException error)
        {
            throw error.Error;
        }
        catch (OperationCanceledException error) when (!token.IsCancellationRequested)
        {
            throw new TimeoutException($"Discord did not acknowledge {command} in time.", error);
        }
    }

    private RpcSession RequireSession() =>
        _session is { IsOpen: true } session && _connection is not null
            ? session : throw new InvalidOperationException("Discord is disconnected. Call ConnectAsync or wait for reconnect.");

    private async Task<T> LockedAsync<T>(Func<CancellationToken, Task<T>> action, CancellationToken token)
    {
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return await action(token).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    private Task LockedAsync(Func<CancellationToken, Task> action, CancellationToken token) =>
        LockedAsync(async cancellationToken =>
        {
            await action(cancellationToken).ConfigureAwait(false);
            return true;
        }, token);

    private void Publish(DiscordEvent notification) => _events.Writer.TryWrite(notification);

    private void PublishDisconnected(Exception? reason)
    {
        if (_disconnectReported)
            return;
        _disconnectReported = true;
        Publish(new DiscordEvent.Disconnected(reason));
    }

    internal static void ValidateSubscriptions(ActivitySubscription subscriptions, string parameter)
    {
        const ActivitySubscription all = ActivitySubscription.Join | ActivitySubscription.Spectate |
            ActivitySubscription.JoinRequest | ActivitySubscription.Invite;
        if ((subscriptions & ~all) != ActivitySubscription.None)
            throw new ArgumentOutOfRangeException(parameter);
    }

    internal static void ValidateId(string id, [CallerArgumentExpression(nameof(id))] string? parameter = null)
    {
        ArgumentNullException.ThrowIfNull(id, parameter);
        if (!ulong.TryParse(id, out ulong value) || value == 0 || !id.All(char.IsAsciiDigit))
            throw new ArgumentException("Use a nonzero numeric ID.", parameter);
    }
}
