using System.Text.Json;
using System.Text.Json.Serialization;

namespace DiscordPresenceSharp;

[Flags]
public enum ActivitySubscription { None = 0, Join = 1, Spectate = 2, JoinRequest = 4, Invite = 8 }

public enum AvatarFormat { Automatic, Png, Jpeg, Webp, Gif }

public sealed record AvatarDecoration(string Asset, [property: JsonPropertyName("sku_id")] string? SkuId);

public sealed record DiscordUser(
    string Id, string Username, string? Discriminator, string? GlobalName, string? Avatar, bool Bot,
    int Flags, int PublicFlags, int PremiumType,
    [property: JsonPropertyName("avatar_decoration_data")] AvatarDecoration? AvatarDecoration)
{
    public string? CdnHost { get; init; }
    public string DisplayName => GlobalName ?? Username;
    public bool IsAvatarAnimated => Avatar?.StartsWith("a_", StringComparison.Ordinal) == true;
    private string AvatarHost => Uri.CheckHostName(CdnHost) == UriHostNameType.Dns ? CdnHost! : "cdn.discordapp.com";

    public Uri GetAvatarUrl(AvatarFormat format = AvatarFormat.Automatic, int size = 128)
    {
        if (size is < 16 or > 4096 || (size & (size - 1)) != 0)
            throw new ArgumentOutOfRangeException(nameof(size), "Avatar size must be a power of two between 16 and 4096.");
        string extension = Extension(format, IsAvatarAnimated);
        if (Avatar is not null)
            return new Uri($"https://{AvatarHost}/avatars/{Uri.EscapeDataString(Id)}/{Uri.EscapeDataString(Avatar)}.{extension}?size={size}");
        ulong index = uint.TryParse(Discriminator, out uint tag) && tag != 0
            ? tag % 5
            : ulong.TryParse(Id, out ulong id) ? (id >> 22) % 6 : 0;
        return new Uri($"https://{AvatarHost}/embed/avatars/{index}.png");
    }

    public Uri? GetAvatarDecorationUrl(AvatarFormat format = AvatarFormat.Automatic) =>
        AvatarDecoration?.Asset is { Length: > 0 } asset
            ? new Uri($"https://{AvatarHost}/avatar-decoration-presets/{Uri.EscapeDataString(asset)}.{Extension(format, false)}")
            : null;

    private static string Extension(AvatarFormat format, bool animated) => format switch
    {
        AvatarFormat.Automatic => animated ? "gif" : "png",
        AvatarFormat.Png => "png",
        AvatarFormat.Jpeg => "jpg",
        AvatarFormat.Webp => "webp",
        AvatarFormat.Gif => "gif",
        _ => throw new ArgumentOutOfRangeException(nameof(format))
    };
}

public sealed record DiscordConfiguration(string? CdnHost, string? ApiEndpoint, string? Environment);
public sealed record DiscordConnection(DiscordUser User, DiscordConfiguration? Configuration, int ProtocolVersion);

public abstract record DiscordEvent
{
    public sealed record TransportConnected : DiscordEvent;
    public sealed record Ready(DiscordConnection Connection) : DiscordEvent;
    public sealed record Disconnected(Exception? Reason) : DiscordEvent;
    public sealed record ConnectionFailed(Exception Reason) : DiscordEvent;
    public sealed record PresenceUpdated(DiscordActivity? Activity, JsonElement Data) : DiscordEvent
    {
        public DiscordActivityDetails? Details { get; init; }
    }
    public sealed record SubscriptionChanged(ActivitySubscription Subscription, bool Subscribed) : DiscordEvent;
    public sealed record Join(string Secret) : DiscordEvent;
    public sealed record Spectate(string Secret) : DiscordEvent;
    public sealed record JoinRequest(DiscordUser User) : DiscordEvent;
    public sealed record ActivityInvite(int Type, DiscordUser User, DiscordActivityDetails Activity,
        string ChannelId, string MessageId) : DiscordEvent;
    public sealed record Error(DiscordRpcException Exception) : DiscordEvent;
    /// <summary>An incoming RPC message, including messages represented by typed events.</summary>
    public sealed record Message(string? Command, string? Event, string? Nonce, JsonElement Data) : DiscordEvent;
}

public sealed class DiscordRpcException(string message, int? code = null, string? command = null) : IOException(message)
{
    public int? Code { get; } = code;
    public string? Command { get; } = command;
}
