namespace DiscordPresenceSharp.Tests;

public sealed class PlatformTests
{
    [Fact]
    public async Task AppliesInitialStateOverPlatformTransport()
    {
        CancellationToken token = TestContext.Current.CancellationToken;
        bool windows = OperatingSystem.IsWindows();
        string? root = null;
        if (!windows)
        {
            string directory = Environment.GetEnvironmentVariable("DPS_TEST_SOCKET_DIRECTORY") ?? Path.GetTempPath();
            root = Directory.CreateDirectory(Path.Combine(directory, $"s{Guid.NewGuid():N}"[..9])).FullName;
        }
        try
        {
            await using var fixture = new Fixture(discoveryDirectory: root);
            await using var client = new DiscordPresenceClient("123456789", new()
            {
                SocketDirectory = root,
                PipeIndex = 8,
                Transport = windows ? fixture.Transport : null,
                InitialPresence = DiscordActivity.Create().WithState("Initial"),
                InitialSubscriptions = ActivitySubscription.Join,
                ClearOnDisconnect = false
            });

            Task<DiscordConnection> connecting = client.ConnectAsync(token);
            await fixture.AcceptAsync();
            await fixture.ReadyAsync();
            Assert.Null(client.CurrentPresence);
            await fixture.AckAsync(await fixture.CommandAsync("SUBSCRIBE"));
            await fixture.AckAsync(await fixture.CommandAsync("SET_ACTIVITY"));
            await connecting;
            Assert.Equal("Initial", client.CurrentPresence?.State);
            Assert.Equal(ActivitySubscription.Join, client.Subscription);
        }
        finally
        {
            if (root is not null)
                Directory.Delete(root);
        }
    }

    [Fact]
    public void BuildsDesktopCommandWithoutShellSyntax()
    {
        string path = Path.Combine(Path.GetPathRoot(Environment.CurrentDirectory)!, "Game directory", "Launch.exe");
        string desktop = LaunchRegistration.BuildDesktopEntry("1234", DiscordLaunchTarget.ForExecutable(path));
        Assert.Contains("Exec=\"", desktop, StringComparison.Ordinal);
        Assert.Contains("Game directory", desktop, StringComparison.Ordinal);
        Assert.Contains("\" %u\n", desktop, StringComparison.Ordinal);
        Assert.Contains("MimeType=x-scheme-handler/discord-1234;", desktop, StringComparison.Ordinal);
        Assert.Contains("Exec=xdg-open steam://rungameid/999\n",
            LaunchRegistration.BuildDesktopEntry("1234", DiscordLaunchTarget.ForSteam("999")), StringComparison.Ordinal);
        Assert.Throws<ArgumentException>(() => DiscordLaunchTarget.ForSteam("999 --bad"));
    }

    [Fact]
    public void CreatesAvatarAndDecorationUrls()
    {
        var user = new DiscordUser("4194304", "pilot", "0", "Pilot", "a_hash", false, 0, 0, 0, new("hash", "1"));
        Assert.Equal("https://cdn.discordapp.com/avatars/4194304/a_hash.gif?size=128", user.GetAvatarUrl().AbsoluteUri);
        Assert.EndsWith("a_hash.webp?size=256", user.GetAvatarUrl(AvatarFormat.Webp, 256).AbsoluteUri, StringComparison.Ordinal);
        Assert.EndsWith("/avatar-decoration-presets/hash.png", user.GetAvatarDecorationUrl()?.AbsoluteUri, StringComparison.Ordinal);
        Assert.EndsWith("/embed/avatars/1.png", (user with { Avatar = null }).GetAvatarUrl().AbsoluteUri, StringComparison.Ordinal);
        Assert.Throws<ArgumentOutOfRangeException>(() => user.GetAvatarUrl(size: 400));
    }
}
