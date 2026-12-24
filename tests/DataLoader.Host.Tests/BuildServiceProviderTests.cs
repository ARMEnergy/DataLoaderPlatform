using DataLoader.Core.Abstractions;
using DataLoader.Core.Hosting;
using DataLoader.Core.Notifications;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DataLoader.Host.Tests;

/// <summary>
/// Covers the one behaviour this whole task exists to protect: a broken
/// <c>Platform:Notifications</c> config must degrade to no notifications, not
/// take the loaders down with it. See the CODER task notes — a Validate()
/// throw left uncaught inside BuildServiceProvider used to abort the
/// container before PlatformHost could ever be resolved, so one typo in a
/// side-channel feature meant zero loaders ran.
///
/// <para>This exercises the real DI graph (via <c>Program.BuildServiceProvider</c>,
/// made visible to this assembly through <c>InternalsVisibleTo</c>) rather than
/// re-deriving the same conclusion against <see cref="NotificationSettings"/> in
/// isolation — the thing that actually has to be proven is that a bad config
/// resolves a WORKING, inert sender and a WORKING host, not just that
/// <c>Validate()</c> throws (that part is already covered in
/// DataLoader.Core.Tests).</para>
/// </summary>
public class BuildServiceProviderTests
{
    private static IConfiguration Config(params (string Key, string Value)[] pairs) =>
        new ConfigurationBuilder()
            .AddInMemoryCollection(pairs.Select(p =>
                new KeyValuePair<string, string?>(p.Key, p.Value)))
            .Build();

    /// <summary>
    /// "Enabled: true and nothing else" is the exact shape of a copy/paste
    /// mistake: someone flips the switch before filling in SmtpHost/From/To.
    /// Validate() throws on that, and the degrade path must swallow it.
    /// </summary>
    [Fact]
    public void InvalidEnabledNotificationConfig_DegradesToNullSenderAndStillBuildsTheHost()
    {
        var configuration = Config(("Platform:Notifications:Enabled", "true"));

        using var services = Program.BuildServiceProvider(
            configuration,
            Array.Empty<ILoaderModule>(),
            Array.Empty<string>(),
            NullLogger.Instance);

        var sender = services.GetRequiredService<INotificationSender>();
        Assert.IsType<NullNotificationSender>(sender);

        // The registered settings object must stay TRUTHFUL about what the
        // container can actually do — FailureNotifier reads Enabled directly
        // (not the local notificationsUsable bool BuildServiceProvider used to
        // decide the sender), so a stale `true` here is what produced the
        // false NotificationOutcome.Sent covered by
        // ADegradedContainerReportsDisabled_NotAFalseSent below.
        Assert.False(services.GetRequiredService<NotificationSettings>().Enabled);

        // The entire point: a broken notification config must not have stopped
        // the rest of the container from standing up. If PlatformHost cannot be
        // resolved, the ETL cannot run.
        var host = services.GetRequiredService<PlatformHost>();
        Assert.NotNull(host);
    }

    /// <summary>
    /// The composition bug neither per-task review could see on its own:
    /// FailureNotifier was reviewed assuming its settings agree with its
    /// sender, and BuildServiceProvider was reviewed for which sender type it
    /// registers — but it kept registering the ORIGINAL NotificationSettings
    /// instance, whose Enabled was still true, alongside the swapped-in
    /// NullNotificationSender. FailureNotifier.NotifyAsync checks
    /// _settings.Enabled, sees true, skips its own Disabled short-circuit,
    /// calls the no-op sender (which cannot throw), and reports
    /// NotificationOutcome.Sent for an alert that went nowhere.
    ///
    /// <para>PlatformHost ignores the outcome, so this was invisible there.
    /// WatchdogRunner does not: <c>outcome == NotificationOutcome.Failed ? 1 : 0</c>
    /// maps Sent to exit 0, reporting success for an alert it silently
    /// discarded — the exact "an undelivered alert looks exactly like
    /// all-clear" failure the watchdog's exit code exists to prevent.</para>
    /// </summary>
    [Fact]
    public async Task ADegradedContainerReportsDisabled_NotAFalseSent()
    {
        var configuration = Config(("Platform:Notifications:Enabled", "true"));

        using var services = Program.BuildServiceProvider(
            configuration,
            Array.Empty<ILoaderModule>(),
            Array.Empty<string>(),
            NullLogger.Instance);

        var notifier = services.GetRequiredService<IFailureNotifier>();

        var payload = new RunFailureReport
        {
            HostName = "test-host",
            Results = new[]
            {
                LoaderRunResult.Failed("Platts", "simulated failure", TimeSpan.FromSeconds(1))
            }
        };
        Assert.True(payload.ShouldNotify);   // sanity: this test must exercise a real alert, not a no-op

        var outcome = await notifier.NotifyAsync(payload, default);

        Assert.Equal(NotificationOutcome.Disabled, outcome);
    }

