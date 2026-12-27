using Xunit;
using InfoPanel.Core.Tests.Panels.Usb;
using InfoPanel.Panels;
using InfoPanel.Panels.BeadaPanel;
using InfoPanel.Panels.Usb;
using Serilog.Events;
using V = InfoPanel.Core.Tests.Panels.BeadaPanel.BeadaPanelVectors;

namespace InfoPanel.Core.Tests.Panels.BeadaPanel;

/// <summary>
/// A BeadaPanel session over the fake backend and its clock: the full transcript of a start, frames and a stop, as
/// InfoPanel 1.4's <c>InfoPanel/Services/BeadaPanelDeviceTask.cs</c> writes it: wait 300 ms (line 89); open, set
/// configuration 1, claim interface 0 (108-112); GetPanelInfo on 0x02 and 100 bytes read on 0x82 (114-127); PanelLinkReset
/// on 0x02 (174); wait 1000 ms (176); SetBacklight on 0x02 (178-182); the stream's start on 0x01 (152-156, 185);
/// frames on 0x01 (258); brightness re-sent between frames when it changed (245-250); on stop SetBacklight raw 0, a black
/// frame and the stream's end (291-301).
/// </summary>
public class BeadaPanelSessionTests
{
    private static readonly UsbDeviceId PanelId = new(0x4E58, 0x1001, 1, 4, "1-2");

    private static (FakeUsbBackend Backend, FakeUsbDevice Device) Panel(byte[] reply, int configuration = 1)
    {
        var backend = new FakeUsbBackend();
        var device = backend.Add(new FakeUsbDevice(PanelId) { Reply = reply, Configuration = configuration, UsbSerial = "934072005c" });
        return (backend, device);
    }

    private static BeadaPanelSession Started(FakeUsbBackend backend, int brightness = 100)
    {
        var start = BeadaPanelSession.Start(backend, PanelId, brightness, backend.Clock, CancellationToken.None);
        Assert.Equal(UsbStatus.Ok, start.Status);
        return start.Session!;
    }

    private static byte[] Frame(int length, byte fill)
    {
        var frame = new byte[length];
        Array.Fill(frame, fill);
        frame[0] = 0x01; // not uniform, so a frame can't pass for another
        return frame;
    }

    public static TheoryData<byte, byte, byte, ushort, ushort, byte[], byte[], byte, int> Modes => new()
    {
        // PanelLink 2, write-through (platform 1): model 5 (code 0) at its 800 × 480, not the reported 1024 × 600.
        { 2, 1, 0, 1024, 600, V.StartMediaStream800x480, V.EndMediaStream, 50, 800 * 480 * 2 },
        // PanelLink 1, write-through (platform 2): LegacyCommand1 and 2, brightness 50 → 62.
        { 1, 2, 0, 1024, 600, V.LegacyCommand1_800x480, V.LegacyCommand2, 62, 800 * 480 * 2 },
        // PanelLink 2, platform 0, a model the table doesn't list (code 27): the reported 480 × 320, RGB16.
        { 2, 0, 27, 480, 320, V.StartMediaStream480x320, V.EndMediaStream, 50, 480 * 320 * 2 },
        // PanelLink 1, platform 0, unlisted.
        { 1, 0, 27, 480, 320, V.LegacyCommand1_480x320, V.LegacyCommand2, 62, 480 * 320 * 2 },
    };

    [Theory]
    [MemberData(nameof(Modes))]
    public void A_start_two_frames_and_a_stop_are_byte_exact(byte panelLink, byte platform, byte modelCode, ushort resX, ushort resY,
        byte[] start, byte[] end, byte backlight50, int frameLength)
    {
        var reply = V.InfoReply(panelLink, platform, modelCode, resX, resY);
        var (backend, device) = Panel(reply);

        var session = Started(backend, brightness: 50);
        Assert.Equal(frameLength, session.FrameLength);
        var one = Frame(frameLength, 0x11);
        var two = Frame(frameLength, 0x22);
        Assert.Equal(UsbStatus.Ok, session.WriteFrame(one));
        Assert.Equal(UsbStatus.Ok, session.WriteFrame(two));
        session.Stop();
        session.Dispose();

        FakeTransfer[] expected =
        [
            new(300, 0x02, V.GetPanelInfo),
            new(300, 0x82, reply),
            new(300, 0x02, V.PanelLinkReset),
            new(1300, 0x02, V.SetBacklight(backlight50)),
            new(1300, 0x01, start),
            new(1300, 0x01, one),
            new(1300, 0x01, two),
            new(1300, 0x02, V.SetBacklight(0)),
            new(1300, 0x01, new byte[frameLength]),
            new(1300, 0x01, end),
        ];
        AssertTranscript(expected, device.Transfers);
        Assert.Equal(["open", "getConfiguration", "claim 0", "release 0", "close"], device.Calls);
        Assert.Equal(0, device.OpenHandles);
    }

    [Fact]
    public void The_waits_come_from_the_clock_and_writes_take_their_time()
    {
        var (backend, device) = Panel(V.InfoReply(2, 1, 0, 800, 480));
        device.WriteDelay = TimeSpan.FromMilliseconds(7);
        var session = Started(backend);
        session.WriteFrame(Frame(session.FrameLength, 0x33));
        session.Stop();

        // 300 ms before the info; 7 ms per write; 1000 ms after the reset.
        long[] at = [.. device.Transfers.Select(t => t.AtMs)];
        Assert.Equal([300, 307, 307, 1314, 1321, 1328, 1335, 1342, 1349], at);
    }

