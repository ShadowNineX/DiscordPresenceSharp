using System.IO.Pipes;
using System.Net.Sockets;

namespace DiscordPresenceSharp;

/// <summary>A factory which opens a fresh, owned, full-duplex Discord IPC stream.</summary>
public delegate ValueTask<Stream> DiscordTransport(CancellationToken cancellationToken);

public sealed record DiscordIpcOptions
{
    /// <summary>A specific Discord slot from 0 to 9, or null to discover automatically.</summary>
    public int? PipeIndex { get; init; }
    /// <summary>Overrides the directories searched for Unix sockets.</summary>
    public string? SocketDirectory { get; init; }
    public TimeSpan ConnectTimeout { get; init; } = TimeSpan.FromSeconds(4);
    public TimeSpan CommandTimeout { get; init; } = TimeSpan.FromSeconds(5);
    public bool AutoReconnect { get; init; } = true;
    public bool ClearOnDisconnect { get; init; } = true;
    public bool SkipIdenticalPresence { get; init; } = true;
    public int EventCapacity { get; init; } = 128;
    public int ProcessId { get; init; } = Environment.ProcessId;
    public DiscordActivity? InitialPresence { get; init; }
    public ActivitySubscription InitialSubscriptions { get; init; }
    public DiscordTransport? Transport { get; init; }

    internal void Validate()
    {
        if (PipeIndex is < 0 or > 9)
            throw new ArgumentOutOfRangeException(nameof(PipeIndex));
        if (SocketDirectory is not null && !Path.IsPathFullyQualified(SocketDirectory))
            throw new ArgumentException("Use an absolute Unix socket directory.", nameof(SocketDirectory));
        ValidateTimeout(ConnectTimeout, nameof(ConnectTimeout));
        ValidateTimeout(CommandTimeout, nameof(CommandTimeout));
        ArgumentOutOfRangeException.ThrowIfLessThan(EventCapacity, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(ProcessId, 1);
        DiscordPresenceClient.ValidateSubscriptions(InitialSubscriptions, nameof(InitialSubscriptions));
    }

    private static void ValidateTimeout(TimeSpan timeout, string parameter)
    {
        if (timeout <= TimeSpan.Zero || timeout > TimeSpan.FromMinutes(5))
            throw new ArgumentOutOfRangeException(parameter, "Use a timeout greater than zero and at most five minutes.");
    }
}

internal static class DiscordIpc
{
    internal static async ValueTask<Stream> ConnectAsync(DiscordIpcOptions options, CancellationToken token)
    {
        Exception? lastFailure = null;
        foreach (string endpoint in Endpoints(options))
        {
            token.ThrowIfCancellationRequested();
            using var attempt = CancellationTokenSource.CreateLinkedTokenSource(token);
            attempt.CancelAfter(TimeSpan.FromMilliseconds(150));
            try
            {
                return UsesNamedPipe(options)
                    ? await OpenPipeAsync(endpoint, attempt.Token).ConfigureAwait(false)
                    : await OpenSocketAsync(endpoint, attempt.Token).ConfigureAwait(false);
            }
            catch (Exception error) when (error is IOException or SocketException or ArgumentException or
                UnauthorizedAccessException or OperationCanceledException)
            {
                token.ThrowIfCancellationRequested();
                lastFailure = error;
            }
        }

        throw new IOException("Discord IPC was not found. Open the Discord desktop app and check the pipe or socket settings.",
            lastFailure);
    }

    internal static IEnumerable<string> Endpoints(DiscordIpcOptions options)
    {
        IEnumerable<int> slots = options.PipeIndex is { } configuredSlot ? [configuredSlot] : Enumerable.Range(0, 10);
        if (UsesNamedPipe(options))
            return slots.Select(index => $"discord-ipc-{index}");

        IEnumerable<string> roots = options.SocketDirectory is { } path ? [path] : UnixRoots();
        return from index in slots
               from root in roots
               select Path.Combine(root, $"discord-ipc-{index}");
    }

    private static bool UsesNamedPipe(DiscordIpcOptions options) =>
        OperatingSystem.IsWindows() && options.SocketDirectory is null;

    private static IEnumerable<string> UnixRoots()
    {
        string?[] paths = [
            Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR"), Environment.GetEnvironmentVariable("TMPDIR"),
            Environment.GetEnvironmentVariable("TMP"), Environment.GetEnvironmentVariable("TEMP"), "/tmp", "/temp"
        ];
        return paths.OfType<string>().Where(Path.IsPathFullyQualified)
            .SelectMany(root => new[] { root, Path.Combine(root, "app", "com.discordapp.Discord"),
                Path.Combine(root, "snap.discord"), Path.Combine(root, ".flatpak", "dev.vencord.Vesktop", "xdg-run"),
                Path.Combine(root, "app", "dev.vencord.Vesktop") })
            .Distinct(StringComparer.Ordinal);
    }

    internal static async ValueTask<Stream> OpenPipeAsync(string name, CancellationToken token)
    {
        var pipe = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous);
        try
        {
            await pipe.ConnectAsync(token).ConfigureAwait(false);
            return pipe;
        }
        catch
        {
            await pipe.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    internal static async ValueTask<Stream> OpenSocketAsync(string path, CancellationToken token)
    {
        var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        try
        {
            await socket.ConnectAsync(new UnixDomainSocketEndPoint(path), token).ConfigureAwait(false);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }
}
