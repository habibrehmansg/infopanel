using InfoPanel.Hosting;
using InfoPanel.Import;
using InfoPanel.Persistence;
using InfoPanel.Sensors;
using InfoPanel.Settings;

namespace InfoPanel.Plugins;

/// <summary>What the engine's plugins are run with.</summary>
public sealed record PluginOptions
{
    /// <summary>False with <c>--no-plugins</c>: no host starts.</summary>
    public bool Enabled { get; init; } = true;

    /// <summary>The bundled plugins' folder (beside the engine, read-only); null for none.</summary>
    public string? BundledDirectory { get; init; }

    /// <summary>The installed plugins' folder, the data folder's <c>plugins/</c>.</summary>
    public required string InstalledDirectory { get; init; }

    public required PluginHostSettings Host { get; init; }

    /// <summary>The user's on and off, <c>{data}/plugin-state.json</c> (<see cref="PluginStateFile"/>); null keeps them for the run only.</summary>
    public string? StateFile { get; init; }

    /// <summary>The operating system packages run on, as a package's <c>Platforms</c> names it: <c>windows</c>, <c>macos</c>, <c>linux</c> (else <c>other</c>).</summary>
    public string Platform { get; init; } = PluginPlatforms.Current;

    /// <summary>How the plugin state file is written (tests give a storage fault); null: <see cref="InfoPanel.Documents.AtomicFile"/>.</summary>
    internal Action<string, byte[], Action>? StateWriter { get; init; }

    /// <summary>
    /// How long after the hosts start, and after each look ends, <see cref="InstalledDirectory"/> is looked at again for
    /// packages added and removed (<see cref="PluginWatch"/>), and how long two looks that agree are apart at least; null:
    /// never looked at after start. The engine's is 2 s.
    /// </summary>
    public TimeSpan? WatchInterval { get; init; }

    /// <summary>The most entries a look lists in <see cref="InstalledDirectory"/>, start-up's (tests give fewer).</summary>
    internal int WatchListingEntries { get; init; } = PluginPackages.ListingEntries;
}

/// <summary>How turning a package on or off, or reloading it, went.</summary>
public enum PluginSwitch
{
    Done,

    /// <summary>No package in that folder.</summary>
    NotFound,

    /// <summary>It doesn't run on this operating system.</summary>
    Unsupported,

    /// <summary>A reload of a package that is turned off.</summary>
    NotRunning,

    /// <summary>The plugin state file can't be changed this run (<see cref="PluginStateUnavailableException"/>).</summary>
    StateUnavailable,

    /// <summary>The choice couldn't be written; nothing changed.</summary>
    WriteFailed,
}

/// <summary>
/// The engine's plugin hosts: one <see cref="PluginHostRunner"/> per package found at start
/// (<see cref="PluginPackages.Find"/>), or found in the data folder's <c>plugins/</c> while it runs (the watch,
/// <see cref="LookAsync"/>, every <see cref="PluginOptions.WatchInterval"/>; a package removed from there is stopped and
/// unlisted). <see cref="StartAllAsync"/> starts those the user hasn't turned off
/// (<see cref="PluginStateFile"/>) and that run on this operating system (their <c>PluginInfo.ini</c>'s <c>Platforms</c>);
/// <see cref="StopAllAsync"/> gives every host <see cref="PluginHostTimeouts.EngineStop"/> in all to shut down, in
/// parallel, then kills the rest. A stop latches: a start that comes after it (the engine stopped before its queued start
/// ran, or a look found a package) starts nothing. One plugin id, one package (<see cref="Claim"/>): of two packages whose
/// hosts load an id, the one earlier in the order a start finds them (<see cref="PluginPackages.Order"/>) keeps it,
/// whichever loaded first.
/// </summary>
public sealed class PluginHostManager : IAsyncDisposable
{
    private readonly PluginOptions _options;
    private readonly IPluginProcessLauncher _launcher;
    private readonly PluginSensorSource _source;
    private readonly TimeProvider _time;
    private readonly ILoggerFactory _loggers;
    private readonly ILogger _logger;
    private readonly Lock _lock = new();
    // The one-id rule's decisions, one at a time.
    private readonly Lock _claims = new();
    // On, off and reload, one at a time.
    private readonly SemaphoreSlim _switching = new(1, 1);
    private IReadOnlyList<PluginHostRunner> _runners = [];
    private PluginStateFile _state = PluginStateFile.Read(null, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);
    private bool _started;
    private bool _stopping;
    // The watch over plugins/: its bookkeeping, its one-shot timer (re-armed after each look) and the look under way.
    private PluginWatch? _watch;
    private ITimer? _watchTimer;
    private Task _looking = Task.CompletedTask;
    private bool _lookFailing;