    [Fact]
    public void Brightness_is_sent_between_frames_only_when_it_changed()
    {
        var (backend, device) = Panel(V.InfoReply(2, 1, 0, 800, 480));
        var session = Started(backend, brightness: 100);
        var frame = Frame(session.FrameLength, 0x44);

        session.WriteFrame(frame);
        Assert.Equal(UsbStatus.Ok, session.SetBrightness(100)); // unchanged: nothing sent
        Assert.Equal(UsbStatus.Ok, session.SetBrightness(40));
        Assert.Equal(UsbStatus.Ok, session.SetBrightness(40));
        session.WriteFrame(frame);
        session.Stop();

        var afterStart = device.Transfers.Skip(5).ToArray();
        AssertTranscript(
        [
            new(1300, 0x01, frame),
            new(1300, 0x02, V.SetBacklight(40)),
            new(1300, 0x01, frame),
            new(1300, 0x02, V.SetBacklight(0)),
            new(1300, 0x01, new byte[session.FrameLength]),
            new(1300, 0x01, V.EndMediaStream),
        ], afterStart);
    }

    [Fact]
    public void Panel_link_1_maps_brightness_between_frames_too()
    {
        var (backend, device) = Panel(V.InfoReply(1, 1, 0, 800, 480));
        var session = Started(backend, brightness: 100);
        session.SetBrightness(0);
        session.Stop();
        // 0 → 25 for PanelLink 1 while running; the stop's backlight is raw 0 on every version (line 295).
        Assert.Equal(V.SetBacklight(100), device.Transfers[3].Data);
        Assert.Equal(V.SetBacklight(25), device.Transfers[5].Data);
        Assert.Equal(V.SetBacklight(0), device.Transfers[6].Data);
    }

    [Fact]
    public void A_failed_frame_write_reports_it_and_the_stop_still_turns_the_screen_off()
    {
        var (backend, device) = Panel(V.InfoReply(2, 1, 0, 800, 480));
        device.FailWrite(5, UsbStatus.Io); // writes: info, reset, backlight, start, then the first frame
        var session = Started(backend);
        var frame = Frame(session.FrameLength, 0x55);

        Assert.Equal(UsbStatus.Io, session.WriteFrame(frame));
        session.Stop();
        session.Dispose();

        AssertTranscript(
        [
            new(1300, 0x01, frame),
            new(1300, 0x02, V.SetBacklight(0)),
            new(1300, 0x01, new byte[session.FrameLength]),
            new(1300, 0x01, V.EndMediaStream),
        ], device.Transfers.Skip(5).ToArray());
        Assert.Equal(0, device.OpenHandles);
    }

    [Fact]
    public void An_unplug_mid_stream_skips_the_rest_of_the_stop()
    {
        var (backend, device) = Panel(V.InfoReply(2, 1, 0, 800, 480));
        device.UnplugAtWrite = 6; // the second frame
        var session = Started(backend);
        var frame = Frame(session.FrameLength, 0x66);

        Assert.Equal(UsbStatus.Ok, session.WriteFrame(frame));
        Assert.Equal(UsbStatus.NoDevice, session.WriteFrame(frame));
        session.Stop();
        session.Dispose();

        // The backlight write fails (gone), so the black frame and the end aren't tried.
        Assert.Equal(7, device.Transfers.Length);
        Assert.Equal(0, device.OpenHandles);
    }

    [Fact]
    public void Stop_runs_once()
    {
        var (backend, device) = Panel(V.InfoReply(2, 1, 0, 800, 480));
        var session = Started(backend);
        session.Stop();
        session.Stop();
        session.Dispose();
        Assert.Equal(8, device.Transfers.Length);
    }

    [Fact]
    public void No_zero_length_packet_is_ever_written()
    {
        var (backend, device) = Panel(V.InfoReply(2, 1, 0, 800, 480));
        var session = Started(backend);
        session.WriteFrame(Frame(session.FrameLength, 0x77));
        // A frame of any other length is refused before anything is written.
        var before = device.Transfers.Length;
        Assert.Throws<ArgumentException>(() => session.WriteFrame([]));
        Assert.Throws<ArgumentException>(() => session.WriteFrame(new byte[session.FrameLength - 2]));
        Assert.Equal(before, device.Transfers.Length);
        session.Stop();
        Assert.All(device.Transfers.Where(t => !t.In), t => Assert.NotEmpty(t.Data));
    }

    [Fact]
    public void Configuration_1_is_set_only_when_the_device_has_none()
    {
        var (backend, device) = Panel(V.InfoReply(2, 1, 0, 800, 480), configuration: 0);
        var session = Started(backend);
        session.Dispose();
        Assert.Equal(["open", "getConfiguration", "setConfiguration 1", "claim 0", "release 0", "close"], device.Calls);
    }

    [Theory]
    [InlineData(UsbStatus.Busy)]
    [InlineData(UsbStatus.Access)]
    public void A_failed_claim_is_reported_and_nothing_is_written(UsbStatus claim)
    {
        var (backend, device) = Panel(V.InfoReply(2, 1, 0, 800, 480));
        device.ClaimResult = claim;

        var start = BeadaPanelSession.Start(backend, PanelId, 100, backend.Clock, CancellationToken.None);

        Assert.Equal(claim, start.Status);
        Assert.Null(start.Session);
        Assert.Empty(device.Transfers);
        Assert.Equal(["open", "getConfiguration", "claim 0", "close"], device.Calls);
        Assert.Equal(0, device.OpenHandles);
    }

    [Theory]
    [InlineData(UsbStatus.Busy)]
    [InlineData(UsbStatus.Access)]
    public void A_device_that_wont_open_is_reported_and_nothing_is_written(UsbStatus open)
    {
        var (backend, device) = Panel(V.InfoReply(2, 1, 0, 800, 480));
        device.OpenResult = open;
        var start = BeadaPanelSession.Start(backend, PanelId, 100, backend.Clock, CancellationToken.None);
        Assert.Equal(open, start.Status);
        Assert.Empty(device.Transfers);
    }

