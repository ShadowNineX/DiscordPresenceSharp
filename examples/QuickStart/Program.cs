using DiscordPresenceSharp;

if (args.Length != 1)
{
    Console.Error.WriteLine("Usage: QuickStart <Discord application ID>");
    return 2;
}

using var quitting = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    quitting.Cancel();
};

try
{
    var activity = DiscordActivity.Create()
        .WithDetails("Building a new project")
        .WithState("In the workshop")
        .WithTimestamps(DateTimeOffset.UtcNow);
    await using var client = new DiscordPresenceClient(args[0], new() { InitialPresence = activity });
    DiscordConnection connection = await client.ConnectAsync(quitting.Token);
    Console.WriteLine($"Presence acknowledged by Discord for {connection.User.DisplayName}. Press Ctrl+C to clear it.");
    bool reconnecting = false;
    try
    {
        await foreach (DiscordEvent notification in client.ReadEventsAsync(quitting.Token))
        {
            if (notification is DiscordEvent.Disconnected { Reason: not null })
                reconnecting = true;
            if (reconnecting && notification is DiscordEvent.Ready ready)
            {
                Console.WriteLine($"Reconnected to Discord as {ready.Connection.User.DisplayName}.");
                reconnecting = false;
            }
            ReportProblem(notification);
        }
    }
    catch (OperationCanceledException) when (quitting.IsCancellationRequested)
    {
    }

    await client.DisconnectAsync();
    bool shutdownFailed = false;
    while (client.TryReadEvent(out DiscordEvent? notification))
        shutdownFailed |= ReportProblem(notification, shuttingDown: true);
    return shutdownFailed ? 1 : 0;
}
catch (OperationCanceledException) when (quitting.IsCancellationRequested)
{
}
catch (ArgumentException error) when (error.ParamName == "applicationId")
{
    Console.Error.WriteLine("Use the numeric Discord Application ID from the Discord Developer Portal.");
    return 1;
}
catch (Exception error) when (error is IOException or InvalidDataException or TimeoutException or ArgumentException)
{
    Console.Error.WriteLine(error.Message);
    Console.Error.WriteLine("Check that the Discord desktop app is open and try again.");
    return 1;
}

return 0;

static bool ReportProblem(DiscordEvent? notification, bool shuttingDown = false)
{
    string? problem = notification switch
    {
        DiscordEvent.Disconnected { Reason: { } reason } => shuttingDown
            ? $"Discord disconnected during shutdown. {reason.Message}"
            : $"Discord disconnected. Reconnecting. {reason.Message}",
        DiscordEvent.ConnectionFailed failed => shuttingDown
            ? $"Discord connection failed. {failed.Reason.Message}"
            : $"Discord reconnect failed. Retrying. {failed.Reason.Message}",
        DiscordEvent.Error error => error.Exception.Message,
        _ => null
    };
    if (problem is null)
        return false;
    Console.Error.WriteLine(problem);
    return true;
}