    /// <summary>
    /// A config that never turned notifications on in the first place must
    /// behave identically — this is the common case (ships disabled) and must
    /// not be confused with the degrade path above.
    /// </summary>
    [Fact]
    public void NotificationsDisabled_ResolvesNullSenderAndTheHost()
    {
        var configuration = Config();

        using var services = Program.BuildServiceProvider(
            configuration,
            Array.Empty<ILoaderModule>(),
            Array.Empty<string>(),
            NullLogger.Instance);

        Assert.IsType<NullNotificationSender>(services.GetRequiredService<INotificationSender>());
        Assert.NotNull(services.GetRequiredService<PlatformHost>());
    }

    [Fact]
    public void Container_ResolvesTheDispatcherRunner()
    {
        var configuration = Config(
            ("Platform:LoadLogConnectionString", "Server=.;Database=x;Integrated Security=true"),
            ("Platform:Notifications:Enabled", "false"));

        using var services = Program.BuildServiceProvider(
            configuration,
            Array.Empty<ILoaderModule>(),
            Array.Empty<string>(),
            NullLogger.Instance);

        Assert.NotNull(services.GetRequiredService<DataLoader.Core.Dispatcher.DispatcherRunner>());
    }

    [Fact]
    public void WatchdogRunner_AndSink_AreBuiltWithTheDispatcherReads()
    {
        var configuration = Config(
            ("Platform:LoadLogConnectionString", "Server=.;Database=x;Integrated Security=true"),
            ("Platform:Notifications:Enabled", "false"));

        using var services = Program.BuildServiceProvider(
            configuration,
            Array.Empty<ILoaderModule>(),
            Array.Empty<string>(),
            NullLogger.Instance);

        var runner = services.GetRequiredService<DataLoader.Core.Watchdog.WatchdogRunner>();
        var sink = services.GetRequiredService<DataLoader.Core.Watchdog.IWatchdogFindingSink>();

        var flags = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance;
        var runnerType = typeof(DataLoader.Core.Watchdog.WatchdogRunner);
        Assert.NotNull(runnerType.GetField("_dispatcherRepository", flags)!.GetValue(runner));
        Assert.NotNull(runnerType.GetField("_dispatcherOptions", flags)!.GetValue(runner));
        Assert.NotNull(sink.GetType().GetField("_dispatcherRepository", flags)!.GetValue(sink));
    }