    [Theory]
    [InlineData(0, (byte)'X')] // no STATUS-LINK header
    [InlineData(12, 2)] // not a GetPanelInfo reply
    public void A_panel_whose_reply_doesnt_parse_isnt_started(int at, byte value)
    {
        var reply = V.InfoReply(2, 1, 0, 800, 480);
        reply[at] = value;
        var (backend, device) = Panel(reply);
        var start = BeadaPanelSession.Start(backend, PanelId, 100, backend.Clock, CancellationToken.None);
        Assert.Equal(UsbStatus.NotSupported, start.Status);
        Assert.Null(start.Session);
        Assert.Equal(2, device.Transfers.Length); // the query and its reply, nothing after
        Assert.Equal(0, device.OpenHandles);
    }

    [Fact]
    public void An_unlisted_model_starts_on_the_video_path()
    {
        var reply = V.InfoReply(2, 1, 1, 480, 320); // model code 1: no table entry, so the reported size on video
        var (backend, device) = Panel(reply);
        var session = Started(backend);
        Assert.Equal((480, 320), (session.Width, session.Height));
        var frame = Frame(session.FrameLength, 0x12);
        Assert.Equal(UsbStatus.Ok, session.WriteFrame(frame));
        session.Stop();
        Assert.Equal(V.StartMediaStream480x320, device.Transfers[4].Data);
        Assert.Equal(frame, device.Transfers[5].Data);
        Assert.Equal(0, device.OpenHandles);
    }

    [Fact]
    public void A_panel_that_doesnt_answer_times_out()
    {
        var backend = new FakeUsbBackend();
        var device = backend.Add(new FakeUsbDevice(PanelId)); // no reply
        var start = BeadaPanelSession.Start(backend, PanelId, 100, backend.Clock, CancellationToken.None);
        Assert.Equal(UsbStatus.Timeout, start.Status);
        Assert.Equal(0, device.OpenHandles);
    }

    [Fact]
    public void A_gone_panel_is_no_device()
    {
        var backend = new FakeUsbBackend();
        var start = BeadaPanelSession.Start(backend, PanelId, 100, backend.Clock, CancellationToken.None);
        Assert.Equal(UsbStatus.NoDevice, start.Status);
    }

    [Fact]
    public void Identify_queries_the_info_and_the_descriptors_serial_then_lets_go()
    {
        var reply = V.InfoReply(2, 1, 24, 1920, 480, serial: "934072005C");
        var (backend, device) = Panel(reply);

        var identity = BeadaPanelSession.Identify(backend, PanelId);

        Assert.Equal(UsbStatus.Ok, identity.Status);
        Assert.Equal("Y", identity.Info!.Model.Id);
        Assert.Equal("934072005c", identity.UsbSerial);
        AssertTranscript([new(0, 0x02, V.GetPanelInfo), new(0, 0x82, reply)], device.Transfers);
        Assert.Equal(["open", "getConfiguration", "claim 0", "readSerial", "release 0", "close"], device.Calls);
        Assert.Equal(0, device.OpenHandles);
    }

    [Fact]
    public void Identify_reports_an_unknown_model_with_its_code()
    {
        var (backend, _) = Panel(V.InfoReply(2, 1, 1, 800, 480));
        var identity = BeadaPanelSession.Identify(backend, PanelId);
        Assert.Equal(UsbStatus.Ok, identity.Status);
        Assert.Equal(BeadaPanelInfoError.None, identity.Error);
        Assert.Equal(1, identity.ModelCode);
        Assert.Equal("code-1", identity.Info!.Model.Id);
        Assert.Equal((800, 480), (identity.Info.Width, identity.Info.Height));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(5)]
    [InlineData(27)]
    [InlineData(255)]
    public void The_driver_probes_an_unlisted_model_as_its_own_at_its_reported_size(byte modelCode)
    {
        var (backend, _) = Panel(V.InfoReply(2, 4, modelCode, 480, 320, serial: "934072005C"));
        var driver = new BeadaPanelDriver(backend, backend.Clock);

        var probe = driver.Probe(new InfoPanel.Panels.Sdk.PanelCandidate(PanelId.VendorId, PanelId.ProductId, PanelId.Bus, PanelId.Address, PanelId.PortPath), CancellationToken.None);

        Assert.True(probe.Mine);
        Assert.Equal(InfoPanel.Panels.Sdk.PanelDeviceStatus.Ok, probe.Status);
        Assert.Equal(new InfoPanel.Panels.Sdk.PanelIdentity($"code-{modelCode}", 480, 320, "934072005C", "258"), probe.Identity);
    }

    [Theory]
    [InlineData(UsbStatus.Busy)]
    [InlineData(UsbStatus.Access)]
    public void Identify_on_a_held_panel_writes_nothing(UsbStatus claim)
    {
        var (backend, device) = Panel(V.InfoReply(2, 1, 0, 800, 480));
        device.ClaimResult = claim;
        var identity = BeadaPanelSession.Identify(backend, PanelId);
        Assert.Equal(claim, identity.Status);
        Assert.Empty(device.Transfers);
        Assert.Equal(0, device.OpenHandles);
    }

    [Fact]
    public void A_cancelled_start_opens_nothing()
    {
        var (backend, device) = Panel(V.InfoReply(2, 1, 0, 800, 480));
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        Assert.ThrowsAny<OperationCanceledException>(() => BeadaPanelSession.Start(backend, PanelId, 100, backend.Clock, cancelled.Token));
        Assert.Empty(device.Calls);
    }

    // A short or sizeless info reply, a start that fails after the reset, and the stop's every-command rule within its
    // bound.

