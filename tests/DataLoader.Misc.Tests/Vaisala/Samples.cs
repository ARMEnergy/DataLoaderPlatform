using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using DataLoader.Core.Abstractions;
using DataLoader.Core.Configuration;
using DataLoader.Misc.Vaisala;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace DataLoader.Misc.Tests.Vaisala;

/// <summary>Fixture access, secret sentinels and synthetic runs shaped like docs/apis/Vaisala.md §3.</summary>
internal static class Samples
{
    /// <summary>🔒 Secret sentinels: each must reach its header and nowhere else.</summary>
    public const string User = "vaisala-user-SENTINEL-71";
    public const string Key = "k3y-SENTINEL-3tier-9f8e7d6c";
    public const string Token = "t0ken-SENTINEL-xw-5b4a3c2d1e";

    public const string BaseUrl3Tier = "https://fake-3tier.test/api/v2";
    public const string BaseUrlXweather = "https://fake-xweather.test/services/renewables/v2";

    public static readonly Guid Lockett = Guid.Parse("e05fd2b8-5345-4f53-8a88-eeafd56770a8");
    public static readonly Guid Logans = Guid.Parse("8552e3f4-86bb-4717-9515-587987f3520e");

    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    public static string FixturePath(string relative) =>
        Path.Combine(new[] { AppContext.BaseDirectory, "Fixtures", "live", "Vaisala" }.Concat(relative.Split('/')).ToArray());

    public static string Fixture(string relative) => File.ReadAllText(FixturePath(relative));

    /// <summary>The runs (<c>forecasts[]</c>) of one or more fixture envelopes.</summary>
    public static List<JsonObject> RunsOf(params string[] relatives) =>
        relatives.SelectMany(r => ((JsonArray)JsonNode.Parse(Fixture(r))!["forecasts"]!).Select(n => (JsonObject)n!.DeepClone())).ToList();

    /// <summary>A vendor-shaped instant.</summary>
    public static DateTimeOffset T(string text) => DateTimeOffset.ParseExact(text, VaisalaTime.VendorFormat, Inv);

    public static string V(DateTimeOffset t) => t.ToString(VaisalaTime.VendorFormat, Inv);

    public static DateOnly D(int y, int m, int d) => new(y, m, d);

    public static string BasicFor(string user, string key) => Convert.ToBase64String(Encoding.UTF8.GetBytes($"{user}:{key}"));

    /// <summary>A synthetic run: every given variable, value <c>valueAt(name, i)</c> (default <c>i</c>).</summary>
    public static JsonObject Run(DateTimeOffset creation, DateTimeOffset start, int length, IEnumerable<VaisalaVariable> variables,
        DateTimeOffset? init = null, Func<string, int, JsonNode?>? valueAt = null)
    {
        var vars = new JsonObject();
        foreach (var v in variables)
        {
            var values = new JsonArray();
            for (var i = 0; i < length; i++)
                values.Add(valueAt is null ? JsonValue.Create(v.Kind == VaisalaValueKind.Category ? i % 7 : i + 0.5) : valueAt(v.ApiName, i));
            vars[v.ApiName] = new JsonObject { ["values"] = values, ["unit"] = v.Unit };
        }
        return new JsonObject
        {
            ["creation_time"] = V(creation),
            ["initialization_time"] = V(init ?? creation.AddHours(-6)),
            ["start_time"] = V(start),
            ["sample_period"] = 3600,
            ["length"] = length,
            ["variables"] = vars,
        };
    }

    public static VaisalaProject Aktina(IReadOnlyList<VaisalaVariable>? requested = null) =>
        new("Aktina Solar", null, "Aktina Solar", "Aktina Solar", requested ?? VaisalaApis.ThreeTier.Variables);

    public static VaisalaProject LockettProject(IReadOnlyList<VaisalaVariable>? requested = null) =>
        new("Lockett Wind", Lockett, Lockett.ToString("D"), Lockett.ToString("D"), requested ?? VaisalaApis.Xweather.Variables);

    /// <summary>A unit for project <paramref name="p"/> on Central day <paramref name="day"/>.</summary>
    public static VaisalaWorkUnit Unit(VaisalaApiDescriptor d, VaisalaProject p, DateOnly day, int age = 1) => new()
    {
        LoaderId = d.LoaderId,
        Project = p,
        Day = day,
        TodayCentral = day.AddDays(age),
        Zone = VaisalaWorkUnitProvider.ZoneFor(age, 10),
        WindowStart = VaisalaTime.CentralMidnight(day),
        WindowEnd = VaisalaTime.CentralMidnight(day.AddDays(1)),
        KeyValue = $"{d.LoaderId}|{p.Key}|{VaisalaTime.Format(day)}|test",
    };

