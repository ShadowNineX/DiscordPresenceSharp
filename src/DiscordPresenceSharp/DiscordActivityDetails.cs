using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace DiscordPresenceSharp;

public sealed record DiscordActivityAssets(string? LargeImage, string? LargeText, string? LargeUrl,
    string? SmallImage, string? SmallText, string? SmallUrl, string? InviteCoverImage);

public sealed record DiscordActivityParty(string? Id, int? Size, int? Capacity, PartyPrivacy? Privacy);

/// <summary>Button data supplied by Discord. A received button may contain only a label.</summary>
public sealed record DiscordActivityButton(string Label, string? Url);

/// <summary>Activity data returned by Discord in a publication acknowledgement or invitation.</summary>
public sealed record DiscordActivityDetails
{
    public string? Id { get; private init; }
    public string? ApplicationId { get; private init; }
    public string? Name { get; private init; }
    public ActivityType? Type { get; private init; }
    public StatusDisplayType? StatusDisplay { get; private init; }
    public string? Details { get; private init; }
    public string? DetailsUrl { get; private init; }
    public string? State { get; private init; }
    public string? StateUrl { get; private init; }
    public long? CreatedAtUnixMilliseconds { get; private init; }
    /// <summary>The start timestamp as supplied by Discord in the IPC response.</summary>
    public long? StartTimestamp { get; private init; }
    /// <summary>The end timestamp as supplied by Discord in the IPC response.</summary>
    public long? EndTimestamp { get; private init; }
    public DiscordActivityAssets? Assets { get; private init; }
    public DiscordActivityParty? Party { get; private init; }
    public ActivitySecrets? Secrets { get; private init; }
    public bool? Instance { get; private init; }
    public int? Flags { get; private init; }
    public ImmutableArray<DiscordActivityButton> Buttons { get; private init; } = [];

    internal static DiscordActivityDetails? Read(JsonElement data)
    {
        if (RpcJson.ReadObject(data, RpcJson.Default.ReceivedActivity) is not { } activity)
            return null;

        return new()
        {
            Id = activity.Id,
            ApplicationId = activity.ApplicationId,
            Name = activity.Name,
            Type = (ActivityType?)activity.Type,
            StatusDisplay = (StatusDisplayType?)activity.StatusDisplay,
            Details = activity.Details,
            DetailsUrl = activity.DetailsUrl,
            State = activity.State,
            StateUrl = activity.StateUrl,
            CreatedAtUnixMilliseconds = activity.CreatedAt,
            StartTimestamp = activity.Timestamps?.Start,
            EndTimestamp = activity.Timestamps?.End,
            Instance = activity.Instance,
            Flags = activity.Flags,
            Assets = activity.Assets is { } assets
                ? new(assets.LargeImage, assets.LargeText, assets.LargeUrl, assets.SmallImage, assets.SmallText,
                    assets.SmallUrl, assets.InviteCoverImage)
                : null,
            Party = activity.Party is { } party
                ? new(party.Id, party.Size is [var size, _] ? ReadInt(size) : null,
                    party.Size is [_, var capacity] ? ReadInt(capacity) : null, (PartyPrivacy?)party.Privacy)
                : null,
            Secrets = activity.Secrets is { } secrets ? new(secrets.Join, secrets.Spectate, secrets.Match) : null,
            Buttons = ReadButtons(activity.Buttons)
        };
    }

    private static int? ReadInt(JsonElement value) =>
        value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out int number) ? number : null;

    private static ImmutableArray<DiscordActivityButton> ReadButtons(JsonElement[]? buttons)
    {
        if (buttons is null)
            return [];

        var result = ImmutableArray.CreateBuilder<DiscordActivityButton>();
        foreach (JsonElement button in buttons)
        {
            if (button.ValueKind == JsonValueKind.String)
                result.Add(new(button.GetString()!, null));
            else if (RpcJson.ReadObject(button, RpcJson.Default.ReceivedButton) is { Label: { } label } action)
                result.Add(new(label, action.Url));
        }
        return result.ToImmutable();
    }
}