    public PluginHostManager(PluginOptions options, IPluginProcessLauncher launcher, PluginSensorSource source, TimeProvider time, ILoggerFactory loggers)
    {
        _options = options;
        _launcher = launcher;
        _source = source;
        _time = time;
        _loggers = loggers;
        _logger = loggers.CreateLogger<PluginHostManager>();
    }

    public PluginOptions Options => _options;

    /// <summary>The tests' barrier: awaited by a look once it has judged the packages it found, before it adds them.</summary>
    internal Func<Task>? BeforeAdding { get; set; }

    /// <summary>The tests' hook: awaited by a look that is about to look at the folder (none when there is no watch or the engine is stopping).</summary>
    internal Func<Task>? BeforeLooking { get; set; }

    /// <summary>The look the watch's timer started last (done when none runs): the tests' handle.</summary>
    internal Task Looking
    {
        get
        {
            lock (_lock)
                return _looking;
        }
    }

    /// <summary>The packages' runners, in the order a start finds them (<see cref="PluginPackages.Order"/>).</summary>
    internal IReadOnlyList<PluginHostRunner> Runners
    {
        get
        {
            lock (_lock)
                return _runners;
        }
    }

    /// <summary>Finds the packages and starts a host for each (once; nothing when plugins are off or the engine is stopping).</summary>
    public Task StartAllAsync()
    {
        lock (_lock)
        {
            if (_started || _stopping || !_options.Enabled)
                return Task.CompletedTask;
            _started = true;
            var packages = PluginPackages.Find(_options.BundledDirectory, _options.InstalledDirectory, _logger);
            _state = PluginStateFile.Read(_options.StateFile, _logger);
            if (_options.StateWriter is { } writer)
                _state.Writer = writer;
            var runners = packages.Select(Runner).ToList();
            _runners = runners;

            // Only the packages the user hasn't turned off, and that run here.
            foreach (var r in runners.Where(r => !IsSupported(r)))
                LogUnsupported(r);
            var starting = runners.Where(r => !_state.IsOff(r.Package.Folder) && IsSupported(r)).ToList();
            _logger.LogInformation("Starting {Count} of {All} plugin hosts", starting.Count, runners.Count);

            // The watch over plugins/: its first look one interval from now, the next one interval after each look ends.
            if (_options.WatchInterval is { } every)
            {
                _watch = new PluginWatch(_options.InstalledDirectory, every, _time, _logger) { ListingEntries = _options.WatchListingEntries };
                _watchTimer = _time.CreateTimer(_ => Tick(), null, every, Timeout.InfiniteTimeSpan);
            }

            // Started under the lock (each start only schedules its launch): a stop waits for this, then stops them all.
            return Task.WhenAll(starting.Select(r => r.StartAsync()).ToList());
        }
    }

    private PluginHostRunner Runner(PluginPackage package) =>
        new(package, _options.Host, _launcher, _source, _time, _loggers.CreateLogger("InfoPanel.Plugins.PluginHost")) { Claim = Claim };

    private void LogUnsupported(PluginHostRunner r) =>
        _logger.LogInformation("The plugin {Folder} isn't started: it runs only on {Platforms}", r.Package.Folder, string.Join(", ", r.Package.Info.Platforms));

    /// <summary>The watch's timer: a look, then the timer armed again for one interval after it ends (never once the engine stops).</summary>
    private void Tick()
    {
        var looking = LookThenArmAsync();
        lock (_lock)
            _looking = looking;
    }

    private async Task LookThenArmAsync()
    {
        // Said once while it keeps failing, and once when a look works again (the timer's looks are one at a time).
        try
        {
            await LookAsync().ConfigureAwait(false);
            if (_lookFailing)
                _logger.LogInformation("Looking for plugins added or removed works again");
            _lookFailing = false;
        }
        catch (Exception ex)
        {
            if (!_lookFailing)
                _logger.LogWarning(ex, "Looking for plugins added or removed failed");
            _lookFailing = true;
        }

        lock (_lock)
        {
            if (!_stopping && _options.WatchInterval is { } every)
                _watchTimer?.Change(every, Timeout.InfiniteTimeSpan);
        }
    }