    /// <summary>A 3TIER vendor holding Aktina Solar with the runs of the given fixture pages.</summary>
    public static FakeVaisalaServer ThreeTierServer(params string[] pages)
    {
        var server = new FakeVaisalaServer(VaisalaApis.ThreeTier, BaseUrl3Tier, Fixture("v_projects.json"))
        {
            ExpectedBasic = BasicFor(User, Key),
        };
        var aktina = new FakeProject { Name = "Aktina Solar", SourcesJson = Fixture("v_forecasts.json") };
        aktina.Runs.AddRange(RunsOf(pages));
        server.Projects["Aktina Solar"] = aktina;
        return server;
    }

    /// <summary>An Xweather vendor holding Lockett Wind and Logans Gap Wind with the runs of the given fixture pages.</summary>
    public static FakeVaisalaServer XweatherServer(string[] lockettPages, string[]? logansPages = null)
    {
        var server = new FakeVaisalaServer(VaisalaApis.Xweather, BaseUrlXweather, Fixture("x_projects.json"))
        {
            ExpectedToken = Token,
        };
        var lockettSources = Fixture("x_forecasts_lockett.json");
        var lockett = new FakeProject { Name = "Lockett Wind", SourcesJson = lockettSources };
        lockett.Runs.AddRange(RunsOf(lockettPages));
        var logans = new FakeProject
        {
            Name = "Logans Gap Wind",
            SourcesJson = lockettSources.Replace("Lockett Wind", "Logans Gap Wind").Replace(Lockett.ToString("D"), Logans.ToString("D")),
        };
        logans.Runs.AddRange(RunsOf(logansPages ?? Array.Empty<string>()));
        server.Projects[Lockett.ToString("D")] = lockett;
        server.Projects[Logans.ToString("D")] = logans;
        return server;
    }
}

/// <summary>Locates repo files by walking up from the test binaries.</summary>
internal static class RepoPaths
{
    public static string Root { get; } = FindRoot();

    public static string SqlDir => Path.Combine(Root, "sql", "Vaisala");
    public static string Sql(string file) => Path.Combine(SqlDir, file);
    public static string AppSettings => Path.Combine(Root, "src", "DataLoader.Host", "appsettings.json");

    private static string FindRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "DataLoaderPlatform.sln")) &&
                File.Exists(Path.Combine(dir.FullName, "src", "DataLoader.Host", "appsettings.json")))
                return dir.FullName;
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException($"Could not locate the repo root from '{AppContext.BaseDirectory}'.");
    }
}

/// <summary>
/// Module-level harness: the REAL module <c>RegisterServices</c> wiring (named client with the real
/// retry → limiter → per-attempt timeout → buffering chain, RemoveAllLoggers, the SEE_DB resolver, the
/// keyed run guard and limiter), with only the primary handler (<see cref="FakeVaisalaServer"/>), the
/// core.Param store, core.LoadLog and the SQL sink replaced. Nothing opens a SQL connection or leaves the machine.
/// </summary>
internal sealed class VaisalaHarness : IDisposable
{
    public required VaisalaApiDescriptor Descriptor { get; init; }
    public required ILoaderModule Module { get; init; }
    public required FakeVaisalaServer Server { get; init; }
    public required FakeParamStore Store { get; init; }
    public CapturingLoggerFactory Logs { get; } = new();
    public FakeLoadLog LoadLog { get; } = new();
    public FakeSink<VaisalaForecastRow> Sink { get; } = new();
    public ServiceProvider Services { get; private set; } = null!;

    /// <summary>Today (Central) for the default <see cref="Started"/>.</summary>
    public static readonly DateOnly Today = new(2026, 12, 23);

    /// <summary>2026-12-23 12:07 Central.</summary>
    public static readonly DateTime Started = new(2026, 12, 23, 18, 7, 0, DateTimeKind.Utc);