    [Fact]
    public void ShippedAppsettings_BindsWatchdogDispatcherThresholds()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..",
            "src", "DataLoader.Host", "appsettings.json");
        var config = new ConfigurationBuilder().AddJsonFile(Path.GetFullPath(path), optional: false).Build();
        var settings = new DataLoader.Core.Watchdog.WatchdogSettings();
        config.GetSection(DataLoader.Core.Watchdog.WatchdogSettings.SectionName).Bind(settings);

        Assert.Equal(15, settings.Dispatcher.SilentAfterMinutes);
        Assert.Equal(15, settings.Dispatcher.QueuedTooLongMinutes);
        Assert.Equal(10, settings.Dispatcher.LaunchLostAfterMinutes);
        Assert.Equal(2, settings.Dispatcher.ReportWindowHours);
    }

    /// <summary>
    /// A fully valid, enabled config must resolve the real transport — the
    /// degrade path must not fire on a config that is actually fine.
    /// </summary>
    [Fact]
    public void ValidEnabledNotificationConfig_ResolvesTheSmtpSender()
    {
        var configuration = Config(
            ("Platform:Notifications:Enabled", "true"),
            ("Platform:Notifications:SmtpHost", "relay.example.com"),
            ("Platform:Notifications:From", "svc@armenergy.com"),
            ("Platform:Notifications:To:0", "a@armenergy.com"));

        using var services = Program.BuildServiceProvider(
            configuration,
            Array.Empty<ILoaderModule>(),
            Array.Empty<string>(),
            NullLogger.Instance);

        Assert.IsType<SmtpNotificationSender>(services.GetRequiredService<INotificationSender>());
        Assert.NotNull(services.GetRequiredService<PlatformHost>());
    }

    /// <summary>
    /// The failure-streak rule (Platform:Notifications:Loaders) is wired: PlatformHost is built
    /// WITH the gate, and the gate reads history through the SQL reader. Without this, the rule
    /// would compile, pass every unit test, and never run in production.
    /// </summary>
    [Fact]
    public void PlatformHost_IsBuiltWithTheFailureStreakGate()
    {
        var configuration = Config(
            ("Platform:LoadLogConnectionString", "Server=.;Database=x;Integrated Security=true"),
            ("Platform:Notifications:Enabled", "false"),
            ("Platform:Notifications:Loaders:NUCORE_Intraday:AlertAfterConsecutiveFailures", "3"));

        using var services = Program.BuildServiceProvider(
            configuration,
            Array.Empty<ILoaderModule>(),
            Array.Empty<string>(),
            NullLogger.Instance);

        var host = services.GetRequiredService<PlatformHost>();
        var flags = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance;
        var gate = typeof(PlatformHost).GetField("_failureStreak", flags)!.GetValue(host);
        Assert.IsType<FailureStreakGate>(gate);
        Assert.IsType<SqlFailureStreakHistory>(services.GetRequiredService<IFailureStreakHistory>());
        Assert.NotNull(services.GetRequiredService<NotificationSettings>().FailureStreakRuleFor("NUCORE_Intraday", out _));
    }

    /// <summary>
    /// A NEGATIVE per-loader value is a mistake in a side channel. It must not stop the loaders and
    /// must not cost any other loader its e-mail: the section stays enabled, the real transport is
    /// kept, and only that loader's rule is off.
    /// </summary>
    [Fact]
    public void ANegativeFailureStreakValue_KeepsNotificationsOn_AndStillBuildsTheHost()
    {
        var configuration = Config(
            ("Platform:Notifications:Enabled", "true"),
            ("Platform:Notifications:SmtpHost", "relay.example.com"),
            ("Platform:Notifications:From", "svc@armenergy.com"),
            ("Platform:Notifications:To:0", "a@armenergy.com"),
            ("Platform:Notifications:Loaders:NUCORE_Intraday:AlertAfterConsecutiveFailures", "-3"),
            ("Platform:Notifications:Loaders:NUCORE_Intraday:RepeatAfterHours", "-6"));

        using var services = Program.BuildServiceProvider(
            configuration,
            Array.Empty<ILoaderModule>(),
            Array.Empty<string>(),
            NullLogger.Instance);

        Assert.IsType<SmtpNotificationSender>(services.GetRequiredService<INotificationSender>());
        var settings = services.GetRequiredService<NotificationSettings>();
        Assert.True(settings.Enabled);
        Assert.Null(settings.FailureStreakRuleFor("NUCORE_Intraday", out var warning));
        Assert.NotNull(warning);
        Assert.NotNull(services.GetRequiredService<PlatformHost>());
    }

    /// <summary>
    /// The OTHER throw site: FromConfiguration itself rejects a stray
    /// SmtpUsername/SmtpPassword key before Validate() is ever reached. Same
    /// rule applies — see the CODER notes on why this must degrade too rather
    /// than being treated as fatal: a credential typo in a side-channel
    /// feature is no more entitled to take the loaders down than a missing
    /// SmtpHost is.
    /// </summary>
    [Fact]
    public void ForbiddenCredentialKey_DegradesToNullSenderAndStillBuildsTheHost()
    {
        var configuration = Config(
            ("Platform:Notifications:Enabled", "true"),
            ("Platform:Notifications:SmtpHost", "relay.example.com"),
            ("Platform:Notifications:From", "svc@armenergy.com"),
            ("Platform:Notifications:To:0", "a@armenergy.com"),
            ("Platform:Notifications:SmtpPassword", "shouldnt-be-here"));

        using var services = Program.BuildServiceProvider(
            configuration,
            Array.Empty<ILoaderModule>(),
            Array.Empty<string>(),
            NullLogger.Instance);

        Assert.IsType<NullNotificationSender>(services.GetRequiredService<INotificationSender>());
        Assert.False(services.GetRequiredService<NotificationSettings>().Enabled);
        Assert.NotNull(services.GetRequiredService<PlatformHost>());
    }
}
