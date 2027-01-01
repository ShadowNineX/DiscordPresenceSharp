using System.Text.Json;

namespace DiscordPresenceSharp;

internal sealed class RpcSession(Stream stream, Action<DiscordEvent> publish)
{
    private sealed record Pending(string Command, string Nonce, string? Event, TaskCompletionSource<Reply> Completion);
    private readonly record struct Reply(JsonElement Data, DiscordRpcException? Error = null);

    private readonly TaskCompletionSource<DiscordConnection> _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource<Exception?> _ended = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly SemaphoreSlim _writer = new(1, 1);
    private Pending? _pending;
    private string? _cdnHost;
    private bool _closing;
    private int _stopping;

    internal Task<Exception?> Ended => _ended.Task;
    internal bool IsOpen => Volatile.Read(ref _stopping) == 0 && !_ended.Task.IsCompleted;

    internal async Task<DiscordConnection> StartAsync(string applicationId, CancellationToken token)
    {
        _ = ReadLoopAsync();
        try
        {
            await SendAsync(Opcode.Handshake, JsonSerializer.SerializeToUtf8Bytes(new Handshake(1, applicationId),
                RpcJson.Default.Handshake), token).ConfigureAwait(false);
            return await _ready.Task.WaitAsync(token).ConfigureAwait(false);
        }
        catch (Exception error)
        {
            await StopAsync().ConfigureAwait(false);
            _ = _ready.Task.Exception;
            token.ThrowIfCancellationRequested();
            if (error is ObjectDisposedException)
                throw await Ended.ConfigureAwait(false) ?? new IOException("Discord IPC closed during the handshake.", error);
            throw;
        }
    }

    internal async Task<JsonElement> RequestAsync(string command, string? expectedEvent, Func<string, byte[]> encode,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        string nonce = Guid.NewGuid().ToString("N");
        byte[] payload = encode(nonce);
        var pending = new Pending(command, nonce, expectedEvent, new(TaskCreationOptions.RunContinuationsAsynchronously));
        if (Interlocked.CompareExchange(ref _pending, pending, null) is not null)
            throw new InvalidOperationException("Discord RPC requests must be serialized.");

        // An EOF before the pending request was installed must still wake the caller.
        Reply reply;
        try
        {
            if (!IsOpen)
                throw new IOException("The Discord IPC connection closed.");
            await SendAsync(Opcode.Frame, payload, token).ConfigureAwait(false);
            await Task.WhenAny(pending.Completion.Task, Ended).WaitAsync(token).ConfigureAwait(false);
            if (!pending.Completion.Task.IsCompleted)
                throw await Ended.ConfigureAwait(false) ?? new IOException("The Discord IPC connection closed.");
            reply = await pending.Completion.Task.ConfigureAwait(false);
        }
        catch (Exception error)
        {
            // A partial write or an unacknowledged mutation makes this session unsafe to reuse.
            await StopAsync().ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (error is ObjectDisposedException)
                throw await Ended.ConfigureAwait(false) ?? new IOException("Discord IPC closed during the request.", error);
            throw;
        }
        finally
        {
            Interlocked.CompareExchange(ref _pending, null, pending);
        }

        if (reply.Error is { } rejection)
            throw new CommandRejectedException(rejection);
        return reply.Data;
    }

    internal async Task StopAsync()
    {
        if (Interlocked.Exchange(ref _stopping, 1) == 0)
            stream.Dispose();
        await _ended.Task.ConfigureAwait(false);
    }

    internal Task CloseAsync(string applicationId, CancellationToken token)
    {
        Volatile.Write(ref _closing, true);
        return SendAsync(Opcode.Close, JsonSerializer.SerializeToUtf8Bytes(new Handshake(1, applicationId),
            RpcJson.Default.Handshake), token);
    }

    private async Task SendAsync(Opcode opcode, byte[] payload, CancellationToken token)
    {
        await _writer.WaitAsync(token).ConfigureAwait(false);
        try
        {
            await RpcFrame.WriteAsync(stream, opcode, payload, token).ConfigureAwait(false);
        }
        finally
        {
            _writer.Release();
        }
    }

    private async Task ReadLoopAsync()
    {
        Exception? reason = null;
        try
        {
            while (true)
            {
                RpcFrame frame = await RpcFrame.ReadAsync(stream, CancellationToken.None).ConfigureAwait(false);
                switch (frame.Opcode)
                {
                    case Opcode.Ping:
                        await SendAsync(Opcode.Pong, frame.Payload, CancellationToken.None).ConfigureAwait(false);
                        break;
                    case Opcode.Pong:
                        break;
                    case Opcode.Frame:
                        using (JsonDocument json = JsonDocument.Parse(frame.Payload))
                            HandleMessage(json.RootElement);
                        break;
                    case Opcode.Close:
                        using (JsonDocument json = JsonDocument.Parse(frame.Payload))
                            throw ReadError(json.RootElement, null);
                    default:
                        throw new InvalidDataException("Discord sent an unexpected IPC opcode.");
                }
            }
        }
        catch (Exception error)
        {
            if (Volatile.Read(ref _stopping) == 0 && !Volatile.Read(ref _closing))
                reason = error is JsonException ? new InvalidDataException("Discord sent malformed IPC JSON.", error) : error;
        }
        finally
        {
            try
            {
                stream.Dispose();
            }
            catch (Exception error)
            {
                reason ??= error;
            }
            _ready.TrySetException(reason ?? new IOException("Discord closed IPC before READY."));
            _ended.TrySetResult(reason);
        }
    }

