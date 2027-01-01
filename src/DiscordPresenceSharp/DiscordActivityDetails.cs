using System.Collections.Immutable;
using System.Text.Json;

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
        if (data.ValueKind != JsonValueKind.Object)
            return null;

        JsonElement assets = data.Field("assets");
        JsonElement party = data.Field("party");
        JsonElement size = party.Field("size");
        JsonElement secrets = data.Field("secrets");
        JsonElement timestamps = data.Field("timestamps");
        bool hasPartySize = size.ValueKind == JsonValueKind.Array && size.GetArrayLength() == 2;
        return new()
        {
            Id = data.String("id"),
            ApplicationId = data.String("application_id"),
            Name = data.String("name"),
            Type = (ActivityType?)data.Number("type"),
            StatusDisplay = (StatusDisplayType?)data.Number("status_display_type"),
            Details = data.String("details"),
            DetailsUrl = data.String("details_url"),
            State = data.String("state"),
            StateUrl = data.String("state_url"),
            CreatedAtUnixMilliseconds = ReadLong(data.Field("created_at")),
            StartTimestamp = ReadLong(timestamps.Field("start")),
            EndTimestamp = ReadLong(timestamps.Field("end")),
            Instance = data.Field("instance").ValueKind switch
            {
                JsonValueKind.True => true,
                JsonValueKind.False => false,
                _ => null
            },
            Flags = data.Number("flags"),
            Assets = assets.ValueKind == JsonValueKind.Object
                ? new(assets.String("large_image"), assets.String("large_text"), assets.String("large_url"),
                    assets.String("small_image"), assets.String("small_text"), assets.String("small_url"),
                    assets.String("invite_cover_image"))
                : null,
            Party = party.ValueKind == JsonValueKind.Object
                ? new(party.String("id"), hasPartySize ? ReadInt(size[0]) : null, hasPartySize ? ReadInt(size[1]) : null,
                    (PartyPrivacy?)party.Number("privacy"))
                : null,
            Secrets = secrets.ValueKind == JsonValueKind.Object
                ? new(secrets.String("join"), secrets.String("spectate"), secrets.String("match"))
                : null,
            Buttons = ReadButtons(data.Field("buttons"))
        };
    }

    private static long? ReadLong(JsonElement value) =>
        value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out long number) ? number : null;

    private static int? ReadInt(JsonElement value) =>
        value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out int number) ? number : null;

    private static ImmutableArray<DiscordActivityButton> ReadButtons(JsonElement buttons)
    {
        if (buttons.ValueKind != JsonValueKind.Array)
            return [];

        var result = ImmutableArray.CreateBuilder<DiscordActivityButton>();
        foreach (JsonElement button in buttons.EnumerateArray())
        {
            string? label = button.ValueKind == JsonValueKind.String ? button.GetString() : button.String("label");
            if (label is not null)
                result.Add(new(label, button.String("url")));
        }
        return result.ToImmutable();
    }
}
