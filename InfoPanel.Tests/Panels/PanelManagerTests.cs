using InfoPanel.Core.Tests.Panels.Usb;
using InfoPanel.Output;
using InfoPanel.Panels;
using InfoPanel.Panels.BeadaPanel;
using InfoPanel.Panels.Usb;
using Serilog.Events;
using Xunit;

namespace InfoPanel.Tests.Panels;

/// <summary>
/// The panel manager over the fake USB backend, with a host that attaches sinks without rendering: detection, matching
/// by serial then port, saving new panels off, the sessions each saved panel wants, and their ends.
/// </summary>
public sealed class PanelManagerTests : IAsyncDisposable
{
    private const string Serial = "934072005c00481401044f2420751fd6";

    private readonly string _folder = Directory.CreateTempSubdirectory("panels-manager-").FullName;
    private readonly FakeUsbBackend _backend = new();
    private readonly HashSet<string> _ready = ["p-1", "p-2"];
    private readonly List<IFrameSink> _attached = [];
    private readonly List<LogEvent> _events;
    private readonly Serilog.ILogger _logger;
    private PanelManager? _manager;
    private int _writes; // devices.json's writes by the manager, after the panels a test saves first

    public PanelManagerTests() => (_logger, _events) = PanelStoreTests.Logged();

    private string StoreFile => Path.Combine(_folder, PanelStore.FileName);

    public async ValueTask DisposeAsync()
    {
        if (_manager != null)
            await _manager.DisposeAsync();
        Directory.Delete(_folder, recursive: true);
    }

    /// <summary>A BeadaPanel 8 as the owner's reports itself: model code 21, PanelLink 2, platform 5, 1920 × 480.</summary>
    private static byte[] Reply(string serial = Serial, byte modelCode = 21) =>
        PanelReplies.Info(2, 5, modelCode, 1920, 480, serial);

    private FakeUsbDevice Plug(byte address, string port, string serial = Serial, byte modelCode = 21) =>
        _backend.Add(new FakeUsbDevice(new UsbDeviceId(BeadaPanelProtocol.VendorId, BeadaPanelProtocol.ProductId, 0, address, port))
        {
            Reply = Reply(serial, modelCode),
            UsbSerial = serial,
        });

    private PanelManager Manager(params SavedPanel[] saved)
    {
        var store = PanelStore.Read(StoreFile, _logger);
        if (saved.Length > 0)
            store.Save(saved);
        var write = store.Writer;
        store.Writer = (path, bytes, replaced) =>
        {
            Interlocked.Increment(ref _writes);
            write(path, bytes, replaced);
        };
        var host = new PanelHost(
            ProfileReady: id => { lock (_ready) return _ready.Contains(id); },
            Attach: sink => { lock (_attached) _attached.Add(sink); return true; },
            Detach: sink => { lock (_attached) _attached.Remove(sink); },
            RequestChanged: _ => { },
            Refresh: _ => { },
            FrameRate: () => 15);
        _manager = new PanelManager(_backend, store, host, _backend.Clock, _logger,
            new PanelRunnerOptions { KeepAlive = Timeout.InfiniteTimeSpan });
        _manager.Start(passes: false);
        return _manager;
    }

