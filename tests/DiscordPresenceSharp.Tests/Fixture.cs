using System.Buffers.Binary;
using System.IO.Pipes;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace DiscordPresenceSharp.Tests;

// Independent server-side codec. Its assertions pin the wire contract independently of the library serializer.
internal sealed class Fixture : IAsyncDisposable
{
    private readonly CancellationTokenSource _deadline = new(TimeSpan.FromSeconds(15));
    private readonly NamedPipeServerStream? _pipe;
    private readonly Socket? _listener;
    private readonly string? _path;

    internal Fixture(bool useUnixSocket = false, string? discoveryDirectory = null)
    {
        if (OperatingSystem.IsWindows() && !useUnixSocket)
        {
            string name = $"discord-presence-tests-{Guid.NewGuid():N}";
            _pipe = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous);
            Transport = token => DiscordIpc.OpenPipeAsync(name, token);
        }
        else
        {
            string root = Environment.GetEnvironmentVariable("DPS_TEST_SOCKET_DIRECTORY") ?? ".";
            _path = discoveryDirectory is null
                ? Path.Combine(root, $"dps-{Guid.NewGuid():N}"[..20] + ".sock")
                : Path.Combine(discoveryDirectory, "discord-ipc-8");
            _listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            _listener.Bind(new UnixDomainSocketEndPoint(_path));
            _listener.Listen();
            Transport = token => DiscordIpc.OpenSocketAsync(_path, token);
        }
    }

    internal DiscordTransport Transport { get; }
    internal CancellationToken Token => _deadline.Token;
    internal Stream Stream { get; private set; } = Stream.Null;

    internal async Task AcceptAsync()
    {
        if (_pipe is not null)
        {
            await _pipe.WaitForConnectionAsync(Token);
            Stream = _pipe;
        }
        else
        {
            Stream = new NetworkStream(await _listener!.AcceptAsync(Token), ownsSocket: true);
        }
    }

    internal async Task ReadyAsync(bool fragmented = false, string cdnHost = "cdn.discordapp.com")
    {
        (int operation, JsonElement handshake) = await ReadJsonAsync();
        Assert.Equal(0, operation);
        Assert.Equal(1, handshake.GetProperty("v").GetInt32());
        Assert.Equal("123456789", handshake.GetProperty("client_id").GetString());
        await WriteAsync(1, $$$"""
            {"cmd":"DISPATCH","evt":"READY","data":{"v":1,"config":{"cdn_host":{{{JsonSerializer.Serialize(cdnHost)}}}},
            "user":{"id":"234567890","username":"pilot","global_name":"Pilot","discriminator":"0","avatar":"a_test"} } }
            """, fragmented);
    }

    internal async Task<JsonElement> CommandAsync(string name)
    {
        (int operation, JsonElement message) = await ReadJsonAsync();
        Assert.Equal(1, operation);
        Assert.Equal(name, message.GetProperty("cmd").GetString());
        Assert.False(string.IsNullOrEmpty(message.GetProperty("nonce").GetString()));
        return message;
    }

    internal Task AckAsync(JsonElement command, string? data = null)
    {
        data ??= command.TryGetProperty("evt", out JsonElement kind) ? $$"""{"evt":{{kind.GetRawText()}} }""" : "null";
        return WriteAsync(1, $$"""{"cmd":{{command.GetProperty("cmd").GetRawText()}},"nonce":{{command.GetProperty("nonce").GetRawText()}},"data":{{data}}}""");
    }

    internal async Task<(int Opcode, JsonElement Payload)> ReadJsonAsync()
    {
        (int opcode, byte[] payload) = await ReadAsync();
        using JsonDocument document = JsonDocument.Parse(payload);
        return (opcode, document.RootElement.Clone());
    }

    internal async Task<(int Opcode, byte[] Payload)> ReadAsync()
    {
        var header = new byte[8];
        await Stream.ReadExactlyAsync(header, Token);
        int length = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(4));
        Assert.InRange(length, 0, 64 * 1024);
        var payload = new byte[length];
        await Stream.ReadExactlyAsync(payload, Token);
        return (BinaryPrimitives.ReadInt32LittleEndian(header), payload);
    }

    internal async Task WriteAsync(int opcode, string content, bool fragmented = false)
    {
        byte[] body = Encoding.UTF8.GetBytes(content);
        var frame = new byte[8 + body.Length];
        BinaryPrimitives.WriteInt32LittleEndian(frame, opcode);
        BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(4), body.Length);
        body.CopyTo(frame, 8);
        if (!fragmented)
        {
            await Stream.WriteAsync(frame, Token);
            return;
        }

        for (int offset = 0; offset < frame.Length; offset += 3)
            await Stream.WriteAsync(frame.AsMemory(offset, Math.Min(3, frame.Length - offset)), Token);
    }

    public async ValueTask DisposeAsync()
    {
        await Stream.DisposeAsync();
        _pipe?.Dispose();
        _listener?.Dispose();
        _deadline.Dispose();
        if (_path is not null)
            File.Delete(_path);
    }
}