    private void HandleMessage(JsonElement json)
    {
        RpcMessage message;
        try
        {
            message = RpcJson.ReadObject(json, RpcJson.Default.RpcMessage)
                ?? throw new InvalidDataException("Discord IPC messages must be JSON objects.");
        }
        catch (JsonException error) when (error.Path is "$.cmd" or "$.evt" or "$.nonce")
        {
            throw new InvalidDataException($"Discord IPC field '{error.Path[2..]}' must be a string or null.", error);
        }

        (string? command, string? kind, string? nonce, JsonElement data) = message;
        publish(new DiscordEvent.Message(command, kind, nonce, data));

        Pending? pending = Volatile.Read(ref _pending);
        if (nonce != pending?.Nonce || command != pending?.Command)
            pending = null;
        if (kind == "ERROR")
        {
            DiscordRpcException error = ReadError(data, command);
            publish(new DiscordEvent.Error(error));
            if (pending is not null)
                pending.Completion.TrySetResult(new(data, error));
            else if (!_ready.Task.IsCompleted && nonce is null && command is (null or "DISPATCH"))
                _ready.TrySetException(error);
            return;
        }

        if (pending is not null && (kind is null || kind == pending.Event))
        {
            if (pending.Event is { } expected &&
                RpcJson.ReadObject(data, RpcJson.Default.RpcSubscriptionReply)?.Event != expected)
                return;
            if (command == "SET_ACTIVITY" && data.ValueKind is not (JsonValueKind.Null or JsonValueKind.Object))
                throw new InvalidDataException("Discord SET_ACTIVITY reply must contain an activity object or null in data.");
            pending.Completion.TrySetResult(new(data));
            return;
        }

        if (command != "DISPATCH")
            return;

        if (kind == "READY" && !_ready.Task.IsCompleted)
        {
            RpcReadyPayload? ready = RpcJson.ReadObject(data, RpcJson.Default.RpcReadyPayload);
            DiscordConfiguration? config = RpcJson.ReadObject(ready?.Configuration ?? default, RpcJson.Default.DiscordConfiguration);
            _cdnHost = config?.CdnHost;
            DiscordUser user = ReadUser(ready?.User ?? default)
                ?? throw new InvalidDataException("Discord READY did not include a valid user.");
            _ready.TrySetResult(new(user, config, ready?.Version ?? 1));
        }
        else if (kind == "ACTIVITY_JOIN" && RpcJson.ReadObject(data, RpcJson.Default.RpcSecretEvent)?.Secret is { } join)
            publish(new DiscordEvent.Join(join));
        else if (kind == "ACTIVITY_SPECTATE" && RpcJson.ReadObject(data, RpcJson.Default.RpcSecretEvent)?.Secret is { } spectate)
            publish(new DiscordEvent.Spectate(spectate));
        else if (kind == "ACTIVITY_JOIN_REQUEST" && RpcJson.ReadObject(data, RpcJson.Default.RpcJoinRequest) is { } request &&
                 ReadUser(request.User) is { } requester)
            publish(new DiscordEvent.JoinRequest(requester));
        else if (kind == "ACTIVITY_INVITE" && RpcJson.ReadObject(data, RpcJson.Default.RpcInvite) is { Type: { } type } invite &&
                 ReadUser(invite.User) is { } inviter && DiscordActivityDetails.Read(invite.Activity) is { } activity &&
                 invite.ChannelId is { } channelId && invite.MessageId is { } messageId)
            publish(new DiscordEvent.ActivityInvite(type, inviter, activity, channelId, messageId));
    }

    private DiscordUser? ReadUser(JsonElement value)
    {
        if (RpcJson.ReadObject(value, RpcJson.Default.RpcUserIdentity) is not { Id: not null, Username: not null })
            return null;
        return value.Deserialize(RpcJson.Default.DiscordUser) is { } user ? user with { CdnHost = _cdnHost } : null;
    }

    private static DiscordRpcException ReadError(JsonElement data, string? command)
    {
        RpcErrorPayload? error = RpcJson.ReadObject(data, RpcJson.Default.RpcErrorPayload);
        return new(error?.Message ?? error?.Reason ?? "Discord closed or rejected the RPC operation.", error?.Code, command);
    }
}

internal sealed class CommandRejectedException(DiscordRpcException error) : Exception(error.Message, error)
{
    internal DiscordRpcException Error { get; } = error;
}