    private static async Task<PanelStatus> Until(PanelManager manager, Func<PanelStatus, bool> wanted, int index = 0)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (true)
        {
            var list = await manager.ListAsync();
            if (list.Count > index && wanted(list[index]))
                return list[index];
            if (DateTime.UtcNow > deadline)
                throw new TimeoutException($"the panel never got there: {(list.Count > index ? list[index] : "none listed")}");
            await Task.Delay(10, TestContext.Current.CancellationToken);
        }
    }

    /// <summary>Raw: these tests hold the raw stream's transcript (its start, black frame and end); <see cref="PanelJpegManagerTests"/> runs Auto.</summary>
    private static SavedPanel Saved(string? serial = Serial, string port = "0-1", bool enabled = true, string? profile = "p-1") =>
        new("0f8e4a52-6c1b-4f38-9a57-2d1c3b4e5f60", SavedPanel.BeadaPanelFamily, "8", serial, port, enabled, profile, Encoding: PanelEncoding.Raw);

    private static bool EndsWithScreenOff(FakeUsbDevice device)
    {
        var t = device.Transfers;
        return t.Length >= 3 && t[^3].Data.AsSpan().SequenceEqual(BeadaPanelProtocol.StatusLink(StatusLinkType.SetBacklight, [0]))
            && t[^2].Data.Length == 1920 * 480 * 2 && t[^2].Data.All(b => b == 0) && t[^1].Endpoint == BeadaPanelProtocol.PanelOut && t[^1].Data.Length == 270;
    }

    [Fact]
    public async Task A_plugged_panel_is_saved_off_without_a_profile()
    {
        Plug(4, "0-1");
        var manager = Manager();

        await manager.RunPassAsync();

        var status = Assert.Single(await manager.ListAsync());
        Assert.Equal(("off", true, "8", Serial, "0-1", false, (string?)null),
            (status.State, status.Connected, status.Saved.Model, status.Saved.Serial, status.Saved.Port, status.Saved.Enabled, status.Saved.ProfileId));
        Assert.Contains("\"serial\":\"" + Serial + "\"", File.ReadAllText(StoreFile));
        Assert.Contains(_events, e => e.RenderMessage().Contains("BeadaPanel \"8\" found") && e.RenderMessage().Contains("saved, off"));
        Assert.Empty(_attached);
    }

    [Fact]
    public async Task Enabled_with_a_ready_profile_runs_and_turned_off_its_screen_goes_off()
    {
        var device = Plug(4, "0-1");
        var manager = Manager(Saved());

        await manager.RunPassAsync();
        var running = await Until(manager, s => s.State == "running");
        Assert.Equal("p-1", Assert.Single(_attached).ProfileId);
        Assert.Equal(1920, running.Info!.Width);

        await manager.UpdateAsync(running.Saved.Id, s => s with { Enabled = false });
        await Until(manager, s => s.State == "off");
        Assert.True(EndsWithScreenOff(device));
        Assert.Empty(_attached);
        Assert.Equal(0, device.OpenHandles);
        Assert.Contains("\"enabled\":false", File.ReadAllText(StoreFile));
    }

    [Fact]
    public async Task Unplugged_it_is_kept_and_replugged_at_another_port_it_is_matched_by_serial()
    {
        var device = Plug(4, "0-1");
        var manager = Manager(Saved());
        await manager.RunPassAsync();
        var id = (await Until(manager, s => s.State == "running")).Saved.Id;

        _backend.Unplug(device);
        await manager.RunPassAsync();
        var gone = await Until(manager, s => s.State == "notConnected");
        Assert.Equal((id, true, "p-1"), (gone.Saved.Id, gone.Saved.Enabled, gone.Saved.ProfileId));

        Plug(9, "0-2");
        await manager.RunPassAsync();
        var back = await Until(manager, s => s.State == "running");
        Assert.Equal((id, "0-2"), (back.Saved.Id, back.Saved.Port));
        Assert.Single(await manager.ListAsync());
        Assert.Contains("\"port\":\"0-2\"", File.ReadAllText(StoreFile));
    }

    [Fact]
    public async Task A_panel_without_a_serial_is_matched_by_its_port()
    {
        var device = Plug(4, "1-2.3", serial: "");
        device.UsbSerial = null;
        var manager = Manager(Saved(serial: null, port: "1-2.3"));

        await manager.RunPassAsync();

        var status = await Until(manager, s => s.State == "running");
        Assert.Equal("0f8e4a52-6c1b-4f38-9a57-2d1c3b4e5f60", status.Saved.Id);
        Assert.Single(await manager.ListAsync());
    }

    [Fact]
    public async Task A_busy_panel_is_tried_again_every_pass_and_logged_once()
    {
        var device = Plug(4, "0-1");
        device.ClaimResult = UsbStatus.Busy;
        var manager = Manager();

        await manager.RunPassAsync();
        await manager.RunPassAsync();
        Assert.Empty(await manager.ListAsync());
        Assert.Empty(device.Transfers);
        Assert.Single(_events, e => e.RenderMessage().Contains("couldn't be identified"));

        device.ClaimResult = UsbStatus.Ok;
        await manager.RunPassAsync();
        Assert.Equal("off", Assert.Single(await manager.ListAsync()).State);
    }

    [Fact]
    public async Task An_unknown_model_is_saved_off_by_its_code_at_its_reported_size()
    {
        // Model code 1: not in the table, so driven on the video path at the size it reports (issue 187).
        var device = Plug(4, "0-1", modelCode: 1);
        var manager = Manager();

        await manager.RunPassAsync();
        await manager.RunPassAsync();

        var status = Assert.Single(await manager.ListAsync());
        Assert.Equal(("off", true, "code-1", Serial, "0-1", false), (status.State, status.Connected, status.Saved.Model, status.Saved.Serial, status.Saved.Port, status.Saved.Enabled));
        Assert.Equal((1920, 480, false), (status.Info!.Width, status.Info.Height, status.Info.WriteThrough));
        Assert.Contains("\"model\":\"code-1\"", File.ReadAllText(StoreFile));
        Assert.Single(_events, e => e.RenderMessage().Contains("BeadaPanel \"code-1\" found") && e.RenderMessage().Contains("saved, off"));
        Assert.Equal(2, device.Transfers.Length); // one query and its reply: off, so nothing is started
    }

    [Fact]
    public async Task Two_panels_at_once_are_two_saved_panels()
    {
        Plug(4, "0-1");
        Plug(5, "0-2", serial: "A1B2C3");
        var manager = Manager();

        await manager.RunPassAsync();

        Assert.Equal([Serial, "A1B2C3"], (await manager.ListAsync()).Select(s => s.Saved.Serial));
    }

    [Fact]
    public async Task A_failed_start_keeps_its_reason_and_is_tried_again_on_the_next_pass()
    {
        var device = Plug(4, "0-1");
        device.FailWrite(5, UsbStatus.Io); // writes: identify's query, the start's query, reset, backlight, then the stream's start
        var manager = Manager(Saved());

        await manager.RunPassAsync();
        var failed = await Until(manager, s => s.State == "failed");
        Assert.Contains("Io", failed.Reason);
        Assert.True(EndsWithScreenOff(device));

        await manager.RunPassAsync();
        var running = await Until(manager, s => s.State == "running");
        Assert.Null(running.Reason);
    }

    [Fact]
    public async Task A_deleted_profile_turns_the_screen_off_keeps_the_profile_and_waits_for_it()
    {
        var device = Plug(4, "0-1");
        var manager = Manager(Saved());
        await manager.RunPassAsync();
        await Until(manager, s => s.State == "running");
        var sink = Assert.Single(_attached);

        // The render service closes the sink (the profile was deleted), and it is no longer listed.
        lock (_ready)
            _ready.Remove("p-1");
        sink.OnClosed(FrameSinkClosedReason.ProfileDeleted);
        var off = await Until(manager, s => s.State == "off");
        Assert.Equal("p-1", off.Saved.ProfileId);
        Assert.True(EndsWithScreenOff(device));

        // It comes back with the profile.
        lock (_ready)
            _ready.Add("p-1");
        manager.ProfilesChanged();
        await Until(manager, s => s.State == "running");
    }

    [Fact]
    public async Task Brightness_changes_between_frames_without_a_restart()
    {
        var device = Plug(4, "0-1");
        var manager = Manager(Saved());
        await manager.RunPassAsync();
        var id = (await Until(manager, s => s.State == "running")).Saved.Id;
        var opens = device.Calls.Count(c => c == "open");

        await manager.UpdateAsync(id, s => s with { Brightness = 40 });

        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!device.Transfers.Any(t => t.Data.AsSpan().SequenceEqual(BeadaPanelProtocol.StatusLink(StatusLinkType.SetBacklight, [40]))))
        {
            Assert.True(DateTime.UtcNow < deadline, "the brightness was never sent");
            await Task.Delay(10, TestContext.Current.CancellationToken);
        }
        Assert.Equal(opens, device.Calls.Count(c => c == "open"));
        Assert.Equal("running", (await manager.ListAsync())[0].State);
    }

    [Fact]
    public void A_store_the_engine_cant_hold_runs_no_manager()
    {
        File.WriteAllText(StoreFile, "not json");
        var store = PanelStore.Read(StoreFile, _logger);
        var host = new PanelHost(_ => true, _ => true, _ => { }, _ => { }, _ => { }, () => 15);
        Assert.Throws<ArgumentException>(() => new PanelManager(_backend, store, host, _backend.Clock, _logger));
    }

    [Fact]
    public async Task Two_panels_with_one_serial_keep_their_own_settings_when_listed_in_the_other_order()
    {
        const string Second = "1a2b3c4d-5e6f-4a5b-8c7d-9e0f1a2b3c4d";
        // Listed in the other order this time: the panel at 0-2 first.
        Plug(5, "0-2", serial: "S");
        Plug(4, "0-1", serial: "S");
        var manager = Manager(Saved(serial: "S", port: "0-1", enabled: false), Saved(serial: "S", port: "0-2", enabled: false, profile: "p-2") with { Id = Second });

        await manager.RunPassAsync();

        var list = await manager.ListAsync();
        Assert.Equal(2, list.Count);
        Assert.Equal(("0-1", "p-1", true), (list[0].Saved.Port, list[0].Saved.ProfileId, list[0].Connected));
        Assert.Equal((Second, "0-2", "p-2", true), (list[1].Saved.Id, list[1].Saved.Port, list[1].Saved.ProfileId, list[1].Connected));
    }

    private static SavedPanel NeverSeenPanel(string id, string? serial = null) =>
        new(id, SavedPanel.BeadaPanelFamily, "8", serial, null);

    /// <summary>Saves and forgets panels that had a serial and a port each until the memory holds exactly <see cref="PanelManager.MaxForgotten"/> identities.</summary>
    private static async Task ForgetUpToTheCap(PanelManager manager)
    {
        for (var i = 0; i < PanelManager.MaxForgotten / 2; i++)
        {
            var id = Guid.NewGuid().ToString();
            Assert.NotNull(await manager.AddAsync(new SavedPanel(id, SavedPanel.BeadaPanelFamily, "8", $"CAP{i}", $"9-{i}")));
            Assert.True(await manager.ForgetAsync(id));
        }
    }

    [Fact]
    public async Task A_forgotten_panel_whose_serial_could_be_read_is_not_adopted_when_a_later_pass_cant_read_it()
    {
        const string never = "00000000-0000-4000-8000-0000000000a1";
        var device = Plug(4, "0-1", serial: ""); // the info payload has none: its serial is the USB descriptor's
        device.UsbSerial = "ABC123";
        var manager = Manager();
        await manager.RunPassAsync();
        var forgotten = Assert.Single(await manager.ListAsync()).Saved;
        Assert.Equal("ABC123", forgotten.Serial);

        Assert.NotNull(await manager.AddAsync(NeverSeenPanel(never)));
        Assert.True(await manager.ForgetAsync(forgotten.Id));

        device.UsbSerial = null; // the descriptor transfer fails this time
        await manager.RunPassAsync();

        var list = await manager.ListAsync();
        Assert.Equal(2, list.Count);
        Assert.Equal((never, "notConnected"), (list[0].Saved.Id, list[0].State));
        Assert.True(list[1].Connected);
        Assert.NotEqual(never, list[1].Saved.Id);
        Assert.Contains(_events, e => e.RenderMessage().Contains("forgotten this run"));
    }

    [Fact]
    public async Task A_forgotten_panel_whose_serial_could_not_be_read_is_not_adopted_when_a_later_pass_reads_it()
    {
        const string never = "00000000-0000-4000-8000-0000000000a1";
        var device = Plug(4, "0-1", serial: "");
        device.UsbSerial = null;
        var manager = Manager();
        await manager.RunPassAsync();
        var forgotten = Assert.Single(await manager.ListAsync()).Saved;
        Assert.Null(forgotten.Serial);

        Assert.NotNull(await manager.AddAsync(NeverSeenPanel(never)));
        Assert.True(await manager.ForgetAsync(forgotten.Id));

        device.UsbSerial = "ABC123"; // readable now, at the port it had
        await manager.RunPassAsync();

        var list = await manager.ListAsync();
        Assert.Equal(2, list.Count);
        Assert.Equal((never, "notConnected"), (list[0].Saved.Id, list[0].State));
        Assert.True(list[1].Connected);
        Assert.NotEqual(never, list[1].Saved.Id);
    }

    [Fact]
    public async Task A_forgotten_panel_with_a_serial_is_not_adopted_at_another_port_either()
    {
        const string never = "00000000-0000-4000-8000-0000000000a1";
        var device = Plug(4, "0-1", serial: "");
        device.UsbSerial = "ABC123";
        var manager = Manager();
        await manager.RunPassAsync();
        var forgotten = Assert.Single(await manager.ListAsync()).Saved;

        Assert.NotNull(await manager.AddAsync(NeverSeenPanel(never)));
        Assert.True(await manager.ForgetAsync(forgotten.Id));

        _backend.Unplug(device);
        await manager.RunPassAsync();
        Plug(9, "0-2", serial: "", modelCode: 21).UsbSerial = "ABC123";
        await manager.RunPassAsync();

        var list = await manager.ListAsync();
        Assert.Equal(2, list.Count);
        Assert.Equal((never, "notConnected"), (list[0].Saved.Id, list[0].State));
        Assert.True(list[1].Connected);
    }

    [Fact]
    public async Task With_the_forgotten_identities_at_their_cap_adoption_stops_for_the_run_logged_once_and_nothing_is_forgotten()
    {
        const string never = "00000000-0000-4000-8000-0000000000a1";
        var manager = Manager();
        await ForgetUpToTheCap(manager);
        Assert.DoesNotContain(_events, e => e.RenderMessage().Contains("Adoption is off"));

        // The first identity that can't be remembered stops adoption, for this and every later one.
        for (var i = 0; i < 3; i++)
        {
            var id = Guid.NewGuid().ToString();
            Assert.NotNull(await manager.AddAsync(NeverSeenPanel(id, serial: $"OVER{i}")));
            Assert.True(await manager.ForgetAsync(id));
        }
        Assert.Single(_events, e => e.RenderMessage().Contains("Adoption is off"));

        // A panel nobody forgot isn't taken by the saved panel that could have taken it: it is new.
        Assert.NotNull(await manager.AddAsync(NeverSeenPanel(never)));
        Plug(4, "0-1", serial: "FRESH1");
        await manager.RunPassAsync();
        var list = await manager.ListAsync();
        Assert.Equal(2, list.Count);
        Assert.Equal((never, "notConnected"), (list[0].Saved.Id, list[0].State));
        Assert.True(list[1].Connected);
        Assert.Equal("FRESH1", list[1].Saved.Serial);
        Assert.Single(_events, e => e.RenderMessage().Contains("Adoption is off"));
    }

    [Fact]
    public async Task At_exactly_the_cap_an_unambiguous_panel_is_still_adopted()
    {
        const string never = "00000000-0000-4000-8000-0000000000a1";
        var manager = Manager();
        await ForgetUpToTheCap(manager);

        Assert.NotNull(await manager.AddAsync(NeverSeenPanel(never)));
        Plug(4, "0-1", serial: "FRESH1");
        await manager.RunPassAsync();

        var only = Assert.Single(await manager.ListAsync());
        Assert.Equal((never, true, "FRESH1"), (only.Saved.Id, only.Connected, only.Saved.Serial));
    }

    [Fact]
    public async Task A_serial_two_saved_panels_share_at_ports_neither_had_is_listed_as_new()
    {
        const string Second = "1a2b3c4d-5e6f-4a5b-8c7d-9e0f1a2b3c4d";
        Plug(4, "0-3", serial: "S");
        var manager = Manager(Saved(serial: "S", port: "0-1", enabled: false), Saved(serial: "S", port: "0-2", enabled: false, profile: "p-2") with { Id = Second });

        await manager.RunPassAsync();

        var list = await manager.ListAsync();
        Assert.Equal(3, list.Count);
        Assert.Equal(("0-1", false), (list[0].Saved.Port, list[0].Connected));
        Assert.Equal(("0-2", false), (list[1].Saved.Port, list[1].Connected));
        Assert.Equal(("0-3", true, (string?)null), (list[2].Saved.Port, list[2].Connected, list[2].Saved.ProfileId));
        Assert.Single(_events, e => e.RenderMessage().Contains("more than one saved panel"));
    }

    [Fact]
    public async Task A_third_panel_with_a_shared_serial_is_new_after_another_matched_not_the_one_left()
    {
        const string Second = "1a2b3c4d-5e6f-4a5b-8c7d-9e0f1a2b3c4d";
        // A (0-1, on, p-1) and B (0-2) share serial S. B is listed first and matched; then a third S panel at 0-3, a
        // port neither had: it mustn't take A's settings because A is the only S panel left unmatched.
        Plug(5, "0-2", serial: "S");
        Plug(6, "0-3", serial: "S");
        var manager = Manager(Saved(serial: "S", port: "0-1", enabled: true), Saved(serial: "S", port: "0-2", enabled: false, profile: "p-2") with { Id = Second });

        await manager.RunPassAsync();

        var list = await manager.ListAsync();
        Assert.Equal(3, list.Count);
        Assert.Equal(("0-1", true, "p-1", false), (list[0].Saved.Port, list[0].Saved.Enabled, list[0].Saved.ProfileId, list[0].Connected));
        Assert.Equal((Second, "0-2", true), (list[1].Saved.Id, list[1].Saved.Port, list[1].Connected));
        Assert.Equal(("0-3", true, false, (string?)null), (list[2].Saved.Port, list[2].Connected, list[2].Saved.Enabled, list[2].Saved.ProfileId));
        Assert.Single(_events, e => e.RenderMessage().Contains("more than one saved panel"));
    }

    [Fact]
    public async Task A_profile_deleted_and_made_again_while_the_screen_goes_off_runs_again()
    {
        var device = Plug(4, "0-1");
        var manager = Manager(Saved());
        await manager.RunPassAsync();
        await Until(manager, s => s.State == "running");
        var sink = Assert.Single(_attached);

        // The screen-off's first write is held until the profile is back.
        using var held = new ManualResetEventSlim(false);
        using var holding = new ManualResetEventSlim(false);
        device.OnWrite = write =>
        {
            if (write.Data.AsSpan().SequenceEqual(BeadaPanelProtocol.StatusLink(StatusLinkType.SetBacklight, [0])))
            {
                holding.Set();
                held.Wait(TimeSpan.FromSeconds(10));
            }
            return null;
        };
        lock (_ready)
            _ready.Remove("p-1");
        sink.OnClosed(FrameSinkClosedReason.ProfileDeleted);
        manager.ProfilesChanged();
        Assert.True(holding.Wait(TimeSpan.FromSeconds(10)), "the screen-off never started");

        lock (_ready)
            _ready.Add("p-1");
        manager.ProfilesChanged();
        await manager.RunPassAsync();
        held.Set();

        await Until(manager, s => s.State == "off");
        await manager.RunPassAsync();
        await Until(manager, s => s.State == "running");
    }

    [Fact]
    public async Task Changing_the_profile_moves_the_panel_without_turning_its_screen_off()
    {
        var device = Plug(4, "0-1");
        var manager = Manager(Saved());
        await manager.RunPassAsync();
        var id = (await Until(manager, s => s.State == "running")).Saved.Id;
        var opens = device.Calls.Count(c => c == "open");

        await manager.UpdateAsync(id, s => s with { ProfileId = "p-2" });

        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (true)
        {
            lock (_attached)
                if (_attached is [{ ProfileId: "p-2" }])
                    break;
            Assert.True(DateTime.UtcNow < deadline, "the panel never showed p-2");
            await Task.Delay(10, TestContext.Current.CancellationToken);
        }
        Assert.Equal("running", (await manager.ListAsync())[0].State);
        Assert.Equal(opens, device.Calls.Count(c => c == "open"));
        Assert.DoesNotContain(device.Transfers, t => t.Data.AsSpan().SequenceEqual(BeadaPanelProtocol.StatusLink(StatusLinkType.SetBacklight, [0])));
    }

    [Fact]
    public async Task Stop_reaches_running_panels_at_once_while_a_pass_waits_on_panels_that_dont_answer()
    {
        var running = Plug(4, "0-1");
        var manager = Manager(Saved());
        await manager.RunPassAsync();
        await Until(manager, s => s.State == "running");

        // Three panels whose info query takes its whole 1000 ms timeout (real time), each.
        using var querying = new ManualResetEventSlim(false);
        for (byte address = 5; address <= 7; address++)
        {
            var slow = Plug(address, $"0-{address}", serial: $"SLOW{address}");
            slow.OnWrite = write =>
            {
                querying.Set();
                Thread.Sleep(write.TimeoutMs);
                return UsbStatus.Timeout;
            };
        }
        var screenOffAt = TimeSpan.MinValue;
        var clock = System.Diagnostics.Stopwatch.StartNew();
        running.OnWrite = write =>
        {
            if (screenOffAt == TimeSpan.MinValue && write.Data.AsSpan().SequenceEqual(BeadaPanelProtocol.StatusLink(StatusLinkType.SetBacklight, [0])))
                screenOffAt = clock.Elapsed;
            return null;
        };
        var pass = manager.RunPassAsync();
        Assert.True(querying.Wait(TimeSpan.FromSeconds(10)), "the slow query never started");

        var stopStarted = clock.Elapsed;
        var ended = await manager.StopAsync(TimeSpan.FromSeconds(3));
        var stopTook = clock.Elapsed - stopStarted;

        Assert.True(ended);
        Assert.True(EndsWithScreenOff(running));
        Assert.True(screenOffAt - stopStarted < TimeSpan.FromMilliseconds(500), $"the screen-off started {(screenOffAt - stopStarted).TotalMilliseconds} ms after the stop");
        Assert.True(stopTook < TimeSpan.FromSeconds(3), $"the stop took {stopTook.TotalMilliseconds} ms");
        await pass.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task Stop_turns_every_panel_off_within_its_bound()
    {
        var one = Plug(4, "0-1");
        var two = Plug(5, "0-2", serial: "A1B2C3");
        var manager = Manager(Saved(), Saved(serial: "A1B2C3", port: "0-2") with { Id = "1a2b3c4d-5e6f-4a5b-8c7d-9e0f1a2b3c4d", ProfileId = "p-2" });
        await manager.RunPassAsync();
        await Until(manager, s => s.State == "running", 0);
        await Until(manager, s => s.State == "running", 1);

        Assert.True(await manager.StopAsync(TimeSpan.FromSeconds(3)));

        Assert.True(EndsWithScreenOff(one));
        Assert.True(EndsWithScreenOff(two));
        Assert.Equal(0, one.OpenHandles + two.OpenHandles);
    }

    // ---- a panel brought over from 1.x: its rotation turned back a quarter at its first plug-in -------------------

    private const string FromV1Id = "5d6e7f80-1a2b-4c3d-8e9f-0a1b2c3d4e5f";

    /// <summary>A BeadaPanel at 0-1 replying with <paramref name="panelLink"/>, <paramref name="platform"/>, the model code and the reported size.</summary>
    private FakeUsbDevice PlugReply(byte panelLink, byte platform, byte modelCode, ushort resX, ushort resY, string serial = "A1B2C3", byte address = 4) =>
        _backend.Add(new FakeUsbDevice(new UsbDeviceId(BeadaPanelProtocol.VendorId, BeadaPanelProtocol.ProductId, 0, address, "0-1"))
        {
            Reply = PanelReplies.Info(panelLink, platform, modelCode, resX, resY, serial),
            UsbSerial = serial.Length > 0 ? serial : null,
        });

    /// <summary>A panel a client saved from 1.x (<c>v1</c> set), enabled with a ready profile, never plugged in (no port).</summary>
    private static SavedPanel FromV1(string model, PanelRotation rotation, string? serial = "A1B2C3", string? port = null, bool v1 = true) =>
        new SavedPanel(FromV1Id, SavedPanel.BeadaPanelFamily, model, serial, port, true, "p-1", rotation, Encoding: PanelEncoding.Raw)
        {
            V1 = v1 ? new PanelV1Identity(@"USB\VID_4E58&PID_1001\A1B2C3", "Port_#0001.Hub_#0001") : null,
        };

    public static TheoryData<byte, byte, int, bool> TurnedImx6 => new()
    {
        // PanelLink 2 on platform 1 and PanelLink 1 on platform 2, each rotation, matched by serial and adopted.
        { 2, 1, 0, true }, { 2, 1, 90, false }, { 2, 1, 180, true }, { 2, 1, 270, false },
        { 1, 2, 0, false }, { 1, 2, 90, true }, { 1, 2, 180, false }, { 1, 2, 270, true },
    };

    [Theory]
    [MemberData(nameof(TurnedImx6))]
    public async Task A_1x_panel_turned_on_platforms_1_and_2_has_a_quarter_taken_off_its_rotation_with_its_port_in_one_write(byte panelLink, byte platform, int rotation, bool bySerial)
    {
        PlugReply(panelLink, platform, 3, 480, 320, serial: bySerial ? "A1B2C3" : "");
        var manager = Manager(FromV1("3", (PanelRotation)rotation, serial: bySerial ? "A1B2C3" : null));

        await manager.RunPassAsync();

        var expected = (PanelRotation)((rotation + 270) % 360);
        var running = await Until(manager, s => s.State == "running");
        Assert.Equal((FromV1Id, "0-1", expected), (running.Saved.Id, running.Saved.Port, running.Saved.Rotation));
        Assert.Equal(1, _writes);
        var written = Assert.Single(PanelStore.Read(StoreFile, _logger).Devices);
        Assert.Equal(("0-1", expected), (written.Port, written.Rotation));
        Assert.NotNull(written.V1);
        var line = Assert.Single(_events, e => e.RenderMessage().Contains("brought over from 1.x")).RenderMessage();
        Assert.Contains($"its rotation {rotation}° is now {(int)expected}°", line);
        Assert.Equal(expected, Assert.IsType<PanelSink>(Assert.Single(_attached)).Rotation);
    }

    public static TheoryData<string, byte, byte, byte, ushort, ushort, string?, bool> LeftAsItIs => new()
    {
        // Platform 4: 1.x streamed video there, at the reported size.
        { "platform 4", 2, 4, 3, 480, 320, null, true },
        // Platform 1, model 5 reporting its framebuffer's 800 × 480: not turned.
        { "not turned", 2, 1, 0, 800, 480, null, true },
        // Already plugged in under 2.0 (a beta panel): the port is set.
        { "plugged in", 2, 1, 3, 480, 320, "0-1", true },
        // A client's save without v1.
        { "no v1", 2, 1, 3, 480, 320, null, false },
    };

    [Theory]
    [MemberData(nameof(LeftAsItIs))]
    public async Task A_panel_not_turned_from_a_1x_save_on_platforms_1_and_2_keeps_its_rotation(string why, byte panelLink, byte platform, byte modelCode, ushort resX, ushort resY, string? port, bool v1)
    {
        PlugReply(panelLink, platform, modelCode, resX, resY);
        var manager = Manager(FromV1(modelCode == 0 ? "5" : "3", PanelRotation.Rotate90, port: port, v1: v1));

        await manager.RunPassAsync();

        var running = await Until(manager, s => s.State == "running");
        Assert.True(running.Saved.Rotation == PanelRotation.Rotate90, why);
        Assert.Equal(PanelRotation.Rotate90, Assert.Single(PanelStore.Read(StoreFile, _logger).Devices).Rotation);
        Assert.DoesNotContain(_events, e => e.RenderMessage().Contains("brought over from 1.x"));
    }

    [Fact]
    public async Task A_1x_panel_is_adjusted_once_not_again_when_plugged_in_again_or_after_a_restart()
    {
        var device = PlugReply(2, 1, 3, 480, 320);
        var manager = Manager(FromV1("3", PanelRotation.Rotate90));
        await manager.RunPassAsync();
        Assert.Equal(PanelRotation.None, (await Until(manager, s => s.State == "running")).Saved.Rotation);

        _backend.Unplug(device);
        await manager.RunPassAsync();
        await Until(manager, s => s.State == "notConnected");
        // Claimed again in the pass that finds it (whether its runner starts in that pass or the next doesn't matter here).
        PlugReply(2, 1, 3, 480, 320, address: 9);
        await manager.RunPassAsync();
        Assert.Equal(PanelRotation.None, (await Until(manager, s => s.Connected)).Saved.Rotation);

        await manager.DisposeAsync();
        _manager = null;
        var next = Manager();
        await next.RunPassAsync();
        Assert.Equal(PanelRotation.None, (await Until(next, s => s.Connected)).Saved.Rotation);
        Assert.Equal(PanelRotation.None, Assert.Single(PanelStore.Read(StoreFile, _logger).Devices).Rotation);
        Assert.Single(_events, e => e.RenderMessage().Contains("brought over from 1.x"));
    }
}