    /// <summary>
    /// One look at the data folder's <c>plugins/</c> (<see cref="PluginWatch"/>), one at a time with on, off and reload:
    /// a package whose folder or DLL is gone at two looks is stopped as turning it off stops it, closed, its catalogue
    /// forgotten (its sensors unavailable) and unlisted, its off choice, settings and logs kept; a new folder settled at two
    /// looks is judged by start-up's own rules (<see cref="PluginPackages.Installed"/>) and, a package, listed where a
    /// start would list it and started unless turned off or unsupported, while the engine isn't stopping. A changed
    /// package is left as it is. Nothing when there is no watch or the engine is stopping.
    /// </summary>
    internal async Task LookAsync()
    {
        await _switching.WaitAsync().ConfigureAwait(false);
        try
        {
            PluginWatch watch;
            IReadOnlyList<PluginHostRunner> runners;
            lock (_lock)
            {
                if (_stopping || _watch == null)
                    return;
                watch = _watch;
                runners = _runners;
            }

            if (BeforeLooking is { } looking)
                await looking().ConfigureAwait(false);
            if (watch.Look([.. runners.Select(r => r.Package)]) is not { } changes)
                return;

            // Removed first: a folder put back under another case of its name is judged without the old one's.
            foreach (var folder in changes.Gone)
            {
                if (runners.FirstOrDefault(r => r.Package.Folder == folder) is not { } runner)
                    continue;
                _logger.LogInformation("The plugin {Folder} was removed from the plugins folder, so it is stopped", folder);
                // Its state is published (stopped, its sensors unavailable) before its catalogue is forgotten; closed, so
                // nothing starts it again (a restart waiting out its delay, a reload waiting for its turn).
                await runner.StopAsync(_options.Host.Timeouts.Stop, close: true).ConfigureAwait(false);
                _source.Remove(runner.Package.Folder);
                lock (_lock)
                    _runners = [.. _runners.Where(r => r != runner)];
            }

            var names = new HashSet<string>(Runners.Select(r => r.Package.Folder), StringComparer.OrdinalIgnoreCase);
            var found = new List<PluginPackage>();
            foreach (var entry in changes.Settled)
            {
                watch.Judged(entry.Name);
                var package = PluginPackages.Installed(entry, names, _logger, out var panel, out var nameTaken);
                if (nameTaken)
                    watch.Judged(entry.Name, nameTaken: true);
                if (package != null)
                    found.Add(package);
                else if (panel)
                    _logger.LogInformation("The panel package {Folder} is read when the engine starts", entry.Name);
            }
            if (found.Count == 0)
                return;

            if (BeforeAdding is { } barrier)
                await barrier().ConfigureAwait(false);

            // Added and started under the lock, as at start: a stop that latched first finds none, and one after them stops them.
            lock (_lock)
            {
                if (_stopping)
                    return;
                var added = found.Select(Runner).ToList();
                _runners = [.. _runners.Concat(added).OrderBy(r => r.Package, PluginPackages.Order)];
                foreach (var r in added)
                {
                    _logger.LogInformation("Found the plugin {Folder} while running", r.Package.Folder);
                    if (!IsSupported(r))
                        LogUnsupported(r);
                    else if (!_state.IsOff(r.Package.Folder))
                        _ = r.StartAsync();
                }
            }
        }
        finally
        {
            _switching.Release();
        }
    }

    /// <summary>
    /// Latches stopping (no start after it starts anything), then stops every host in parallel within
    /// <see cref="PluginHostTimeouts.EngineStop"/> in all and kills the rest, closing each package so that nothing starts
    /// it again; a launch in flight is cancelled. The watch's timer goes with the latch: no look after it. Then waits for a
    /// turn on, off or reload, or a look, under way to finish.
    /// </summary>
    public async Task StopAllAsync()
    {
        IReadOnlyList<PluginHostRunner> runners;
        lock (_lock)
        {
            _stopping = true;
            runners = _runners;
            _watchTimer?.Dispose();
            _watchTimer = null;
        }

        if (runners.Count > 0)
            await Task.WhenAll(runners.Select(r => r.StopAsync(_options.Host.Timeouts.EngineStop, close: true))).ConfigureAwait(false);
        await _switching.WaitAsync().ConfigureAwait(false);
        _switching.Release();
    }

    public async ValueTask DisposeAsync() => await StopAllAsync().ConfigureAwait(false);

    /// <summary>The package in <paramref name="folder"/> (its name compared ignoring case), or null.</summary>
    internal PluginHostRunner? Find(string folder) =>
        Runners.FirstOrDefault(r => string.Equals(r.Package.Folder, folder, StringComparison.OrdinalIgnoreCase));

