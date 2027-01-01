using System.Buffers.Binary;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace DiscordPresenceSharp;

internal enum Opcode { Handshake, Frame, Close, Ping, Pong }

internal readonly record struct RpcFrame(Opcode Opcode, byte[] Payload)
{
    internal const int MaximumPayloadLength = 64 * 1024;

    internal static async ValueTask<RpcFrame> ReadAsync(Stream stream, CancellationToken cancellationToken)
    {
        var header = new byte[8];
        await stream.ReadExactlyAsync(header, cancellationToken).ConfigureAwait(false);
        var opcode = (Opcode)BinaryPrimitives.ReadInt32LittleEndian(header);
        int length = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(4));
        if (!Enum.IsDefined(opcode) || length < 0 || length > MaximumPayloadLength)
            throw new InvalidDataException("Discord sent an invalid IPC frame header.");

        var payload = new byte[length];
        await stream.ReadExactlyAsync(payload, cancellationToken).ConfigureAwait(false);
        return new(opcode, payload);
    }

    internal static async ValueTask WriteAsync(Stream stream, Opcode opcode, ReadOnlyMemory<byte> payload,
        CancellationToken cancellationToken)
    {
        if (payload.Length > MaximumPayloadLength)
            throw new ArgumentException("The IPC payload exceeds the frame limit.", nameof(payload));

        var frame = new byte[8 + payload.Length];
        BinaryPrimitives.WriteInt32LittleEndian(frame, (int)opcode);
        BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(4), payload.Length);
        payload.CopyTo(frame.AsMemory(8));
        await stream.WriteAsync(frame, cancellationToken).ConfigureAwait(false);
        await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
    }
}

internal sealed record Handshake([property: JsonPropertyName("v")] int Version, string ClientId);
internal sealed record Command(string Cmd, string Nonce, string? Evt, CommandArguments? Args);
internal sealed record CommandArguments(
    int? Pid = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] ActivityPayload? Activity = null);
internal sealed record UserCommand(string Cmd, string Nonce, UserArguments Args);
internal sealed record UserArguments(string UserId);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(Handshake))]
[JsonSerializable(typeof(Command))]
[JsonSerializable(typeof(UserCommand))]
[JsonSerializable(typeof(DiscordUser))]
[JsonSerializable(typeof(DiscordConfiguration))]
internal sealed partial class RpcJson : JsonSerializerContext;

internal static class JsonFields
{
    internal static JsonElement Field(this JsonElement json, string name) =>
        json.ValueKind == JsonValueKind.Object && json.TryGetProperty(name, out JsonElement value) ? value : default;

    internal static string? String(this JsonElement json, string name)
    {
        JsonElement value = json.Field(name);
        return value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    }

    internal static int? Number(this JsonElement json, string name)
    {
        JsonElement value = json.Field(name);
        return value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out int number) ? number : null;
    }
}
