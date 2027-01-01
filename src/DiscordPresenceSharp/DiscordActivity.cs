using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json.Serialization;

namespace DiscordPresenceSharp;

public enum ActivityType { Playing = 0, Listening = 2, Watching = 3, Competing = 5 }
public enum StatusDisplayType { Name, State, Details }
public enum PartyPrivacy { Private, Public }

public sealed record ActivityButton(string Label, string Url);
public sealed record ActivityAsset(string Key, string? Text = null, string? Url = null);
public sealed record ActivityParty(string Id, int Size, int Capacity, PartyPrivacy Privacy = PartyPrivacy.Private);
public sealed record ActivitySecrets(string? Join = null, string? Spectate = null, string? Match = null);

/// <summary>An immutable activity snapshot. Fluent methods return a new snapshot.</summary>
public sealed record DiscordActivity
{
    public static DiscordActivity Create() => new();

    public string? Name { get; private init; }
    public string? Details { get; private init; }
    public string? DetailsUrl { get; private init; }
    public string? State { get; private init; }
    public string? StateUrl { get; private init; }
    public ActivityType Type { get; private init; }
    public StatusDisplayType? StatusDisplay { get; private init; }
    public DateTimeOffset? Start { get; private init; }
    public DateTimeOffset? End { get; private init; }
    public ActivityAsset? LargeImage { get; private init; }
    public ActivityAsset? SmallImage { get; private init; }
    public string? InviteCoverImage { get; private init; }
    public ActivityParty? Party { get; private init; }
    public ActivitySecrets? Secrets { get; private init; }
    public bool? Instance { get; private init; }
    public ImmutableArray<ActivityButton> Buttons { get; private init; } = [];

    public DiscordActivity WithName(string? name) => this with { Name = Text(name) };

    public DiscordActivity WithDetails(string? details, string? url = null) =>
        this with { Details = Text(details), DetailsUrl = WebUrl(url) };

    public DiscordActivity WithState(string? state, string? url = null) =>
        this with { State = Text(state), StateUrl = WebUrl(url) };

    public DiscordActivity WithType(ActivityType type) => WithType(type, StatusDisplay);

    public DiscordActivity WithType(ActivityType type, StatusDisplayType? display)
    {
        if (!Enum.IsDefined(type))
            throw new ArgumentOutOfRangeException(nameof(type));
        if (display is { } value && !Enum.IsDefined(value))
            throw new ArgumentOutOfRangeException(nameof(display));
        return this with { Type = type, StatusDisplay = display };
    }

    public DiscordActivity WithStatusDisplay(StatusDisplayType? display) => WithType(Type, display);

    public DiscordActivity WithTimestamps(DateTimeOffset? start = null, DateTimeOffset? end = null)
    {
        if (start > end)
            throw new ArgumentException("The end timestamp must be at or after the start.", nameof(end));
        if (start < DateTimeOffset.UnixEpoch || end < DateTimeOffset.UnixEpoch)
            throw new ArgumentException("Activity timestamps must be at or after the Unix epoch.");
        return this with { Start = start, End = end };
    }

    public DiscordActivity WithLargeImage(ActivityAsset? image) => this with { LargeImage = Validate(image, nameof(LargeImage)) };
    public DiscordActivity WithSmallImage(ActivityAsset? image) => this with { SmallImage = Validate(image, nameof(SmallImage)) };

    /// <summary>Sets the uploaded asset key or external image URL for the game invite banner.</summary>
    public DiscordActivity WithInviteCoverImage(string? image)
    {
        if (image is not null)
            ArgumentException.ThrowIfNullOrWhiteSpace(image);
        return this with { InviteCoverImage = Text(image, 256) };
    }

    public DiscordActivity WithParty(ActivityParty? party)
    {
        if (party is not null)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(party.Id);
            Text(party.Id);
            if (party.Size < 1 || party.Capacity < party.Size || !Enum.IsDefined(party.Privacy))
                throw new ArgumentException("Party size must be between one and capacity, with a valid privacy setting.", nameof(party));
        }