    [Fact]
    public void A_short_info_reply_isnt_taken_and_nothing_more_is_written()
    {
        var (backend, device) = Panel(V.InfoReply(2, 0, 3, 480, 320)[..13]);

        var start = BeadaPanelSession.Start(backend, PanelId, 100, backend.Clock, CancellationToken.None);
        Assert.Equal(UsbStatus.NotSupported, start.Status);
        Assert.Null(start.Session);
        Assert.Equal(2, device.Transfers.Length); // the query and its reply, nothing after
        Assert.Equal(0, device.OpenHandles);

        var identity = BeadaPanelSession.Identify(backend, PanelId);
        Assert.Equal(UsbStatus.NotSupported, identity.Status);
        Assert.Equal(BeadaPanelInfoError.Short, identity.Error);
    }

    [Theory]
    [InlineData(3)] // listed (model 3, 320 × 480): a reported 0 is refused before any framebuffer stands in for it
    [InlineData(27)] // unlisted: the reported size, 0 wide
    public void A_reply_with_no_size_isnt_taken(byte modelCode)
    {
        var (backend, device) = Panel(V.InfoReply(2, 0, modelCode, 0, 320)); // platform 0, 0 wide
        var start = BeadaPanelSession.Start(backend, PanelId, 100, backend.Clock, CancellationToken.None);
        Assert.Equal(UsbStatus.NotSupported, start.Status);
        Assert.Equal(2, device.Transfers.Length);
        Assert.Equal(BeadaPanelInfoError.NoSize, BeadaPanelSession.Identify(backend, PanelId).Error);
    }

    [Fact]
    public void A_start_that_fails_after_the_reset_turns_the_screen_off_before_letting_go()
    {
        var (backend, device) = Panel(V.InfoReply(2, 1, 0, 800, 480));
        device.FailWrite(4, UsbStatus.Timeout); // writes: info, reset, backlight, then the stream's start

        var start = BeadaPanelSession.Start(backend, PanelId, 50, backend.Clock, CancellationToken.None);

        Assert.Equal(UsbStatus.Timeout, start.Status);
        Assert.Null(start.Session);
        AssertTranscript(
        [
            new(1300, 0x01, V.StartMediaStream800x480),
            new(1300, 0x02, V.SetBacklight(0)),
            new(1300, 0x01, new byte[800 * 480 * 2]),
            new(1300, 0x01, V.EndMediaStream),
        ], device.Transfers.Skip(4).ToArray());
        Assert.Equal(0, device.OpenHandles);
    }

    [Fact]
    public void A_backlight_timeout_on_stop_still_sends_the_black_frame_and_the_end()
    {
        var (backend, device) = Panel(V.InfoReply(2, 1, 0, 800, 480));
        device.FailWrite(5, UsbStatus.Timeout); // writes: info, reset, backlight, start, then the stop's backlight
        var session = Started(backend);

        session.Stop();

        AssertTranscript(
        [
            new(1300, 0x02, V.SetBacklight(0)),
            new(1300, 0x01, new byte[session.FrameLength]),
            new(1300, 0x01, V.EndMediaStream),
        ], device.Transfers.Skip(5).ToArray());
        Assert.Equal(0, device.OpenHandles);
    }

    [Fact]
    public void The_stop_stays_within_its_bound_with_each_write_delayed()
    {
        var (backend, device) = Panel(V.InfoReply(2, 1, 0, 800, 480));
        var session = Started(backend);
        device.WriteDelay = TimeSpan.FromMilliseconds(1500);

        session.Stop();

        // 3 s for the whole screen-off: the backlight and the black frame fit, the end doesn't start.
        AssertTranscript(
        [
            new(1300, 0x02, V.SetBacklight(0)),
            new(2800, 0x01, new byte[session.FrameLength]),
        ], device.Transfers.Skip(5).ToArray());
        Assert.Equal(0, device.OpenHandles);
    }

    [Fact]
    public void A_start_cancelled_during_the_backlight_sends_no_stream_start_and_turns_the_screen_off_within_the_bound()
    {
        var (backend, device) = Panel(V.InfoReply(2, 1, 0, 800, 480));
        using var stop = new CancellationTokenSource();
        long cancelledAt = -1;
        device.OnWrite = write =>
        {
            if (write.Number != 3) // writes: info, reset, then the backlight, which is slow and is cancelled on its way
                return null;
            cancelledAt = backend.Clock.NowMs;
            stop.Cancel();
            backend.Clock.Advance(TimeSpan.FromMilliseconds(write.TimeoutMs));
            return null;
        };

        Assert.ThrowsAny<OperationCanceledException>(() => BeadaPanelSession.Start(backend, PanelId, 50, backend.Clock, stop.Token));

        // No stream start: the screen-off follows the backlight at once, its writes given only what is left of 3 s.
        AssertTranscript(
        [
            new(3300, 0x02, V.SetBacklight(0)),
            new(3300, 0x01, new byte[800 * 480 * 2]),
            new(3300, 0x01, V.EndMediaStream),
        ], device.Transfers.Skip(4).ToArray());
        Assert.Equal(1300, cancelledAt);
        Assert.All(device.WriteTimeouts.Skip(3), timeout => Assert.True(timeout <= 1000, $"a screen-off write was given {timeout} ms"));
        Assert.True(backend.Clock.NowMs - cancelledAt <= 3000);
        Assert.Equal(0, device.OpenHandles);
    }

