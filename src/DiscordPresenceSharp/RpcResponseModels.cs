using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace DiscordPresenceSharp;

internal sealed record RpcMessage(
    [property: JsonPropertyName("cmd")] string? Command,
    [property: JsonPropertyName("evt")] string? Event,
    [property: JsonPropertyName("nonce")] string? Nonce,
    [property: JsonPropertyName("data")] JsonElement Data);

internal sealed record RpcErrorPayload(
    [property: JsonPropertyName("message"), JsonConverter(typeof(OptionalJsonConverter<string>))] string? Message,
    [property: JsonPropertyName("reason"), JsonConverter(typeof(OptionalJsonConverter<string>))] string? Reason,
    [property: JsonPropertyName("code"), JsonConverter(typeof(OptionalJsonConverter<int?>))] int? Code);

internal sealed record RpcSubscriptionReply(
    [property: JsonPropertyName("evt"), JsonConverter(typeof(OptionalJsonConverter<string>))] string? Event);

internal sealed record RpcReadyPayload(
    [property: JsonPropertyName("v"), JsonConverter(typeof(OptionalJsonConverter<int?>))] int? Version,
    [property: JsonPropertyName("config")] JsonElement Configuration,
    [property: JsonPropertyName("user")] JsonElement User);

internal sealed record RpcUserIdentity(
    [property: JsonPropertyName("id"), JsonConverter(typeof(OptionalJsonConverter<string>))] string? Id,
    [property: JsonPropertyName("username"), JsonConverter(typeof(OptionalJsonConverter<string>))] string? Username);

internal sealed record RpcSecretEvent(
    [property: JsonPropertyName("secret"), JsonConverter(typeof(OptionalJsonConverter<string>))] string? Secret);

internal sealed record RpcJoinRequest([property: JsonPropertyName("user")] JsonElement User);

internal sealed record RpcInvite(
    [property: JsonPropertyName("type"), JsonConverter(typeof(OptionalJsonConverter<int?>))] int? Type,
    [property: JsonPropertyName("user")] JsonElement User,
    [property: JsonPropertyName("activity")] JsonElement Activity,
    [property: JsonPropertyName("channel_id"), JsonConverter(typeof(OptionalJsonConverter<string>))] string? ChannelId,
    [property: JsonPropertyName("message_id"), JsonConverter(typeof(OptionalJsonConverter<string>))] string? MessageId);

// Decode on a copy so a type mismatch can be skipped cleanly.
internal sealed class OptionalJsonConverter<T> : JsonConverter<T>
{
    public override T? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        var candidate = reader;
        try
        {
            T? value = JsonSerializer.Deserialize(ref candidate, (JsonTypeInfo<T>)options.GetTypeInfo(typeof(T)));
            reader = candidate;
            return value;
        }
        catch (JsonException)
        {
            reader.Skip();
            return default;
        }
    }

    public override void Write(Utf8JsonWriter writer, T value, JsonSerializerOptions options) =>
        JsonSerializer.Serialize(writer, value, (JsonTypeInfo<T>)options.GetTypeInfo(typeof(T)));
}
