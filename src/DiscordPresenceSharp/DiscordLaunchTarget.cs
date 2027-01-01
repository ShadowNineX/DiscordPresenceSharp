using System.Diagnostics;
using System.Runtime.Versioning;
using System.Text.Json;
using Microsoft.Win32;

namespace DiscordPresenceSharp;

/// <summary>A launch command for a Discord join link. Registration is explicit and per user.</summary>
public sealed record DiscordLaunchTarget
{
    private DiscordLaunchTarget(string? executablePath, string? steamAppId)
    {
        ExecutablePath = executablePath;
        SteamAppId = steamAppId;
    }

    public string? ExecutablePath { get; }
    public string? SteamAppId { get; }

    public static DiscordLaunchTarget ForExecutable(string executablePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(executablePath);
        if (!Path.IsPathFullyQualified(executablePath) || executablePath.Any(char.IsControl) ||
            executablePath.Contains('"', StringComparison.Ordinal))
            throw new ArgumentException("Use an absolute executable path without quotes or control characters.", nameof(executablePath));
        if (OperatingSystem.IsWindows() && !Path.GetExtension(executablePath).Equals(".exe", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Use an .exe file for Windows launch registration.", nameof(executablePath));
        return new(executablePath, null);
    }

    public static DiscordLaunchTarget ForSteam(string steamAppId, string? steamExecutable = null)
    {
        DiscordPresenceClient.ValidateId(steamAppId);
        return new(steamExecutable is null ? null : ForExecutable(steamExecutable).ExecutablePath, steamAppId);
    }
}

public sealed partial class DiscordPresenceClient
{
    /// <summary>Registers a per-user launch command for Discord join links on Windows, Linux, or macOS.</summary>
    public Task RegisterLaunchAsync(DiscordLaunchTarget target, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(target);
        return LockedAsync(token => LaunchRegistration.RegisterAsync(ApplicationId, target, token), cancellationToken);
    }
}

internal static class LaunchRegistration
{
    internal static async Task RegisterAsync(string applicationId, DiscordLaunchTarget target, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (target.ExecutablePath is { } path && !File.Exists(path))
            throw new FileNotFoundException("The selected launch executable does not exist.", path);

        if (OperatingSystem.IsWindows())
            RegisterWindows(applicationId, target);
        else if (OperatingSystem.IsLinux())
            await RegisterLinuxAsync(applicationId, target, token).ConfigureAwait(false);
        else if (OperatingSystem.IsMacOS())
            await RegisterMacAsync(applicationId, target, token).ConfigureAwait(false);
        else
            throw new PlatformNotSupportedException("Discord launch registration is supported on Windows, Linux and macOS.");
    }

    [SupportedOSPlatform("windows")]
    private static void RegisterWindows(string id, DiscordLaunchTarget target)
    {
        string? executable = target.ExecutablePath;
        if (target.SteamAppId is not null && executable is null)
        {
            using RegistryKey? steam = Registry.CurrentUser.OpenSubKey(@"Software\Valve\Steam");
            executable = steam?.GetValue("SteamExe") as string;
            if (executable is null || !File.Exists(executable))
                throw new IOException("Steam was not found. Supply the absolute path to Steam.exe.");
            DiscordLaunchTarget.ForExecutable(executable);
        }

        string command = target.SteamAppId is { } steamId
            ? $"\"{executable}\" \"steam://rungameid/{steamId}\""
            : $"\"{executable}\" \"%1\"";
        using RegistryKey scheme = Registry.CurrentUser.CreateSubKey($@"Software\Classes\discord-{id}");
        using RegistryKey open = scheme.CreateSubKey(@"shell\open\command");
        open.SetValue("", command);
        scheme.SetValue("", $"URL:Discord activity {id}");
        scheme.SetValue("URL Protocol", "");
    }

    private static async Task RegisterLinuxAsync(string id, DiscordLaunchTarget target, CancellationToken token)
    {
        string? dataHome = Environment.GetEnvironmentVariable("XDG_DATA_HOME");
        string applicationDirectory = Path.Combine(dataHome is not null && Path.IsPathFullyQualified(dataHome) ? dataHome :
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "share"), "applications");
        if (!Path.IsPathFullyQualified(applicationDirectory))
            throw new IOException("Could not locate the per-user applications directory.");

        string filename = $"discord-{id}.desktop";
        string contents = BuildDesktopEntry(id, target);
        var startInfo = new ProcessStartInfo("xdg-mime") { UseShellExecute = false };
        startInfo.ArgumentList.Add("default");
        startInfo.ArgumentList.Add(filename);
        startInfo.ArgumentList.Add($"x-scheme-handler/discord-{id}");

        Directory.CreateDirectory(applicationDirectory);
        await WriteAsync(Path.Combine(applicationDirectory, filename), contents, token).ConfigureAwait(false);
        using Process process = Process.Start(startInfo)
            ?? throw new IOException("Could not start xdg-mime to register the Discord launch handler.");
        await process.WaitForExitAsync(token).ConfigureAwait(false);
        if (process.ExitCode != 0)
            throw new IOException($"xdg-mime failed to register the Discord launch handler (exit {process.ExitCode}).");
    }

    internal static string BuildDesktopEntry(string id, DiscordLaunchTarget target)
    {
        string exec = target.SteamAppId is { } steam
            ? $"{(target.ExecutablePath is { } executable ? QuoteDesktopPath(executable) : "xdg-open")} steam://rungameid/{steam}"
            : $"{QuoteDesktopPath(target.ExecutablePath!)} %u";
        return $"[Desktop Entry]\nType=Application\nName=Discord activity {id}\nExec={exec}\nNoDisplay=true\nMimeType=x-scheme-handler/discord-{id};\n";
    }

    private static string QuoteDesktopPath(string path)
    {
        if (path.Contains('%', StringComparison.Ordinal))
            throw new ArgumentException("Linux desktop Exec paths cannot contain percent signs.", nameof(path));
        return "\"" + path.Replace("\\", "\\\\\\\\", StringComparison.Ordinal)
            .Replace("$", "\\\\$", StringComparison.Ordinal)
            .Replace("`", "\\\\`", StringComparison.Ordinal) + "\"";
    }

    private static async Task RegisterMacAsync(string id, DiscordLaunchTarget target, CancellationToken token)
    {
        string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!Path.IsPathFullyQualified(profile))
            throw new IOException("Could not locate the macOS user profile.");
        string parent = Path.Combine(profile, "Library", "Application Support");
        string command = target.SteamAppId is { } steam ? $"steam://rungameid/{steam}" : target.ExecutablePath!;
        string contents = $"{{\"command\":\"{JsonEncodedText.Encode(command)}\"}}";
        bool registered = false;
        foreach (string client in new[] { "discord", "discordptb", "discordcanary" })
        {
            string root = Path.Combine(parent, client);
            if (!Directory.Exists(root))
                continue;
            string games = Path.Combine(root, "games");
            Directory.CreateDirectory(games);
            await WriteAsync(Path.Combine(games, $"{id}.json"), contents, token).ConfigureAwait(false);
            registered = true;
        }

        if (!registered)
            throw new IOException("Open Discord on macOS once to create its Application Support directory.");
    }

    private static async Task WriteAsync(string path, string contents, CancellationToken token)
    {
        string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await File.WriteAllTextAsync(temporary, contents, token).ConfigureAwait(false);
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            File.Delete(temporary);
        }
    }
}