internal sealed record ReceivedActivity(
    [property: JsonPropertyName("id"), JsonConverter(typeof(OptionalJsonConverter<string>))] string? Id,
    [property: JsonPropertyName("application_id"), JsonConverter(typeof(OptionalJsonConverter<string>))] string? ApplicationId,
    [property: JsonPropertyName("name"), JsonConverter(typeof(OptionalJsonConverter<string>))] string? Name,
    [property: JsonPropertyName("type"), JsonConverter(typeof(OptionalJsonConverter<int?>))] int? Type,
    [property: JsonPropertyName("status_display_type"), JsonConverter(typeof(OptionalJsonConverter<int?>))] int? StatusDisplay,
    [property: JsonPropertyName("details"), JsonConverter(typeof(OptionalJsonConverter<string>))] string? Details,
    [property: JsonPropertyName("details_url"), JsonConverter(typeof(OptionalJsonConverter<string>))] string? DetailsUrl,
    [property: JsonPropertyName("state"), JsonConverter(typeof(OptionalJsonConverter<string>))] string? State,
    [property: JsonPropertyName("state_url"), JsonConverter(typeof(OptionalJsonConverter<string>))] string? StateUrl,
    [property: JsonPropertyName("created_at"), JsonConverter(typeof(OptionalJsonConverter<long?>))] long? CreatedAt,
    [property: JsonPropertyName("timestamps"), JsonConverter(typeof(OptionalJsonConverter<ReceivedTimestamps>))] ReceivedTimestamps? Timestamps,
    [property: JsonPropertyName("assets"), JsonConverter(typeof(OptionalJsonConverter<ReceivedAssets>))] ReceivedAssets? Assets,
    [property: JsonPropertyName("party"), JsonConverter(typeof(OptionalJsonConverter<ReceivedParty>))] ReceivedParty? Party,
    [property: JsonPropertyName("secrets"), JsonConverter(typeof(OptionalJsonConverter<ReceivedSecrets>))] ReceivedSecrets? Secrets,
    [property: JsonPropertyName("instance"), JsonConverter(typeof(OptionalJsonConverter<bool?>))] bool? Instance,
    [property: JsonPropertyName("flags"), JsonConverter(typeof(OptionalJsonConverter<int?>))] int? Flags,
    [property: JsonPropertyName("buttons"), JsonConverter(typeof(OptionalJsonConverter<JsonElement[]>))] JsonElement[]? Buttons);

internal sealed record ReceivedTimestamps(
    [property: JsonPropertyName("start"), JsonConverter(typeof(OptionalJsonConverter<long?>))] long? Start,
    [property: JsonPropertyName("end"), JsonConverter(typeof(OptionalJsonConverter<long?>))] long? End);

internal sealed record ReceivedAssets(
    [property: JsonPropertyName("large_image"), JsonConverter(typeof(OptionalJsonConverter<string>))] string? LargeImage,
    [property: JsonPropertyName("large_text"), JsonConverter(typeof(OptionalJsonConverter<string>))] string? LargeText,
    [property: JsonPropertyName("large_url"), JsonConverter(typeof(OptionalJsonConverter<string>))] string? LargeUrl,
    [property: JsonPropertyName("small_image"), JsonConverter(typeof(OptionalJsonConverter<string>))] string? SmallImage,
    [property: JsonPropertyName("small_text"), JsonConverter(typeof(OptionalJsonConverter<string>))] string? SmallText,
    [property: JsonPropertyName("small_url"), JsonConverter(typeof(OptionalJsonConverter<string>))] string? SmallUrl,
    [property: JsonPropertyName("invite_cover_image"), JsonConverter(typeof(OptionalJsonConverter<string>))] string? InviteCoverImage);

internal sealed record ReceivedParty(
    [property: JsonPropertyName("id"), JsonConverter(typeof(OptionalJsonConverter<string>))] string? Id,
    [property: JsonPropertyName("size"), JsonConverter(typeof(OptionalJsonConverter<JsonElement[]>))] JsonElement[]? Size,
    [property: JsonPropertyName("privacy"), JsonConverter(typeof(OptionalJsonConverter<int?>))] int? Privacy);

internal sealed record ReceivedSecrets(
    [property: JsonPropertyName("join"), JsonConverter(typeof(OptionalJsonConverter<string>))] string? Join,
    [property: JsonPropertyName("spectate"), JsonConverter(typeof(OptionalJsonConverter<string>))] string? Spectate,
    [property: JsonPropertyName("match"), JsonConverter(typeof(OptionalJsonConverter<string>))] string? Match);

internal sealed record ReceivedButton(
    [property: JsonPropertyName("label"), JsonConverter(typeof(OptionalJsonConverter<string>))] string? Label,
    [property: JsonPropertyName("url"), JsonConverter(typeof(OptionalJsonConverter<string>))] string? Url);