        return this with { Party = party };
    }

    public DiscordActivity WithSecrets(ActivitySecrets? secrets)
    {
        if (secrets is not null)
        {
            Text(secrets.Join);
            Text(secrets.Spectate);
            Text(secrets.Match);
        }
        return this with { Secrets = secrets };
    }

    public DiscordActivity WithInstance(bool? instance = true) => this with { Instance = instance };

    public DiscordActivity WithButtons(params ReadOnlySpan<ActivityButton> buttons)
    {
        if (buttons.Length > 2)
            throw new ArgumentException("Discord allows up to two activity buttons.", nameof(buttons));

        foreach (ActivityButton button in buttons)
        {
            ArgumentNullException.ThrowIfNull(button);
            ArgumentException.ThrowIfNullOrWhiteSpace(button.Label);
            ArgumentException.ThrowIfNullOrWhiteSpace(button.Url);
            Text(button.Label, 32);
            WebUrl(button.Url);
        }

        return this with { Buttons = ImmutableArray.Create(buttons) };
    }

    internal ActivityPayload ToPayload() => new(
        Name, Details, DetailsUrl, State, StateUrl, Type, StatusDisplay,
        Start is not null || End is not null ? new(Start?.ToUnixTimeSeconds(), End?.ToUnixTimeSeconds()) : null,
        LargeImage is not null || SmallImage is not null || InviteCoverImage is not null
            ? new(LargeImage?.Key, LargeImage?.Text, LargeImage?.Url, SmallImage?.Key, SmallImage?.Text, SmallImage?.Url,
                InviteCoverImage)
            : null,
        Party is null ? null : new(Party.Id, [Party.Size, Party.Capacity], Party.Privacy),
        Secrets, Instance, Buttons.IsEmpty ? null : Buttons);

    private static ActivityAsset? Validate(ActivityAsset? image, string member)
    {
        if (image is null)
            return null;
        ArgumentException.ThrowIfNullOrWhiteSpace(image.Key, $"{member}.{nameof(image.Key)}");
        Text(image.Key, 256, $"{member}.{nameof(image.Key)}");
        Text(image.Text, parameter: $"{member}.{nameof(image.Text)}");
        WebUrl(image.Url, $"{member}.{nameof(image.Url)}");
        return image;
    }

    private static string? Text(string? value, int limit = 128,
        [CallerArgumentExpression(nameof(value))] string? parameter = null)
    {
        if (value is not null && Encoding.UTF8.GetByteCount(value) > limit)
            throw new ArgumentException($"This value must fit in {limit} UTF-8 bytes.", parameter);
        return value;
    }

    private static string? WebUrl(string? value, [CallerArgumentExpression(nameof(value))] string? parameter = null)
    {
        Text(value, 512, parameter);
        if (value is not null && (!Uri.TryCreate(value, UriKind.Absolute, out Uri? uri) ||
                                 uri.Scheme is not ("http" or "https") || uri.Host.Length == 0))
            throw new ArgumentException("Use an absolute HTTP or HTTPS URL.", parameter);
        return value;
    }
}

internal sealed record ActivityPayload(
    [property: JsonPropertyName("name")] string? Name,
    [property: JsonPropertyName("details")] string? Details,
    [property: JsonPropertyName("details_url")] string? DetailsUrl,
    [property: JsonPropertyName("state")] string? State,
    [property: JsonPropertyName("state_url")] string? StateUrl,
    [property: JsonPropertyName("type")] ActivityType Type,
    [property: JsonPropertyName("status_display_type")] StatusDisplayType? StatusDisplay,
    [property: JsonPropertyName("timestamps")] TimestampPayload? Timestamps,
    [property: JsonPropertyName("assets")] AssetsPayload? Assets,
    [property: JsonPropertyName("party")] PartyPayload? Party,
    [property: JsonPropertyName("secrets")] ActivitySecrets? Secrets,
    [property: JsonPropertyName("instance")] bool? Instance,
    [property: JsonPropertyName("buttons")] ImmutableArray<ActivityButton>? Buttons);

internal sealed record TimestampPayload(
    [property: JsonPropertyName("start")] long? Start,
    [property: JsonPropertyName("end")] long? End);
internal sealed record AssetsPayload(
    [property: JsonPropertyName("large_image")] string? LargeImage,
    [property: JsonPropertyName("large_text")] string? LargeText,
    [property: JsonPropertyName("large_url")] string? LargeUrl,
    [property: JsonPropertyName("small_image")] string? SmallImage,
    [property: JsonPropertyName("small_text")] string? SmallText,
    [property: JsonPropertyName("small_url")] string? SmallUrl,
    [property: JsonPropertyName("invite_cover_image")] string? InviteCoverImage);
internal sealed record PartyPayload(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("size")] int[] Size,
    [property: JsonPropertyName("privacy")] PartyPrivacy Privacy);