    [Fact]
    public void A_start_cancelled_during_the_info_query_reads_nothing_and_lets_go_within_the_bound()
    {
        var (backend, device) = Panel(V.InfoReply(2, 1, 0, 800, 480));
        using var stop = new CancellationTokenSource();
        long cancelledAt = -1;
        device.OnWrite = write =>
        {
            if (write.Number != 1) // the info query's write, slow, cancelled on its way, then taken near its timeout
                return null;
            cancelledAt = backend.Clock.NowMs;
            stop.Cancel();
            backend.Clock.Advance(TimeSpan.FromMilliseconds(write.TimeoutMs - 1));
            return null;
        };

        Assert.ThrowsAny<OperationCanceledException>(() => BeadaPanelSession.Start(backend, PanelId, 50, backend.Clock, stop.Token));

        // Only the query's write: no reply read is started, nothing changed the panel, so nothing more is written.
        var transfers = device.Transfers;
        Assert.Single(transfers);
        Assert.Equal(0x02, transfers[0].Endpoint);
        Assert.Equal(300, cancelledAt);
        Assert.True(backend.Clock.NowMs - cancelledAt <= BeadaPanelSession.ScreenOffBound.TotalMilliseconds);
        Assert.Equal(0, device.OpenHandles);
    }

    // Issue 187: write-through for every model in the table, the frame turned into a framebuffer that is the reported
    // size turned, on every platform; platforms 1 and 2 keep 1.x's rule for any other reported size.

    [Theory]
    [InlineData(0)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(6)]
    public void A_listed_model_off_the_imx6_streams_write_through_and_its_frames_as_written(byte platform)
    {
        var reply = V.InfoReply(2, platform, 0, 800, 480); // model 5, 800 × 480 as reported
        var (backend, device) = Panel(reply);

        var session = Started(backend, brightness: 50); // the raw stream (the start without an encoding)
        var frame = Frame(session.FrameLength, 0x21);
        Assert.Equal(UsbStatus.Ok, session.WriteFrame(frame));
        session.Stop();

        AssertTranscript(
        [
            new(300, 0x02, V.GetPanelInfo),
            new(300, 0x82, reply),
            new(300, 0x02, V.PanelLinkReset),
            new(1300, 0x02, V.SetBacklight(50)),
            new(1300, 0x01, V.StartMediaStream800x480),
            new(1300, 0x01, frame),
            new(1300, 0x02, V.SetBacklight(0)),
            new(1300, 0x01, new byte[800 * 480 * 2]),
            new(1300, 0x01, V.EndMediaStream),
        ], device.Transfers);
    }

    [Fact]
    public void A_model_3_reporting_480_by_320_off_the_imx6_is_drawn_at_480_by_320_and_written_turned_into_its_framebuffer()
    {
        var (backend, device) = Panel(V.InfoReply(2, 4, 3, 480, 320));
        var events = new List<LogEvent>();

        var start = BeadaPanelSession.Start(backend, PanelId, 100, PanelEncoding.Raw, backend.Clock, CancellationToken.None, logger: Logger(events));
        var session = start.Session!;
        Assert.Equal((480, 320), (session.Width, session.Height));
        Assert.Equal(480 * 320 * 2, session.FrameLength);

        // Four distinct corners on a uniform frame.
        const int w = 480, h = 320;
        var frame = new byte[w * h * 2];
        Array.Fill(frame, (byte)0x08);
        SetPixel(frame, w, 0, 0, 0x1111);         // top-left
        SetPixel(frame, w, w - 1, 0, 0x2222);     // top-right
        SetPixel(frame, w, 0, h - 1, 0x3333);     // bottom-left
        SetPixel(frame, w, w - 1, h - 1, 0x4444); // bottom-right
        Assert.Equal(UsbStatus.Ok, session.WriteFrame(frame));
        session.Stop();

        Assert.Equal(V.StartMediaStream320x480, device.Transfers[4].Data);
        var written = device.Transfers[5].Data;
        Assert.Equal(frame.Length, written.Length);
        // The framebuffer is 320 × 480: its pixel (x', y') is the frame's (y', 319 - x').
        Assert.Equal(0x1111, PixelOf(written, h, h - 1, 0));     // the frame's top-left at the framebuffer's top-right
        Assert.Equal(0x3333, PixelOf(written, h, 0, 0));         // its bottom-left at the top-left
        Assert.Equal(0x2222, PixelOf(written, h, h - 1, w - 1)); // its top-right at the bottom-right
        Assert.Equal(0x4444, PixelOf(written, h, 0, w - 1));     // its bottom-right at the bottom-left
        Assert.Equal(frame, Unturned(written, w, h));
        // The stop's black frame is the framebuffer's length, zeros in either layout.
        Assert.Equal(new byte[frame.Length], device.Transfers[^2].Data);

        var line = Assert.Single(events).RenderMessage();
        Assert.Contains("write-through", line);
        Assert.Contains("320 x 480 framebuffer", line);
        Assert.Contains("turned", line);
    }