    /// <summary>Whether <paramref name="runner"/>'s package runs on this operating system (its <c>Platforms</c>); an unsupported one never starts.</summary>
    internal bool IsSupported(PluginHostRunner runner) => runner.Package.Info.RunsOn(_options.Platform);

    /// <summary>The user's choice for <paramref name="runner"/>'s package: on unless turned off.</summary>
    internal bool IsOn(PluginHostRunner runner) => !State.IsOff(runner.Package.Folder);

    private PluginStateFile State
    {
        get
        {
            lock (_lock)
                return _state;
        }
    }

    private bool Stopping
    {
        get
        {
            lock (_lock)
                return _stopping;
        }
    }

    /// <summary>
    /// The one-id-one-package rule, asked as <paramref name="runner"/>'s host of <paramref name="generation"/> lists
    /// <paramref name="ids"/>: null when it may take them, reserved for it in the same step (every later package whose
    /// running host has one of them is stopped, failed with <c>duplicateId</c>), else why not (a package earlier in the
    /// order has one, or the generation is no longer current: it then takes nothing and fails no one). The order is a
    /// start's (<see cref="PluginPackages.Order"/>), so a package found while running ranks as the next start ranks it.
    /// </summary>
    internal string? Claim(PluginHostRunner runner, int generation, IReadOnlyList<string> ids)
    {
        lock (_claims)
        {
            var others = Runners.Where(r => r != runner).Select(r => (Runner: r, Shared: r.ClaimedIds.Intersect(ids, StringComparer.Ordinal).FirstOrDefault()))
                .Where(o => o.Shared != null)
                .ToList();
            if (others.Where(o => PluginPackages.Order.Compare(o.Runner.Package, runner.Package) < 0).OrderBy(o => o.Runner.Package, PluginPackages.Order).FirstOrDefault()
                is { Runner: { } earlier, Shared: { } id })
                return $"its plugin {id} is provided by the plugin package {earlier.Package.Folder}, earlier in the list";
            if (!runner.Reserve(generation, ids))
                return PluginHostRunner.Superseded;
            foreach (var (later, shared) in others)
                later.FailDuplicate(null, $"its plugin {shared} is provided by the plugin package {runner.Package.Folder}, earlier in the list");
            return null;
        }
    }

    /// <summary>
    /// Records the user's choice for the package in <paramref name="folder"/>, then stops its host (within
    /// <see cref="PluginHostTimeouts.Stop"/>, then killed) or starts it (a failed one afresh). The choice is written first:
    /// a write that fails changes nothing.
    /// </summary>
    internal async Task<PluginSwitch> SetOnAsync(string folder, bool on) => (await SetOnRunnerAsync(folder, on).ConfigureAwait(false)).Outcome;

    /// <summary>
    /// <see cref="SetOnAsync"/>, with the package's runner when it is done (null otherwise), for the answer: a look after
    /// the switch may remove the package before the answer is written. The package is found once the switch's turn comes
    /// (a look before it may have removed it, or listed another in its place).
    /// </summary>
    internal async Task<(PluginSwitch Outcome, PluginHostRunner? Runner)> SetOnRunnerAsync(string folder, bool on)
    {
        await _switching.WaitAsync().ConfigureAwait(false);
        try
        {
            if (Find(folder) is not { } runner)
                return (PluginSwitch.NotFound, null);
            if (!IsSupported(runner))
                return (PluginSwitch.Unsupported, null);

            try
            {
                State.Set(runner.Package.Folder, on);
            }
            catch (PluginStateUnavailableException)
            {
                return (PluginSwitch.StateUnavailable, null);
            }
            catch (Exception ex) when ((ex is IOException or UnauthorizedAccessException) && State.IsOff(runner.Package.Folder) == !on)
            {
                // The file was replaced, only flushing its folder failed: it holds the choice, which the next start
                // reads, so the runtime follows it; the next change writes the file again.
                _logger.LogError(ex, "The plugin {Folder} is turned {OnOff}, but the plugin state file's folder couldn't be flushed", runner.Package.Folder, on ? "on" : "off");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.LogError(ex, "The plugin {Folder} couldn't be turned {OnOff}: the plugin state file couldn't be written", runner.Package.Folder, on ? "on" : "off");
                return (PluginSwitch.WriteFailed, null);
            }

            if (!on)
            {
                await runner.StopAsync(_options.Host.Timeouts.Stop).ConfigureAwait(false);
                return (PluginSwitch.Done, runner);
            }

            if (runner.State == PluginHostState.Failed)
                await runner.StopAsync(TimeSpan.Zero).ConfigureAwait(false);
            if (runner.State == PluginHostState.Stopped && !Stopping)
                _ = runner.StartAsync();
            return (PluginSwitch.Done, runner);
        }
        finally
        {
            _switching.Release();
        }
    }

