using System.Text.Json;

namespace DiscordPresenceSharp;

internal sealed class RpcSession(Stream stream, Action<DiscordEvent> publish)
{
    private sealed record Pending(string Command, string Nonce, TaskCompletionSource<Reply> Completion);
    private readonly record struct Reply(JsonElement Data, DiscordRpcException? Error = null);

    private readonly TaskCompletionSource<DiscordConnection> _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource<Exception?> _ended = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly SemaphoreSlim _writer = new(1, 1);
    private Pending? _pending;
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
        catch
        {
            await StopAsync().ConfigureAwait(false);
            _ = _ready.Task.Exception;
            throw;
        }
    }

    internal async Task<JsonElement> RequestAsync(string command, Func<string, byte[]> encode, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        string nonce = Guid.NewGuid().ToString("N");
        byte[] payload = encode(nonce);
        var pending = new Pending(command, nonce, new(TaskCreationOptions.RunContinuationsAsynchronously));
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
        catch
        {
            // A partial write or an unacknowledged mutation makes this session unsafe to reuse.
            await StopAsync().ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            throw;
        }
        finally
        {
            Interlocked.CompareExchange(ref _pending, null, pending);
        }

        if (reply.Error is { } error)
            throw new CommandRejectedException(error);
        return reply.Data;
    }

    internal async Task StopAsync()
    {
        if (Interlocked.Exchange(ref _stopping, 1) == 0)
            stream.Dispose();
        await _ended.Task.ConfigureAwait(false);
    }

    internal Task CloseAsync(string applicationId, CancellationToken token) =>
        SendAsync(Opcode.Close, JsonSerializer.SerializeToUtf8Bytes(new Handshake(1, applicationId),
            RpcJson.Default.Handshake), token);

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
            if (Volatile.Read(ref _stopping) == 0)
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
        if (json.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("Discord IPC messages must be JSON objects.");

        string? command = json.String("cmd");
        string? kind = json.String("evt");
        string? nonce = json.String("nonce");
        JsonElement data = json.Field("data").Clone();
        publish(new DiscordEvent.Message(command, kind, nonce, data));

        if (kind == "ERROR")
        {
            DiscordRpcException error = ReadError(data, command);
            publish(new DiscordEvent.Error(error));
            if (nonce is not null && Volatile.Read(ref _pending) is { } rejected && nonce == rejected.Nonce)
                rejected.Completion.TrySetResult(new(data, error));
            else if (!_ready.Task.IsCompleted)
                _ready.TrySetException(error);
            return;
        }

        if (nonce is not null && Volatile.Read(ref _pending) is { } pending &&
            nonce == pending.Nonce && command == pending.Command)
        {
            pending.Completion.TrySetResult(new(data));
            return;
        }

        if (command != "DISPATCH")
            return;

        if (kind == "READY" && !_ready.Task.IsCompleted)
        {
            DiscordUser user = ReadUser(data.Field("user"))
                ?? throw new InvalidDataException("Discord READY did not include a valid user.");
            JsonElement configuration = data.Field("config");
            DiscordConfiguration? config = configuration.ValueKind == JsonValueKind.Object
                ? configuration.Deserialize(RpcJson.Default.DiscordConfiguration) : null;
            _ready.TrySetResult(new(user, config, data.Number("v") ?? 1));
        }
        else if (kind == "ACTIVITY_JOIN" && data.String("secret") is { } join)
            publish(new DiscordEvent.Join(join));
        else if (kind == "ACTIVITY_SPECTATE" && data.String("secret") is { } spectate)
            publish(new DiscordEvent.Spectate(spectate));
        else if (kind == "ACTIVITY_JOIN_REQUEST" && ReadUser(data.Field("user")) is { } requester)
            publish(new DiscordEvent.JoinRequest(requester));
    }

    private static DiscordUser? ReadUser(JsonElement value) =>
        value.String("id") is not null && value.String("username") is not null
            ? value.Deserialize(RpcJson.Default.DiscordUser) : null;

    private static DiscordRpcException ReadError(JsonElement data, string? command) =>
        new(data.String("message") ?? data.String("reason") ?? "Discord closed or rejected the RPC operation.",
            data.Number("code"), command);
}

internal sealed class CommandRejectedException(DiscordRpcException error) : Exception(error.Message, error)
{
    internal DiscordRpcException Error { get; } = error;
}
