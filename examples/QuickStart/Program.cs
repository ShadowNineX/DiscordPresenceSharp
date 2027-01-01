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
    await using var client = new DiscordPresenceClient(args[0]);
    DiscordConnection connection = await client.ConnectAsync(quitting.Token);
    await client.SetPresenceAsync(DiscordActivity.Create()
        .WithDetails("Building a new project")
        .WithState("In the workshop")
        .WithTimestamps(DateTimeOffset.UtcNow), quitting.Token);
    Console.WriteLine($"Presence acknowledged by Discord for {connection.User.DisplayName}. Press Ctrl+C to clear it.");
    await Task.Delay(Timeout.InfiniteTimeSpan, quitting.Token);
}
catch (OperationCanceledException) when (quitting.IsCancellationRequested)
{
}
catch (Exception error) when (error is IOException or InvalidDataException or TimeoutException or ArgumentException)
{
    Console.Error.WriteLine(error.Message);
    return 1;
}

return 0;