    /// <summary>Stops the package's host (within <see cref="PluginHostTimeouts.Stop"/>, then killed) and starts it afresh, its restarts counted anew.</summary>
    internal async Task<PluginSwitch> ReloadAsync(string folder) => (await ReloadRunnerAsync(folder).ConfigureAwait(false)).Outcome;

    /// <summary><see cref="ReloadAsync"/>, with the package's runner when it is done (null otherwise), as <see cref="SetOnRunnerAsync"/>.</summary>
    internal async Task<(PluginSwitch Outcome, PluginHostRunner? Runner)> ReloadRunnerAsync(string folder)
    {
        await _switching.WaitAsync().ConfigureAwait(false);
        try
        {
            if (Find(folder) is not { } runner)
                return (PluginSwitch.NotFound, null);
            if (!IsSupported(runner))
                return (PluginSwitch.Unsupported, null);
            if (!IsOn(runner))
                return (PluginSwitch.NotRunning, null);
            await runner.StopAsync(_options.Host.Timeouts.Stop).ConfigureAwait(false);
            if (!Stopping)
                _ = runner.StartAsync();
            return (PluginSwitch.Done, runner);
        }
        finally
        {
            _switching.Release();
        }
    }
}

/// <summary>
/// Starts the plugin hosts once the engine listens (never inside the sensors' start-up wait: a host may take 30 s, and
/// the built-in sources come first), and stops them when the engine stops.
/// </summary>
public sealed class PluginService(PluginHostManager manager, IHostApplicationLifetime lifetime, ILogger<PluginService> logger) : IHostedService
{
    private Task _starting = Task.CompletedTask;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (!manager.Options.Enabled)
        {
            logger.LogInformation("Plugins are off (--no-plugins)");
            return Task.CompletedTask;
        }

        lifetime.ApplicationStarted.Register(() => _starting = Task.Run(manager.StartAllAsync));
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        // Latches stopping first: a start still queued starts nothing, and one under way is stopped, before it is awaited.
        await manager.StopAllAsync().ConfigureAwait(false);
        try
        {
            await _starting.ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Starting the plugin hosts failed");
        }
    }
}

public static class PluginServiceCollectionExtensions
{
    /// <summary>
    /// The plugins: the <c>plugins</c> sensor source (registered after the sources already added, so the built-in ones
    /// come first; off under <c>--no-plugins</c>), the hosts' manager, and the service that starts them once the engine listens.
    /// </summary>
    public static IServiceCollection AddPlugins(this IServiceCollection services, EngineOptions options, DataPaths paths, SettingsStore settings)
    {
        // The 1.x folder start-up checked the data folder against: what a host is given to write in is checked against it too.
        var v1Root = options.V1Dir ?? V1Folder.DefaultRoot();
        services.AddSingleton(sp => new PluginSensorSource(
            logger: sp.GetService<ILogger<PluginSensorSource>>(),
            enabled: sp.GetRequiredService<PluginOptions>().Enabled));
        services.AddSingleton<ISensorSource>(sp => sp.GetRequiredService<PluginSensorSource>());
        services.AddSingleton<IPluginProcessLauncher, PluginProcessLauncher>();
        services.AddSingleton(new PluginOptions
        {
            Enabled = !options.NoPlugins,
            BundledDirectory = options.BundledPlugins ?? Path.Combine(AppContext.BaseDirectory, "plugins"),
            InstalledDirectory = paths.PluginsDirectory,
            StateFile = Path.Combine(paths.Root, PluginStateFile.FileName),
            WatchInterval = TimeSpan.FromSeconds(2),
            Host = new PluginHostSettings
            {
                SettingsDirectory = paths.PluginSettingsDirectory,
                LogsDirectory = paths.PluginLogsDirectory,
                LogLevel = () => settings.Current.Settings.LogLevel.ToString().ToLowerInvariant(),
                WriteCheck = path => V1Folder.FindWriteProblem(v1Root, paths.Root, path),
            },
        });
        services.AddSingleton<PluginHostManager>();
        services.AddHostedService<PluginService>();
        return services;
    }
}