    [Theory]
    [InlineData(2, 1)]
    [InlineData(1, 2)]
    public void A_model_3_on_platforms_1_and_2_is_drawn_at_480_by_320_and_written_turned_into_its_framebuffer(byte panelLink, byte platform)
    {
        // The reporter's Model 3 on the i.MX6 panels: as on platform 4, rotation 0 is the reported 480 × 320 and each
        // frame is turned into the 320 × 480 framebuffer.
        var (backend, device) = Panel(V.InfoReply(panelLink, platform, 3, 480, 320));
        var events = new List<LogEvent>();

        var start = BeadaPanelSession.Start(backend, PanelId, 100, PanelEncoding.Raw, backend.Clock, CancellationToken.None, logger: Logger(events));
        var session = start.Session!;
        Assert.Equal((480, 320), (session.Width, session.Height));
        Assert.Equal(480 * 320 * 2, session.FrameLength);

        const int w = 480, h = 320;
        var frame = new byte[w * h * 2];
        Array.Fill(frame, (byte)0x08);
        SetPixel(frame, w, 0, 0, 0x1111);         // top-left
        SetPixel(frame, w, w - 1, 0, 0x2222);     // top-right
        SetPixel(frame, w, 0, h - 1, 0x3333);     // bottom-left
        SetPixel(frame, w, w - 1, h - 1, 0x4444); // bottom-right
        Assert.Equal(UsbStatus.Ok, session.WriteFrame(frame));
        session.Stop();

        Assert.Equal(panelLink == 1 ? V.LegacyCommand1_320x480 : V.StartMediaStream320x480, device.Transfers[4].Data);
        var written = device.Transfers[5].Data;
        Assert.Equal(frame.Length, written.Length);
        Assert.Equal(0x1111, PixelOf(written, h, h - 1, 0));
        Assert.Equal(0x3333, PixelOf(written, h, 0, 0));
        Assert.Equal(0x2222, PixelOf(written, h, h - 1, w - 1));
        Assert.Equal(0x4444, PixelOf(written, h, 0, w - 1));
        Assert.Equal(frame, Unturned(written, w, h));
        Assert.Equal(new byte[frame.Length], device.Transfers[^2].Data);

        var line = Assert.Single(events).RenderMessage();
        Assert.Contains("write-through", line);
        Assert.Contains("320 x 480 framebuffer", line);
        Assert.Contains("turned", line);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(90)]
    [InlineData(180)]
    [InlineData(270)]
    public void A_1x_rotation_turned_back_a_quarter_writes_what_1x_wrote_at_it(int rotation)
    {
        // 1.x drew a platform-1 Model 3 at its 320 × 480 framebuffer, unturned, at rotation r. Now it is drawn at the
        // reported 480 × 320 and turned into the framebuffer, so a panel brought over from 1.x at r is driven at
        // r - 90: with a profile that fits exactly, the bytes written are 1.x's.
        var turned = rotation is 90 or 270;
        var source = Noise(turned ? 480 : 320, turned ? 320 : 480, 187 + rotation);
        Assert.Equal(0, DifferingBytes(source, rotation));
    }

    [Theory]
    [InlineData(800, 480, 90)]  // the profile fits the panel: exactly 1.x's bytes
    [InlineData(640, 478, 0)]   // an odd margin along the framebuffer's long side, which the turn leaves where it was
    public void A_1x_rotation_turned_back_a_quarter_on_a_profile_scaled_to_fit_is_1xs_bytes_where_the_margin_is_even_or_unmoved(int width, int height, int rotation)
    {
        var (oneX, now) = OneXAndNow(Noise(width, height, width + height), rotation);
        var differing = Differing(oneX, now, 0, 0);
        TestContext.Current.TestOutputHelper?.WriteLine($"{width} x {height} at rotation {rotation}: {differing} of {oneX.Length} bytes differ from 1.x's");
        Assert.Equal(0, differing);
    }

    [Theory]
    [InlineData(475, 800, 0)]
    [InlineData(475, 800, 180)]
    [InlineData(800, 475, 90)]
    [InlineData(800, 475, 270)]
    public void A_1x_rotation_turned_back_a_quarter_on_a_profile_with_an_odd_margin_on_the_turned_axis_is_centred_a_pixel_over(int width, int height, int rotation)
    {
        // A profile whose canvas is not the panel's size and leaves an odd margin on the turned axis is centred one pixel
        // over from 1.x: 1.x put the letterboxed picture at the framebuffer's integer-halved margin, the converted path
        // centres it in the reported orientation and the turn then moves it by the margin's half pixel (475 x 800 at
        // rotation 0: a 285-pixel-wide picture at x 17 in 1.x, at x 18 now). Accepted: the picture itself is unchanged,
        // only where it sits: the whole written frame is 1.x's moved right one framebuffer pixel (one pixel up in the
        // orientation the panel reports), the column it exposes black, the letterbox's colour.
        var (oneX, now) = OneXAndNow(Noise(width, height, width + height), rotation);
        var differing = Differing(oneX, now, 0, 0);
        var shifted = ShiftedRight(oneX);
        var differingFromShifted = shifted.Where((b, i) => b != now[i]).Count();
        TestContext.Current.TestOutputHelper?.WriteLine(
            $"{width} x {height} at rotation {rotation}: {differing} of {oneX.Length} bytes differ from 1.x's, "
            + $"{differingFromShifted} from 1.x's moved one pixel right");
        Assert.NotEqual(0, differing);
        Assert.Equal(0, differingFromShifted);
    }

    // The 320 x 480 two-byte-pixel frame moved right one pixel in each row, its first column black (0).
    private static byte[] ShiftedRight(byte[] frame)
    {
        const int w = 320, h = 480;
        var shifted = new byte[frame.Length];
        for (var y = 0; y < h; y++)
            Array.Copy(frame, y * w * 2, shifted, (y * w + 1) * 2, (w - 1) * 2);
        return shifted;
    }

    private static SkiaSharp.SKBitmap Noise(int width, int height, int seed)
    {
        var bitmap = new SkiaSharp.SKBitmap(new SkiaSharp.SKImageInfo(width, height, SkiaSharp.SKColorType.Rgba8888, SkiaSharp.SKAlphaType.Premul));
        var pixels = new byte[width * height * 4];
        new Random(seed).NextBytes(pixels);
        for (var i = 3; i < pixels.Length; i += 4)
            pixels[i] = 255;
        System.Runtime.InteropServices.Marshal.Copy(pixels, 0, bitmap.GetPixels(), pixels.Length);
        return bitmap;
    }

    private static int DifferingBytes(SkiaSharp.SKBitmap source, int rotation)
    {
        var (expected, written) = OneXAndNow(source, rotation);
        return Differing(expected, written, 0, 0);
    }