    public static VaisalaHarness Create(VaisalaApiDescriptor d, FakeVaisalaServer server,
        Dictionary<string, string?>? config = null, FakeParamStore? store = null)
    {
        ILoaderModule module = d.LoaderId == VaisalaApis.ThreeTierId ? new Vaisala3TierModule() : new VaisalaXweatherModule();
        var h = new VaisalaHarness
        {
            Descriptor = d,
            Module = module,
            Server = server,
            Store = store ?? new FakeParamStore((loader, param) => loader != d.LoaderId ? null : param switch
            {
                "ApiUser" => Samples.User,
                "ApiKey" => Samples.Key,
                "ApiToken" => Samples.Token,
                _ => null,
            }),
        };

        var prefix = $"Loaders:{d.LoaderId}:";
        var values = new Dictionary<string, string?>
        {
            [prefix + "ConnectionString"] = "Server=unused.invalid;Database=Misc;",
            [prefix + "BaseUrl"] = d.LoaderId == VaisalaApis.ThreeTierId ? Samples.BaseUrl3Tier : Samples.BaseUrlXweather,
            [prefix + "RetryDelayMs"] = "1",
            [prefix + "HttpTimeoutSeconds"] = "5",
            [prefix + "RequestsPerMinute"] = "100000",
            [prefix + "MaxConcurrentWorkUnits"] = "1",
            [prefix + "DaysBack"] = "2",
            // StartDate = today makes DaysBack alone decide the window (today and the last 2 days).
            [prefix + "StartDate"] = VaisalaTime.Format(Today),
        };
        if (config is not null)
            foreach (var (k, v) in config) values[k.StartsWith("Loaders:", StringComparison.Ordinal) ? k : prefix + k] = v;

        var configuration = new ConfigurationBuilder().AddInMemoryCollection(values).Build();
        var services = new ServiceCollection();
        services.AddSingleton<ILoggerFactory>(h.Logs);
        services.AddSingleton(typeof(ILogger<>), typeof(Logger<>));
        services.AddSingleton<ISeeDbParamStore>(h.Store);   // registered first: AddLoaderSettings uses TryAdd
        services.AddSingleton<ILoadLogRepository>(h.LoadLog);

        module.RegisterServices(services, configuration);
        services.AddHttpClient(d.LoaderId).ConfigurePrimaryHttpMessageHandler(() => server);
        services.AddKeyedSingleton<ISink<VaisalaForecastRow>>(d.LoaderId, h.Sink);   // last registration wins

        h.Services = services.BuildServiceProvider();
        return h;
    }

    public static VaisalaHarness ThreeTier(FakeVaisalaServer server, Dictionary<string, string?>? config = null, FakeParamStore? store = null) =>
        Create(VaisalaApis.ThreeTier, server, config, store);

    public static VaisalaHarness Xweather(FakeVaisalaServer server, Dictionary<string, string?>? config = null, FakeParamStore? store = null) =>
        Create(VaisalaApis.Xweather, server, config, store);

    public VaisalaSettingsBase Settings => Descriptor.LoaderId == VaisalaApis.ThreeTierId
        ? Services.GetRequiredService<IOptions<Vaisala3TierSettings>>().Value
        : Services.GetRequiredService<IOptions<VaisalaXweatherSettings>>().Value;

    public VaisalaRunGuard Guard => Services.GetRequiredKeyedService<VaisalaRunGuard>(Descriptor.LoaderId);

    /// <summary>A client over the real named HttpClient (real policies; fake vendor primary).</summary>
    public VaisalaApiClient Client() =>
        new(Descriptor, Services.GetRequiredService<IHttpClientFactory>().CreateClient(Descriptor.LoaderId), Settings, Guard, Logs.CreateLogger("Test.Http"));

    public VaisalaDiscovery Discovery() => new(Client(), Descriptor, Settings, Logs.CreateLogger("Test.Discovery"));

    public VaisalaForecastReader Reader() => new(Client(), Descriptor, Logs.CreateLogger("Test.Source"));

    /// <summary>Discovers the projects through the fake vendor (the real §5.1 path).</summary>
    public async Task<VaisalaProject> ProjectAsync(string name) =>
        (await Discovery().DiscoverAsync(default)).Single(p => p.Name == name);

    public Task<LoaderRunResult> RunAsync(DateTime? startedAtUtc = null, DateTimeOffset? scheduledAt = null, DateTime? dateFrom = null) =>
        Module.RunAsync(Services, new LoaderRunContext
        {
            RunId = Guid.NewGuid(),
            StartedAtUtc = startedAtUtc ?? Started,
            ScheduledAt = scheduledAt,
            DateFrom = dateFrom,
            DateTo = dateFrom is null ? null : startedAtUtc ?? Started,
            CancellationToken = CancellationToken.None,
        });

    /// <summary>Every string the run produced that could reach a log, an email or core.LoadLog — and every URL sent.</summary>
    public IEnumerable<string?> AllRunText(LoaderRunResult result) =>
        Logs.AllText()
            .Concat(LoadLog.BegunKeys)
            .Concat(LoadLog.Failures.Select(f => f.Error))
            .Concat(LoadLog.Successes.Select(s => s.Key))
            .Append(result.ErrorMessage)
            .Concat(result.FailedUnits.SelectMany(f => new[] { f.Key, f.DisplayName, f.ErrorText, f.StackTrace }))
            .Append(Guard.Reason)
            .Concat(Server.Requests.Select(r => r.Uri.ToString()));

    public void Dispose() => Services?.Dispose();
}
