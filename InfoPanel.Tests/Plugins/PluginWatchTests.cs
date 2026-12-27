using InfoPanel.Plugins;
using InfoPanel.Sensors;
using InfoPanel.Tests.Desktop;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace InfoPanel.Tests.Plugins;

// The watch over the data folder's plugins/ while the engine runs: a package copied in is found and started once two
// looks agree, one removed is stopped and unlisted, everything else changes nothing and is said once. Fake hosts
// (FakePluginHosts) on real pipes; the looks run on a clock that moves only when the test moves it, one interval a look.
// Every manager is stopped after its test within a bound, whatever the test left held (DisposeAsync).
public sealed class PluginWatchTests : IAsyncDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static readonly TimeSpan Every = TimeSpan.FromSeconds(2);

    private readonly ManualTime _time = new(new DateTimeOffset(2026, 12, 3, 9, 30, 0, TimeSpan.Zero));
    private readonly PluginSensorSource _source = new();
    private readonly string _root = PluginFixtures.NewTempRoot("ip-pw-");
    private readonly CapturingLoggerProvider _log = new();
    private readonly List<(PluginHostManager Manager, FakeLauncher Launcher)> _managers = [];
    private readonly List<TaskCompletionSource> _held = [];
    private TimeSpan _now;

    public PluginWatchTests() => Directory.CreateDirectory(Installed);

    /// <summary>
    /// Lets go of every hook and gate a test held, stops every manager and ends every fake host (one that ignores its
    /// shutdown would otherwise wait on the manual clock, which nothing moves now), each stop within
    /// <see cref="Eventually.Limit"/>: a test that fails half way fails, it never hangs.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        try
        {
            foreach (var held in _held)
                held.TrySetResult();
            foreach (var (manager, launcher) in _managers)
            {
                var stopping = manager.StopAllAsync();
                var until = DateTime.UtcNow + Eventually.Limit;
                while (!stopping.IsCompleted && DateTime.UtcNow < until)
                {
                    foreach (var process in launcher.Started)
                        process.Exit(0);
                    await Task.WhenAny(stopping, Task.Delay(10));
                }
                await stopping.WaitAsync(TimeSpan.Zero);
            }
        }
        finally
        {
            PluginFixtures.DeleteQuietly(_root);
        }
    }

    private string Bundled => Path.Combine(_root, "bundled");

    private string Data => Path.Combine(_root, "data");

    private string Installed => Path.Combine(Data, "plugins");

    private string StateFile => Path.Combine(Data, "plugin-state.json");

    // ---- T1, T2: a package added is found once two looks agree ----

    [Fact]
    public async Task A_package_added_while_running_is_found_at_the_look_after_the_one_that_first_saw_it_started_and_listed_in_folder_order()
    {
        Package(Installed, "InfoPanel.A");
        Package(Installed, "InfoPanel.C");
        var launcher = Launcher();
        var manager = Manager(launcher);
        _ = manager.StartAllAsync();
        await Running(manager.Find("InfoPanel.A")!);
        await Running(manager.Find("InfoPanel.C")!);
        await Look(manager);

        Package(Installed, "InfoPanel.B");
        await Look(manager);
        Assert.Null(manager.Find("InfoPanel.B"));
        // A look sooner than an interval after the first sight doesn't settle it either.
        await Bounded(manager.LookAsync());
        Assert.Null(manager.Find("InfoPanel.B"));

        await Look(manager);
        var b = manager.Find("InfoPanel.B");
        Assert.NotNull(b);
        Assert.Equal(["InfoPanel.A", "InfoPanel.B", "InfoPanel.C"], manager.Runners.Select(r => r.Package.Folder));
        await Running(b);
        Assert.Equal(SensorStatus.Live, _source.GetStatus(KeyOf("InfoPanel.B")));
        Assert.Equal(3, launcher.Started.Count);
        Assert.Single(_log.Lines, l => l == "Found the plugin InfoPanel.B while running");
    }

    [Fact]
    public async Task A_package_still_being_written_isnt_taken_until_two_looks_agree()
    {
        var launcher = Launcher();
        var manager = Manager(launcher);
        _ = manager.StartAllAsync();

        // The copy starts: the folder and its PluginInfo.ini.
        var folder = Path.Combine(Installed, "InfoPanel.B");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "PluginInfo.ini"), "[PluginInfo]\nName=B\n");
        await Look(manager);

        // A file added between two looks.
        var dll = Path.Combine(folder, "InfoPanel.B.dll");
        File.WriteAllText(dll, "half");
        await Look(manager);
        Assert.Null(manager.Find("InfoPanel.B"));

        // A file grown between two looks.
        File.AppendAllText(dll, " and the rest");
        await Look(manager);
        Assert.Null(manager.Find("InfoPanel.B"));
        Assert.Empty(launcher.Started);

        // Unchanged since: taken.
        await Look(manager);
        await Running(manager.Find("InfoPanel.B")!);
        Assert.Single(launcher.Started);
    }

    [Fact]
    public async Task A_package_folder_with_more_entries_than_a_look_reads_isnt_taken_while_it_has_said_once_and_taken_once_it_hasnt()
    {
        var launcher = Launcher();
        var manager = Manager(launcher);
        _ = manager.StartAllAsync();

        // A copy under way with more entries than a look reads: whether it is still being written can't be told, even
        // as its DLL grows.
        var folder = Package(Installed, "InfoPanel.B");
        var parts = Enumerable.Range(0, Budget).Select(i => Path.Combine(folder, $"part-{i:D3}.bin")).ToList();
        foreach (var part in parts)
            File.WriteAllBytes(part, []);
        for (var look = 0; look < 10; look++)
        {
            File.AppendAllText(Path.Combine(folder, "InfoPanel.B.dll"), " more");
            await Look(manager);
        }
        Assert.Null(manager.Find("InfoPanel.B"));
        Assert.Empty(launcher.Started);
        Assert.Single(_log.Lines, l => l == $"The plugin folder InfoPanel.B holds more than {Budget} entries, so it isn't taken while it does");

        // Fewer again: taken once two looks agree.
        foreach (var part in parts)
            File.Delete(part);
        await Look(manager);
        Assert.Null(manager.Find("InfoPanel.B"));
        await Look(manager);
        await Running(manager.Find("InfoPanel.B")!);
        Assert.Single(_log.Lines, l => l.StartsWith("The plugin folder InfoPanel.B holds more than ", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Two_looks_agree_by_the_clocks_elapsed_time_so_the_computers_clock_set_back_delays_no_add_or_removal()
    {
        var folder = Package(Installed, "InfoPanel.A");
        var launcher = Launcher();
        var manager = Manager(launcher);
        _ = manager.StartAllAsync();
        await Running(manager.Find("InfoPanel.A")!);

        Package(Installed, "InfoPanel.B");
        Directory.Delete(folder, recursive: true);
        await Look(manager);
        // The computer's clock is set back an hour between two looks an interval apart.
        _time.SetWallClockBack(TimeSpan.FromHours(1));
        await Look(manager);

        Assert.Equal(["InfoPanel.B"], manager.Runners.Select(r => r.Package.Folder));
        await Running(manager.Find("InfoPanel.B")!);
    }

    // ---- T3: the user's off and the package's platforms ----

    [Fact]
    public async Task An_added_package_turned_off_is_listed_off_and_one_for_another_platform_is_unsupported_neither_started()
    {
        // The off choice of a package removed before this start is kept: put back, it stays off.
        File.WriteAllText(StateFile, """{"format":"infopanel.plugin-state/1","off":["InfoPanel.B"]}""");
        var launcher = Launcher();
        var manager = Manager(launcher, platform: "macos");
        _ = manager.StartAllAsync();

        Package(Installed, "InfoPanel.B");
        Package(Installed, "InfoPanel.W", "[PluginInfo]\nPlatforms=windows\n");
        await Look(manager);
        await Look(manager);

        var (b, w) = (manager.Find("InfoPanel.B")!, manager.Find("InfoPanel.W")!);
        Assert.False(manager.IsOn(b));
        Assert.True(manager.IsOn(w));
        Assert.False(manager.IsSupported(w));
        Assert.Equal(PluginHostState.Stopped, b.State);
        Assert.Equal(PluginHostState.Stopped, w.State);
        Assert.Empty(launcher.Started);
        Assert.Single(_log.Lines, l => l == "The plugin InfoPanel.W isn't started: it runs only on windows");
    }

    // ---- T4, T5: what isn't taken is said once ----

    [Fact]
    public async Task A_folder_that_isnt_a_package_is_skipped_with_one_warning_over_ten_looks_and_taken_once_it_becomes_one()
    {
        Package(Bundled, "InfoPanel.Bun");
        var launcher = Launcher();
        var manager = Manager(launcher);
        _ = manager.StartAllAsync();
        await Running(manager.Find("InfoPanel.Bun")!);

        Directory.CreateDirectory(Path.Combine(Installed, "Not a package"));
        Directory.CreateDirectory(Path.Combine(Installed, "InfoPanel.NoDll"));
        Package(Installed, "InfoPanel.Bun");
        var links = !OperatingSystem.IsWindows();
        if (links)
            Directory.CreateSymbolicLink(Path.Combine(Installed, "InfoPanel.Link"), Package(Path.Combine(_root, "elsewhere"), "InfoPanel.Link"));
        File.WriteAllText(Path.Combine(Installed, "notes.txt"), "a file");
        Directory.CreateDirectory(Path.Combine(Installed, ".staged"));

        for (var look = 0; look < 10; look++)
            await Look(manager);

        Assert.Equal(["InfoPanel.Bun"], manager.Runners.Select(r => r.Package.Folder));
        Assert.Single(_log.Lines, l => l.StartsWith("Skipped Not a package in ", StringComparison.Ordinal));
        Assert.Single(_log.Lines, l => l == "Skipped the plugin InfoPanel.NoDll: it has no InfoPanel.NoDll.dll");
        Assert.Single(_log.Lines, l => l == "Skipped the installed plugin InfoPanel.Bun: a bundled plugin has its name");
        if (links)
            Assert.Single(_log.Lines, l => l == "Skipped InfoPanel.Link in the plugins folder: it is a link, which the engine doesn't follow");
        Assert.DoesNotContain(_log.Lines, l => l.Contains("notes.txt", StringComparison.Ordinal) || l.Contains(".staged", StringComparison.Ordinal));
        Assert.Single(launcher.Started);

        // Its DLL arrives: judged again once two looks agree, and taken.
        File.WriteAllText(Path.Combine(Installed, "InfoPanel.NoDll", "InfoPanel.NoDll.dll"), "not loaded: the hosts are fakes");
        await Look(manager);
        await Look(manager);
        await Running(manager.Find("InfoPanel.NoDll")!);
        for (var look = 0; look < 3; look++)
            await Look(manager);
        Assert.Single(_log.Lines, l => l == "Skipped the plugin InfoPanel.NoDll: it has no InfoPanel.NoDll.dll");
        Assert.Single(_log.Lines, l => l.StartsWith("Skipped Not a package in ", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_panel_package_added_while_running_isnt_taken_and_says_so_once_over_ten_looks()
    {
        var launcher = Launcher();
        var manager = Manager(launcher);
        _ = manager.StartAllAsync();

        var panel = Package(Installed, "InfoPanel.Panels.Foo");
        File.WriteAllText(Path.Combine(panel, "panel.json"), "{}");
        for (var look = 0; look < 10; look++)
            await Look(manager);

        Assert.Empty(manager.Runners);
        Assert.Empty(launcher.Started);
        Assert.Single(_log.Lines, l => l.Contains("InfoPanel.Panels.Foo", StringComparison.Ordinal));
        Assert.Contains("The panel package InfoPanel.Panels.Foo is read when the engine starts", _log.Lines);
    }

    // ---- T6, T7: removed and changed packages ----

    [Fact]
    public async Task A_removed_package_is_stopped_killed_past_5_s_unlisted_its_sensors_unavailable_never_restarted_and_its_choice_settings_and_logs_kept()
    {
        Package(Installed, "InfoPanel.A");
        Package(Installed, "InfoPanel.B");
        File.WriteAllText(StateFile, """{"format":"infopanel.plugin-state/1","off":["InfoPanel.B"]}""");
        var settings = Path.Combine(Data, "plugin-settings", "InfoPanel.A");
        Directory.CreateDirectory(settings);
        File.WriteAllText(Path.Combine(settings, "w-a.json"), "{}");
        var logs = Path.Combine(Data, "logs", "plugins");
        Directory.CreateDirectory(logs);
        File.WriteAllText(Path.Combine(logs, "InfoPanel.A-20261203.log"), "a line");
        var launcher = new FakeLauncher(c => new FakeHost { PluginId = IdOf(c.PluginDll), IgnoresShutdown = true });
        var manager = Manager(launcher);
        _ = manager.StartAllAsync();
        var a = manager.Find("InfoPanel.A")!;
        await Running(a);
        Assert.Equal(SensorStatus.Live, _source.GetStatus(KeyOf("InfoPanel.A")));
        var host = launcher.Started.Single();

        Directory.Delete(Path.Combine(Installed, "InfoPanel.A"), recursive: true);
        Directory.Delete(Path.Combine(Installed, "InfoPanel.B"), recursive: true);
        await Look(manager);
        Assert.Equal(PluginHostState.Running, a.State);
        Assert.Equal(2, manager.Runners.Count);

        // The second look agrees: A is asked to shut down; it doesn't, and is killed after 5 s.
        await Armed(_now + Every);
        await Advance(Every);
        await Eventually.Until(() => host.ShutdownsAsked == 1, "the removed package's host is asked to shut down");
        Assert.False(host.HasExited);
        await Armed(_now + TimeSpan.FromSeconds(5));
        await Advance(TimeSpan.FromSeconds(5));
        await manager.Looking.WaitAsync(Eventually.Limit, Ct);
        Assert.True(host.Killed);

        Assert.Empty(manager.Runners);
        Assert.Null(manager.Find("InfoPanel.A"));
        Assert.Equal(PluginHostState.Stopped, a.State);
        Assert.Equal(SensorStatus.Unavailable, _source.GetStatus(KeyOf("InfoPanel.A")));
        Assert.Equal(0, _source.CountOf("InfoPanel.A"));
        Assert.Contains("The plugin InfoPanel.A was removed from the plugins folder, so it is stopped", _log.Lines);

        // Nothing starts it again: not the restart delay, not a later look.
        for (var look = 0; look < 3; look++)
            await Look(manager);
        await Bounded(a.StartAsync());
        Assert.Equal(PluginHostState.Stopped, a.State);
        Assert.Single(launcher.Started);

        Assert.Equal("""{"format":"infopanel.plugin-state/1","off":["InfoPanel.B"]}""", File.ReadAllText(StateFile));
        Assert.True(File.Exists(Path.Combine(settings, "w-a.json")));
        Assert.True(File.Exists(Path.Combine(logs, "InfoPanel.A-20261203.log")));
    }

    [Fact]
    public async Task A_package_removed_while_its_crashed_host_waits_to_restart_is_never_started_again()
    {
        var folder = Package(Installed, "InfoPanel.A");
        var launcher = Launcher();
        // The restart's delay longer than an interval: the removal's second look comes before the restart is due.
        var delay = TimeSpan.FromSeconds(3);
        var manager = Manager(launcher, timeouts: PluginHostTimeouts.Default with { RestartDelay = delay });
        _ = manager.StartAllAsync();
        var a = manager.Find("InfoPanel.A")!;
        await Running(a);

        Directory.Delete(folder, recursive: true);
        await Look(manager);
        // Its host crashes: a restart is due after the delay.
        launcher.Started[0].Exit(1);
        await Eventually.Until(() => a.State == PluginHostState.Restarting, "the crashed host waits to restart");
        await Armed(_now + delay);

        await Look(manager);
        Assert.Empty(manager.Runners);
        Assert.Equal(PluginHostState.Stopped, a.State);

        // Past the restart's time, and later looks: nothing starts it.
        await Advance(delay);
        for (var look = 0; look < 3; look++)
            await Look(manager);
        Assert.Single(launcher.Started);
        Assert.Equal(PluginHostState.Stopped, a.State);
    }

    [Fact]
    public async Task A_DLL_gone_at_one_look_and_back_at_the_next_removes_nothing()
    {
        var folder = Package(Installed, "InfoPanel.A");
        var launcher = Launcher();
        var manager = Manager(launcher);
        _ = manager.StartAllAsync();
        var a = manager.Find("InfoPanel.A")!;
        await Running(a);

        // Replaced by delete-then-copy, a look in between.
        var dll = Path.Combine(folder, "InfoPanel.A.dll");
        File.Move(dll, dll + ".old");
        await Look(manager);
        File.Move(dll + ".old", dll);
        for (var look = 0; look < 3; look++)
            await Look(manager);

        Assert.Same(a, manager.Find("InfoPanel.A"));
        Assert.Equal(PluginHostState.Running, a.State);
        Assert.Equal(0, launcher.Started[0].ShutdownsAsked);
        Assert.Single(launcher.Started);
    }

    [Fact]
    public async Task A_listed_packages_DLL_rewritten_in_place_neither_stops_nor_starts_it()
    {
        var folder = Package(Installed, "InfoPanel.A");
        var launcher = Launcher();
        var manager = Manager(launcher);
        _ = manager.StartAllAsync();
        var a = manager.Find("InfoPanel.A")!;
        await Running(a);
        // The watch has looked at it as it was before it changes.
        for (var look = 0; look < 2; look++)
            await Look(manager);

        File.WriteAllText(Path.Combine(folder, "InfoPanel.A.dll"), "a new build, longer than the one it replaces");
        File.WriteAllText(Path.Combine(folder, "PluginInfo.ini"), "[PluginInfo]\nName=A, rebuilt\n");
        for (var look = 0; look < 4; look++)
            await Look(manager);

        Assert.Same(a, manager.Find("InfoPanel.A"));
        Assert.Equal(PluginHostState.Running, a.State);
        Assert.Equal(0, launcher.Started[0].ShutdownsAsked);
        Assert.Single(launcher.Started);
    }

    // ---- T8: a listing that fails changes nothing ----

    [Theory]
    [InlineData("unlistable")]
    [InlineData("over the budget")]
    [InlineData("a link to nothing")]
    [InlineData("the data folder gone")]
    public async Task A_listing_that_fails_adds_and_removes_nothing_with_one_warning_over_ten_looks_and_one_line_when_it_lists_again(string how)
    {
        Assert.SkipWhen(OperatingSystem.IsWindows() && how is "unlistable" or "a link to nothing",
            "Windows: a folder made unlistable needs its ACL changed, and a symbolic link needs privileges.");
        // The engine's looks list as many entries as start-up; these list fewer (Budget).
        Assert.Equal(PluginPackages.ListingEntries, Options("macos").WatchListingEntries);
        // Through a link to the real folder when the link is what fails.
        var real = how == "a link to nothing" ? Path.Combine(_root, "real-plugins") : Installed;
        if (how == "a link to nothing")
        {
            Directory.Delete(Installed);
            Directory.CreateDirectory(real);
            Directory.CreateSymbolicLink(Installed, real);
        }
        Package(real, "InfoPanel.A");
        var launcher = Launcher();
        var manager = Manager(launcher);
        _ = manager.StartAllAsync();
        var a = manager.Find("InfoPanel.A")!;
        await Running(a);
        Package(real, "InfoPanel.B");

        Action restore = how switch
        {
            "unlistable" => Unlistable(Installed),
            "over the budget" => OverTheBudget(Installed),
            "a link to nothing" => Moved(real, real + "-away"),
            _ => Moved(Data, Data + "-away"),
        };
        for (var look = 0; look < 10; look++)
            await Look(manager);

        Assert.Same(a, manager.Find("InfoPanel.A"));
        Assert.Null(manager.Find("InfoPanel.B"));
        Assert.Equal(PluginHostState.Running, a.State);
        Assert.Single(_log.Lines, l => l.StartsWith($"The plugins folder {Installed} can't be listed, so no plugin is added or removed until it can: ", StringComparison.Ordinal));

        restore();
        await Look(manager);
        Assert.Single(_log.Lines, l => l == $"The plugins folder {Installed} can be listed again");
        // Listing again, it acts as ever: B, settled since, is taken once two looks agree.
        await Look(manager);
        await Running(manager.Find("InfoPanel.B")!);
        Assert.Same(a, manager.Find("InfoPanel.A"));
        Assert.Single(_log.Lines, l => l.Contains("can't be listed", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_plugins_folder_removed_while_the_data_folder_stays_removes_its_packages_after_two_looks()
    {
        Package(Installed, "InfoPanel.A");
        Package(Bundled, "InfoPanel.Bun");
        var launcher = Launcher();
        var manager = Manager(launcher);
        _ = manager.StartAllAsync();
        await Running(manager.Find("InfoPanel.A")!);

        Directory.Move(Installed, Path.Combine(Data, "plugins-moved"));
        await Look(manager);
        Assert.NotNull(manager.Find("InfoPanel.A"));
        await Look(manager);

        Assert.Equal(["InfoPanel.Bun"], manager.Runners.Select(r => r.Package.Folder));
        Assert.DoesNotContain(_log.Lines, l => l.Contains("can't be listed", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_package_seen_once_before_a_listing_failed_is_taken_only_at_the_second_look_after_it_lists_again()
    {
        var launcher = Launcher();
        var manager = Manager(launcher);
        _ = manager.StartAllAsync();

        Package(Installed, "InfoPanel.B");
        await Look(manager);
        var restore = OverTheBudget(Installed);
        await Look(manager);
        restore();

        // Two agreeing looks in a row: the one before the failure doesn't count.
        await Look(manager);
        Assert.Null(manager.Find("InfoPanel.B"));
        await Look(manager);
        await Running(manager.Find("InfoPanel.B")!);
    }

    [Fact]
    public async Task A_look_that_fails_unexpectedly_warns_once_over_ten_looks_and_says_once_when_it_works_again()
    {
        var launcher = Launcher();
        var manager = Manager(launcher);
        var failing = true;
        manager.BeforeLooking = () => Volatile.Read(ref failing) ? throw new InvalidOperationException("a fault") : Task.CompletedTask;
        _ = manager.StartAllAsync();

        Package(Installed, "InfoPanel.B");
        for (var look = 0; look < 10; look++)
            await Look(manager);
        Assert.Single(_log.Lines, l => l.StartsWith("Looking for plugins added or removed failed", StringComparison.Ordinal));
        Assert.Empty(manager.Runners);

        Volatile.Write(ref failing, false);
        await Look(manager);
        await Look(manager);
        await Running(manager.Find("InfoPanel.B")!);
        for (var look = 0; look < 3; look++)
            await Look(manager);
        Assert.Single(_log.Lines, l => l == "Looking for plugins added or removed works again");
        Assert.Single(_log.Lines, l => l.StartsWith("Looking for plugins added or removed failed", StringComparison.Ordinal));
    }

    // ---- T9: one plugin id, one package, in a restart's order ----

    [Fact]
    public async Task A_package_found_while_running_ranks_for_a_shared_plugin_id_as_a_restart_would()
    {
        Package(Installed, "InfoPanel.B");
        var launcher = new FakeLauncher(_ => new FakeHost { PluginId = "dup" });
        var manager = Manager(launcher);
        _ = manager.StartAllAsync();
        var b = manager.Find("InfoPanel.B")!;
        await Running(b);

        // Earlier by folder name: it takes the id, and the running one fails.
        Package(Installed, "InfoPanel.A");
        await Look(manager);
        await Look(manager);
        var a = manager.Find("InfoPanel.A")!;
        await Running(a);
        await Eventually.Until(() => b.State == PluginHostState.Failed, "the later package fails");
        Assert.Equal("duplicateId", b.ReasonCode);
        Assert.Equal("its plugin dup is provided by the plugin package InfoPanel.A, earlier in the list", b.Reason);

        // Later by folder name: it fails.
        Package(Installed, "InfoPanel.C");
        await Look(manager);
        await Look(manager);
        var c = manager.Find("InfoPanel.C")!;
        await Eventually.Until(() => c.State == PluginHostState.Failed, "the package found later by name fails");
        Assert.Equal("duplicateId", c.ReasonCode);
        Assert.Equal("its plugin dup is provided by the plugin package InfoPanel.A, earlier in the list", c.Reason);
        Assert.Equal(PluginHostState.Running, a.State);
        Assert.Equal(SensorStatus.Live, _source.GetStatus(SensorKey.Plugin("/dup/c/v")));
        Assert.Equal(["InfoPanel.A", "InfoPanel.B", "InfoPanel.C"], manager.Runners.Select(r => r.Package.Folder));
    }

    [Fact]
    public async Task A_package_skipped_for_another_packages_name_in_another_case_is_taken_once_that_package_is_removed()
    {
        Assert.SkipUnless(CaseSensitive(Installed), "This disk ignores case (macOS and Windows by default): two folders can't have names that differ only by case.");
        Package(Installed, "InfoPanel.A");
        var launcher = Launcher();
        var manager = Manager(launcher);
        _ = manager.StartAllAsync();
        await Running(manager.Find("InfoPanel.A")!);

        Package(Installed, "InfoPanel.a");
        for (var look = 0; look < 4; look++)
            await Look(manager);
        Assert.Equal(["InfoPanel.A"], manager.Runners.Select(r => r.Package.Folder));
        Assert.Single(_log.Lines, l => l.StartsWith("Skipped the installed plugin InfoPanel.a: ", StringComparison.Ordinal));

        // The package it was skipped for goes: it is taken, as a restart would take it, and the skip isn't said again.
        Directory.Delete(Path.Combine(Installed, "InfoPanel.A"), recursive: true);
        for (var look = 0; look < 4; look++)
            await Look(manager);
        Assert.Equal(["InfoPanel.a"], manager.Runners.Select(r => r.Package.Folder));
        await Running(manager.Runners.Single());
        Assert.Single(_log.Lines, l => l.StartsWith("Skipped the installed plugin InfoPanel.a: ", StringComparison.Ordinal));
    }

    // ---- T10: a look, a switch and the stop ----

    [Fact]
    public async Task A_look_held_between_judging_and_adding_while_the_engine_stops_starts_no_host_then_or_after()
    {
        var launcher = Launcher();
        var manager = Manager(launcher);
        var (judged, release) = Hook(manager);
        _ = manager.StartAllAsync();

        Package(Installed, "InfoPanel.B");
        await Look(manager);
        await Armed(_now + Every);
        await Advance(Every);
        await judged.WaitAsync(Eventually.Limit, Ct);

        var stopping = manager.StopAllAsync();
        Assert.False(stopping.IsCompleted);
        release.SetResult();
        await stopping.WaitAsync(Eventually.Limit, Ct);
        await manager.Looking.WaitAsync(Eventually.Limit, Ct);

        Assert.Empty(manager.Runners);
        Assert.Empty(launcher.Started);
        await Advance(TimeSpan.FromSeconds(10));
        await Bounded(manager.LookAsync());
        Assert.Empty(manager.Runners);
        Assert.Empty(launcher.Started);
    }

    [Fact]
    public async Task A_turn_off_waits_for_a_look_under_way_and_runs_after_it()
    {
        Package(Installed, "InfoPanel.A");
        var launcher = Launcher();
        var manager = Manager(launcher);
        var (judged, release) = Hook(manager);
        _ = manager.StartAllAsync();
        var a = manager.Find("InfoPanel.A")!;
        await Running(a);

        Package(Installed, "InfoPanel.B");
        await Look(manager);
        await Armed(_now + Every);
        await Advance(Every);
        await judged.WaitAsync(Eventually.Limit, Ct);

        var off = manager.SetOnAsync("InfoPanel.A", on: false);
        Assert.False(off.IsCompleted);
        Assert.Equal(PluginHostState.Running, a.State);
        Assert.Equal(0, launcher.Started[0].ShutdownsAsked);

        release.SetResult();
        Assert.Equal(PluginSwitch.Done, await off.WaitAsync(Eventually.Limit, Ct));
        await manager.Looking.WaitAsync(Eventually.Limit, Ct);
        Assert.Equal(PluginHostState.Stopped, a.State);
        await Running(manager.Find("InfoPanel.B")!);
    }

    [Theory]
    [InlineData("reload")]
    [InlineData("off")]
    public async Task A_reload_or_turn_off_that_waited_for_the_look_removing_its_package_finds_no_package_and_starts_no_host(string how)
    {
        var folder = Package(Installed, "InfoPanel.A");
        var gate = Held();
        var launcher = new FakeLauncher(c => new FakeHost { PluginId = IdOf(c.PluginDll), ShutdownGate = gate.Task });
        var manager = Manager(launcher);
        _ = manager.StartAllAsync();
        var a = manager.Find("InfoPanel.A")!;
        await Running(a);

        Directory.Delete(folder, recursive: true);
        await Look(manager);
        await Armed(_now + Every);
        await Advance(Every);
        await Eventually.Until(() => launcher.Started[0].ShutdownsAsked == 1, "the removal asks the host to shut down");

        // Queued behind the look: once it runs, the package is gone, and it says so (the API answers 404, not 500).
        var switched = how == "off" ? manager.SetOnAsync("InfoPanel.A", on: false) : manager.ReloadAsync("InfoPanel.A");
        Assert.False(switched.IsCompleted);
        gate.SetResult();
        await manager.Looking.WaitAsync(Eventually.Limit, Ct);
        Assert.Equal(PluginSwitch.NotFound, await switched.WaitAsync(Eventually.Limit, Ct));

        Assert.Null(manager.Find("InfoPanel.A"));
        Assert.Equal(PluginHostState.Stopped, a.State);
        Assert.Single(launcher.Started);
        Assert.True(launcher.Started[0].HasExited);
        // No choice is written for a package that is gone.
        Assert.False(File.Exists(StateFile));
    }

    [Fact]
    public async Task After_the_engines_stop_no_watch_timer_is_due_and_moving_the_clock_looks_no_more()
    {
        var launcher = Launcher();
        var manager = Manager(launcher);
        _ = manager.StartAllAsync();
        Assert.True(_time.HasTimerDueAt(_now + Every));

        await Bounded(manager.StopAllAsync());
        Assert.False(_time.HasTimerDueAt(_now + Every));

        Package(Installed, "InfoPanel.B");
        for (var step = 0; step < 5; step++)
            await Advance(Every);
        await manager.Looking.WaitAsync(Eventually.Limit, Ct);
        Assert.Empty(manager.Runners);
        Assert.Empty(launcher.Started);
    }

    // ---- T11: no watch ----

    [Theory]
    [InlineData(false, 2)]
    [InlineData(true, null)]
    public async Task Without_plugins_or_without_an_interval_there_is_no_watch(bool enabled, int? seconds)
    {
        var launcher = Launcher();
        var options = Options("macos") with { Enabled = enabled, WatchInterval = seconds is { } s ? TimeSpan.FromSeconds(s) : null };
        var manager = Kept(new PluginHostManager(options, launcher, _source, _time, new Microsoft.Extensions.Logging.LoggerFactory([_log])), launcher);
        // Every look at the folder passes this hook first.
        var looks = 0;
        manager.BeforeLooking = () =>
        {
            Interlocked.Increment(ref looks);
            return Task.CompletedTask;
        };
        _ = manager.StartAllAsync();

        Package(Installed, "InfoPanel.B");
        for (var step = 0; step < 5; step++)
        {
            await Advance(Every);
            await Bounded(manager.LookAsync());
        }

        // No timer was ever made (no packages, so no host's either), and the folder was never looked at.
        Assert.Equal(0, _time.TimersCreated);
        Assert.Equal(0, Volatile.Read(ref looks));
        Assert.Empty(manager.Runners);
        Assert.Empty(launcher.Started);
        Assert.DoesNotContain(_log.Lines, l => l.Contains("InfoPanel.B", StringComparison.Ordinal));
    }

    // ---- helpers ----

    /// <summary>The fake host's plugin id for a package: its name's tail, lower case (each package its own).</summary>
    private static string IdOf(string dll) => "w-" + Path.GetFileNameWithoutExtension(dll)["InfoPanel.".Length..].ToLowerInvariant();

    private static SensorKey KeyOf(string folder) => SensorKey.Plugin($"/{IdOf(folder + ".dll")}/c/v");

    private static FakeLauncher Launcher() => new(c => new FakeHost { PluginId = IdOf(c.PluginDll) });

    /// <summary>A package folder <paramref name="name"/> in <paramref name="parent"/>, with a DLL file (the hosts are fakes) and <paramref name="ini"/> as its PluginInfo.ini.</summary>
    private static string Package(string parent, string name, string? ini = null)
    {
        var folder = Path.Combine(parent, name);
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, name + ".dll"), "not loaded: the hosts are fakes");
        if (ini != null)
            File.WriteAllText(Path.Combine(folder, "PluginInfo.ini"), ini);
        return folder;
    }

    private PluginHostManager Manager(FakeLauncher launcher, string platform = "macos", PluginHostTimeouts? timeouts = null)
    {
        var options = Options(platform) with { WatchInterval = Every, WatchListingEntries = Budget };
        if (timeouts != null)
            options = options with { Host = options.Host with { Timeouts = timeouts } };
        return Kept(new PluginHostManager(options, launcher, _source, _time, new Microsoft.Extensions.Logging.LoggerFactory([_log])), launcher);
    }

    /// <summary>A manager the test's end stops (<see cref="DisposeAsync"/>).</summary>
    private PluginHostManager Kept(PluginHostManager manager, FakeLauncher launcher)
    {
        _managers.Add((manager, launcher));
        return manager;
    }

    /// <summary>A barrier or gate the test's end lets go of, should the test fail before it does.</summary>
    private TaskCompletionSource Held()
    {
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _held.Add(held);
        return held;
    }

    /// <summary>A step the test awaits, bounded: a regression fails it, it never hangs the run.</summary>
    private static Task Bounded(Task step) => step.WaitAsync(Eventually.Limit, Ct);

    private static Task<T> Bounded<T>(Task<T> step) => step.WaitAsync(Eventually.Limit, Ct);

    /// <summary>The entries a look lists here: start-up's 10,000 would make the folder over it slow to fill.</summary>
    private const int Budget = 50;

    private PluginOptions Options(string platform) => new()
    {
        BundledDirectory = Bundled,
        InstalledDirectory = Installed,
        StateFile = StateFile,
        Platform = platform,
        Host = new PluginHostSettings
        {
            SettingsDirectory = Path.Combine(Data, "plugin-settings"),
            LogsDirectory = Path.Combine(Data, "logs", "plugins"),
        },
    };

    /// <summary>The look's hook between judging and adding: completes the first task once a look reaches it, and holds the look until the second is set.</summary>
    private (Task Judged, TaskCompletionSource Release) Hook(PluginHostManager manager)
    {
        var judged = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = Held();
        manager.BeforeAdding = async () =>
        {
            judged.TrySetResult();
            await release.Task;
        };
        return (judged.Task, release);
    }

    /// <summary>One look: the clock moved by the interval, which the watch's timer is armed for, and the look it starts waited for.</summary>
    private async Task Look(PluginHostManager manager)
    {
        await Armed(_now + Every);
        await Advance(Every);
        await manager.Looking.WaitAsync(Eventually.Limit, Ct);
    }

    private static Task Running(PluginHostRunner runner) =>
        Eventually.Until(() => runner.State == PluginHostState.Running, $"{runner.Package.Folder}'s host runs");

    private Task Armed(TimeSpan at) => Eventually.Until(() => _time.HasTimerDueAt(at), $"a timer due at {at} is armed");

    private async Task Advance(TimeSpan by)
    {
        _time.Advance(by);
        _now += by;
        await Task.Yield();
    }

    private static Action Unlistable(string folder)
    {
        var mode = File.GetUnixFileMode(folder);
        File.SetUnixFileMode(folder, UnixFileMode.None);
        return () => File.SetUnixFileMode(folder, mode);
    }

    private static Action OverTheBudget(string folder)
    {
        var extra = Enumerable.Range(0, Budget).Select(i => Path.Combine(folder, $"extra-{i:D5}.txt")).ToList();
        foreach (var file in extra)
            File.WriteAllBytes(file, []);
        return () =>
        {
            foreach (var file in extra)
                File.Delete(file);
        };
    }

    /// <summary>Whether names in <paramref name="folder"/> differ by case (a file made there isn't found under another case).</summary>
    private static bool CaseSensitive(string folder)
    {
        var probe = Path.Combine(folder, "case-probe");
        File.WriteAllText(probe, "");
        try
        {
            return !File.Exists(Path.Combine(folder, "CASE-PROBE"));
        }
        finally
        {
            File.Delete(probe);
        }
    }

    private static Action Moved(string from, string to)
    {
        Directory.Move(from, to);
        return () => Directory.Move(to, from);
    }

    /// <summary>Every log line, formatted, whatever its level.</summary>
    private sealed class CapturingLoggerProvider : Microsoft.Extensions.Logging.ILoggerProvider
    {
        private readonly List<string> _lines = [];

        public IReadOnlyList<string> Lines
        {
            get
            {
                lock (_lines)
                    return [.. _lines];
            }
        }

        public Microsoft.Extensions.Logging.ILogger CreateLogger(string categoryName) => new Logger(this);

        public void Dispose()
        {
        }

        private sealed class Logger(CapturingLoggerProvider provider) : Microsoft.Extensions.Logging.ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;

            public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state, Exception? exception,
                Func<TState, Exception?, string> formatter)
            {
                lock (provider._lines)
                    provider._lines.Add(formatter(state, exception) + (exception?.ToString() ?? ""));
            }
        }
    }
}