    // 1.x's bytes for the source at the rotation (drawn at the 320 × 480 framebuffer, unturned) and the bytes a
    // platform-1 Model 3 session writes for it at (rotation + 270) mod 360, drawn at the reported 480 × 320.
    private static (byte[] OneX, byte[] Now) OneXAndNow(SkiaSharp.SKBitmap source, int rotation)
    {
        using (source)
        using (var pixmap = source.PeekPixels())
        {
            var expected = new byte[320 * 480 * 2];
            PanelTransform.Render(pixmap, expected, 320, 480, (PanelRotation)rotation, PanelPixelFormat.Rgb565Le);

            var (backend, device) = Panel(V.InfoReply(2, 1, 3, 480, 320));
            var session = Started(backend);
            Assert.Equal((480, 320), (session.Width, session.Height));
            var frame = new byte[480 * 320 * 2];
            PanelTransform.Render(pixmap, frame, 480, 320, (PanelRotation)((rotation + 270) % 360), PanelPixelFormat.Rgb565Le);
            Assert.Equal(UsbStatus.Ok, session.WriteFrame(frame));
            session.Stop();

            var written = device.Transfers[5].Data;
            Assert.Equal(expected.Length, written.Length);
            return (expected, written);
        }
    }

    // The bytes (of the framebuffer's 320 × 480 two-byte pixels) where 1.x's picture moved by (dx, dy) pixels differs
    // from the written one, over the pixels both cover; (0, 0) compares them as they are.
    private static int Differing(byte[] oneX, byte[] now, int dx, int dy)
    {
        const int w = 320, h = 480;
        var differing = 0;
        for (var y = 0; y < h; y++)
        {
            for (var x = 0; x < w; x++)
            {
                int nx = x + dx, ny = y + dy;
                if (nx < 0 || nx >= w || ny < 0 || ny >= h)
                    continue;
                for (var b = 0; b < 2; b++)
                    if (oneX[(y * w + x) * 2 + b] != now[(ny * w + nx) * 2 + b])
                        differing++;
            }
        }
        return differing;
    }

    [Fact]
    public void A_turned_panels_written_bytes_unturned_are_the_frame_the_video_path_wrote_before()
    {
        // A BeadaPanel 8 on a T113, raw: 1920 × 480 reported, 480 × 1920 framebuffer. Before, its frames went as written
        // on the video path; now each is turned into the framebuffer, and turned back it is the same frame.
        var (backend, device) = Panel(V.InfoReply(2, 5, 21, 1920, 480));
        var session = Started(backend);
        Assert.Equal((1920, 480), (session.Width, session.Height));
        var one = new byte[session.FrameLength];
        new Random(8).NextBytes(one);
        var two = new byte[session.FrameLength];
        new Random(9).NextBytes(two);

        Assert.Equal(UsbStatus.Ok, session.WriteFrame(one));
        Assert.Equal(UsbStatus.Ok, session.WriteFrame(two));
        session.Stop();

        Assert.Equal(V.StartMediaStream480x1920, device.Transfers[4].Data);
        Assert.Equal(one, Unturned(device.Transfers[5].Data, 1920, 480));
        Assert.Equal(two, Unturned(device.Transfers[6].Data, 1920, 480));
        Assert.NotEqual(one, device.Transfers[5].Data);
    }

    // A listed model off platforms 1 and 2 reporting a size that is neither its framebuffer's nor that size turned gets no
    // write-through at all (fix round 2: raw no longer falls back to the framebuffer's size, so raw, JPEG and the probe
    // agree): model 5 (code 0, 800 × 480) on a V3S reporting 1024 × 600, and a BeadaPanel 8 (code 21, 480 × 1920) on a
    // T113 reporting 1280 × 480.
    public static TheoryData<byte, byte, ushort, ushort, string> OddSizes => new()
    {
        { 4, 0, 1024, 600, "5" },
        { 5, 21, 1280, 480, "8" },
    };

    private static byte[] OddStart(ushort resX) => resX == 1024 ? V.StartMediaStream1024x600 : V.StartMediaStream1280x480;

    [Theory]
    [MemberData(nameof(OddSizes))]
    public void A_listed_model_reporting_an_odd_size_streams_raw_on_video_at_the_reported_size_as_before_and_says_so_once(byte platform, byte modelCode, ushort resX, ushort resY, string id)
    {
        var (backend, device) = Panel(V.InfoReply(2, platform, modelCode, resX, resY));
        var events = new List<LogEvent>();

        var start = BeadaPanelSession.Start(backend, PanelId, 100, PanelEncoding.Raw, backend.Clock, CancellationToken.None, logger: Logger(events));
        var session = start.Session!;
        Assert.False(session.Jpeg);
        Assert.Equal((resX, resY), (session.Width, session.Height));
        Assert.Equal(resX * resY * 2, session.FrameLength);
        var one = Frame(session.FrameLength, 0x71);
        var two = Frame(session.FrameLength, 0x72);
        Assert.Equal(UsbStatus.Ok, session.WriteFrame(one));
        Assert.Equal(UsbStatus.Ok, session.WriteFrame(two));
        session.Stop();

        // The base's video start tag at the reported size, and the frames as written.
        Assert.Equal(OddStart(resX), device.Transfers[4].Data);
        Assert.Equal(one, device.Transfers[5].Data);
        Assert.Equal(two, device.Transfers[6].Data);
        Assert.Equal(new byte[resX * resY * 2], device.Transfers[^2].Data);
        Assert.Equal(V.EndMediaStream, device.Transfers[^1].Data);
        var line = Assert.Single(events).RenderMessage();
        Assert.Contains($"video, {resX} x {resY} as reported", line);
        Assert.Contains($"doesn't match model {id}'s table entry", line);
        Assert.Contains("write-through is off", line);
    }

