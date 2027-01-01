using System.Buffers.Binary;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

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

internal sealed record Handshake(
    [property: JsonPropertyName("v")] int Version,
    [property: JsonPropertyName("client_id")] string ClientId);
internal sealed record Command(
    [property: JsonPropertyName("cmd")] string Cmd,
    [property: JsonPropertyName("nonce")] string Nonce,
    [property: JsonPropertyName("evt")] string? Evt,
    [property: JsonPropertyName("args")] CommandArguments? Args);
internal sealed record CommandArguments(
    [property: JsonPropertyName("pid")] int? Pid = null,
    [property: JsonPropertyName("activity"), JsonIgnore(Condition = JsonIgnoreCondition.Never)] ActivityPayload? Activity = null);
internal sealed record UserCommand(
    [property: JsonPropertyName("cmd")] string Cmd,
    [property: JsonPropertyName("nonce")] string Nonce,
    [property: JsonPropertyName("args")] UserArguments Args);
internal sealed record UserArguments([property: JsonPropertyName("user_id")] string UserId);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    RespectRequiredConstructorParameters = false)]
[JsonSerializable(typeof(Handshake))]
[JsonSerializable(typeof(Command))]
[JsonSerializable(typeof(UserCommand))]
[JsonSerializable(typeof(DiscordUser))]
[JsonSerializable(typeof(DiscordConfiguration))]
[JsonSerializable(typeof(RpcMessage))]
[JsonSerializable(typeof(RpcErrorPayload))]
[JsonSerializable(typeof(RpcSubscriptionReply))]
[JsonSerializable(typeof(RpcReadyPayload))]
[JsonSerializable(typeof(RpcUserIdentity))]
[JsonSerializable(typeof(RpcSecretEvent))]
[JsonSerializable(typeof(RpcJoinRequest))]
[JsonSerializable(typeof(RpcInvite))]
[JsonSerializable(typeof(ReceivedActivity))]
[JsonSerializable(typeof(ReceivedButton))]
internal sealed partial class RpcJson : JsonSerializerContext
{
    internal static T? ReadObject<T>(JsonElement value, JsonTypeInfo<T> type) where T : class =>
        value.ValueKind == JsonValueKind.Object ? value.Deserialize(type) : null;
}
