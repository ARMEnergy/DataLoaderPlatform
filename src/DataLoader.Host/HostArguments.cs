namespace DataLoader.Host;

/// <summary>
/// The command line, parsed.
///
/// <para>Pulled out of <c>Program</c> so it can be tested directly. The reason
/// it needs testing: every unrecognised argument used to be fatal, so adding a
/// flag means the flag has to be consumed BEFORE loader-name resolution or it
/// exits 1 with "Unknown loader '--watchdog'". Same for <c>--dispatch</c>.</para>
/// </summary>
public sealed class HostArguments
{
    public bool WatchdogMode { get; private init; }
    public bool DispatchMode { get; private init; }
    public IReadOnlyList<string> Loaders { get; private init; } = Array.Empty<string>();
    public string? Error { get; private init; }
    public bool IsValid => Error is null;

    private static bool IsFlag(string arg, string name) =>
        arg.Equals("--" + name, StringComparison.OrdinalIgnoreCase) ||
        arg.Equals("/" + name, StringComparison.OrdinalIgnoreCase);

    public static HostArguments Parse(string[] args, IReadOnlyList<string> knownLoaders)
    {
        if (args.Length == 0) return new HostArguments();

        var watchdog = args.Any(a => IsFlag(a, "watchdog"));
        var dispatch = args.Any(a => IsFlag(a, "dispatch"));

        if (watchdog && dispatch)
            return new HostArguments { Error = $"--watchdog and --dispatch cannot be combined; got: {string.Join(" ", args)}" };

        if (watchdog || dispatch)
        {
            if (args.Length > 1)
            {
                return new HostArguments
                {
                    Error = watchdog
                        ? "--watchdog runs the absence watchdog and takes no other arguments; " + $"got: {string.Join(" ", args)}"
                        : "--dispatch runs one loader-dispatcher pass and takes no other arguments; " + $"got: {string.Join(" ", args)}"
                };
            }
            return new HostArguments { WatchdogMode = watchdog, DispatchMode = dispatch };
        }

        var known = knownLoaders.ToDictionary(n => n, StringComparer.OrdinalIgnoreCase);
        var resolved = new List<string>();
        var unknown = new List<string>();

        foreach (var arg in args)
        {
            if (known.TryGetValue(arg, out var canonical)) resolved.Add(canonical);
            else unknown.Add(arg);
        }

        if (unknown.Count > 0)
        {
            return new HostArguments
            {
                Error = $"Unknown loader(s): {string.Join(", ", unknown)}. " +
                        $"Known: {string.Join(", ", knownLoaders)}"
            };
        }

        return new HostArguments { Loaders = resolved };
    }
}