    [Theory]
    [MemberData(nameof(OddSizes))]
    public void A_listed_model_reporting_an_odd_size_streams_jpeg_at_the_reported_size_as_before_and_says_so_once(byte platform, byte modelCode, ushort resX, ushort resY, string id)
    {
        var (backend, device) = Panel(V.InfoReply(2, platform, modelCode, resX, resY));
        var events = new List<LogEvent>();

        var start = BeadaPanelSession.Start(backend, PanelId, 100, PanelEncoding.Jpeg, backend.Clock, CancellationToken.None, logger: Logger(events));
        var session = start.Session!;
        Assert.True(session.Jpeg);
        Assert.Equal((resX, resY), (session.Width, session.Height));
        var frame = PanelJpeg.Black(session.Width, session.Height, BeadaPanelProtocol.JpegQuality);
        Assert.Equal(UsbStatus.Ok, session.WriteFrame(frame));
        Assert.Equal(UsbStatus.Ok, session.WriteFrame(frame));
        session.Stop();

        using (var black = SkiaSharp.SKBitmap.Decode(device.Transfers[^2].Data))
            Assert.Equal((resX, resY), (black.Width, black.Height));
        var line = Assert.Single(events).RenderMessage();
        Assert.Contains($"JPEG, {resX} x {resY}", line);
        Assert.Contains($"doesn't match model {id}'s table entry", line);
        Assert.Contains("write-through is off", line);
    }

    [Theory]
    [MemberData(nameof(OddSizes))]
    public void The_driver_probes_a_listed_model_reporting_an_odd_size_at_its_reported_size_as_before(byte platform, byte modelCode, ushort resX, ushort resY, string id)
    {
        var (backend, _) = Panel(V.InfoReply(2, platform, modelCode, resX, resY, serial: "934072005C"));
        var driver = new BeadaPanelDriver(backend, backend.Clock);

        var probe = driver.Probe(new InfoPanel.Panels.Sdk.PanelCandidate(PanelId.VendorId, PanelId.ProductId, PanelId.Bus, PanelId.Address, PanelId.PortPath), CancellationToken.None);

        Assert.True(probe.Mine);
        Assert.Equal(new InfoPanel.Panels.Sdk.PanelIdentity(id, resX, resY, "934072005C", "258"), probe.Identity);
    }

    [Fact]
    public void A_video_session_says_so_once()
    {
        var (backend, _) = Panel(V.InfoReply(2, 4, 27, 480, 320));
        var events = new List<LogEvent>();
        var start = BeadaPanelSession.Start(backend, PanelId, 100, PanelEncoding.Raw, backend.Clock, CancellationToken.None, logger: Logger(events));
        start.Session!.Stop();
        var line = Assert.Single(events).RenderMessage();
        Assert.Contains("video", line);
        Assert.Contains("480 x 320", line);
    }

    private static Serilog.ILogger Logger(List<LogEvent> events) =>
        new Serilog.LoggerConfiguration().MinimumLevel.Verbose().WriteTo.Sink(new CollectingSink(events)).CreateLogger();

    private sealed class CollectingSink(List<LogEvent> events) : Serilog.Core.ILogEventSink
    {
        public void Emit(LogEvent logEvent)
        {
            lock (events)
                events.Add(logEvent);
        }
    }

    private static void SetPixel(byte[] frame, int width, int x, int y, ushort word) =>
        (frame[(y * width + x) * 2], frame[(y * width + x) * 2 + 1]) = ((byte)word, (byte)(word >> 8));

    private static ushort PixelOf(byte[] frame, int width, int x, int y) =>
        (ushort)(frame[(y * width + x) * 2] | frame[(y * width + x) * 2 + 1] << 8);

    /// <summary>
    /// A framebuffer turned back into the <paramref name="width"/> × <paramref name="height"/> frame it was turned from,
    /// worked from the convention alone: frame pixel (x, y) is framebuffer pixel (height - 1 - y, x), the framebuffer
    /// <paramref name="height"/> wide.
    /// </summary>
    internal static byte[] Unturned(byte[] framebuffer, int width, int height)
    {
        var frame = new byte[framebuffer.Length];
        for (var y = 0; y < height; y++)
        for (var x = 0; x < width; x++)
        {
            var from = (x * height + (height - 1 - y)) * 2;
            var to = (y * width + x) * 2;
            frame[to] = framebuffer[from];
            frame[to + 1] = framebuffer[from + 1];
        }
        return frame;
    }

    /// <summary>
    /// A <paramref name="width"/> × <paramref name="height"/> frame turned a quarter clockwise into its framebuffer, worked
    /// from the convention alone: framebuffer pixel (x', y') is frame pixel (y', height - 1 - x').
    /// </summary>
    internal static byte[] Turned(byte[] frame, int width, int height)
    {
        var framebuffer = new byte[frame.Length];
        for (var y2 = 0; y2 < width; y2++)
        for (var x2 = 0; x2 < height; x2++)
        {
            var from = ((height - 1 - x2) * width + y2) * 2;
            var to = (y2 * height + x2) * 2;
            framebuffer[to] = frame[from];
            framebuffer[to + 1] = frame[from + 1];
        }
        return framebuffer;
    }

    private static void AssertTranscript(FakeTransfer[] expected, FakeTransfer[] actual)
    {
        Assert.Equal(expected.Length, actual.Length);
        for (var i = 0; i < expected.Length; i++)
        {
            Assert.True(expected[i].Endpoint == actual[i].Endpoint, $"transfer {i}: endpoint 0x{actual[i].Endpoint:x2}, expected 0x{expected[i].Endpoint:x2}");
            Assert.True(expected[i].AtMs == actual[i].AtMs, $"transfer {i}: at {actual[i].AtMs} ms, expected {expected[i].AtMs} ms");
            Assert.True(expected[i].Data.AsSpan().SequenceEqual(actual[i].Data), $"transfer {i}: bytes differ (length {actual[i].Data.Length}, expected {expected[i].Data.Length})");
        }
    }
}
