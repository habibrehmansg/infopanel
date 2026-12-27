using Xunit;
using InfoPanel.Panels.BeadaPanel;
using V = InfoPanel.Core.Tests.Panels.BeadaPanel.BeadaPanelVectors;

namespace InfoPanel.Core.Tests.Panels.BeadaPanel;

/// <summary>BeadaPanel's messages, info reply and model table against vectors worked by hand (<see cref="BeadaPanelVectors"/>).</summary>
public class BeadaPanelProtocolTests
{
    [Fact]
    public void Status_link_messages_are_byte_exact()
    {
        Assert.Equal(V.GetPanelInfo, BeadaPanelProtocol.StatusLink(StatusLinkType.GetPanelInfo));
        Assert.Equal(V.PanelLinkReset, BeadaPanelProtocol.StatusLink(StatusLinkType.PanelLinkReset));
        Assert.Equal(V.SetBacklight(100), BeadaPanelProtocol.StatusLink(StatusLinkType.SetBacklight, [100]));
        Assert.Equal(V.SetBacklight(0), BeadaPanelProtocol.StatusLink(StatusLinkType.SetBacklight, [0]));
    }

    [Fact]
    public void Panel_link_messages_are_byte_exact()
    {
        Assert.Equal(V.EndMediaStream, BeadaPanelProtocol.PanelLink(PanelLinkType.EndMediaStream));
        Assert.Equal(V.LegacyCommand2, BeadaPanelProtocol.PanelLink(PanelLinkType.LegacyCommand2));
        Assert.Equal(V.StartMediaStream800x480, BeadaPanelProtocol.PanelLink(PanelLinkType.StartMediaStream, "image/x-raw, format=BGR16, width=800, height=480, framerate=0/1"u8));
        Assert.Equal(V.LegacyCommand1_480x320, BeadaPanelProtocol.PanelLink(PanelLinkType.LegacyCommand1, "video/x-raw, format=RGB16, width=480, height=320, framerate=0/1"u8));
    }

    [Fact]
    public void A_format_string_goes_only_into_types_1_and_5()
    {
        // PanelLinkMessage.cs:37-44: other types carry no format string, so their bytes (and checksum) don't change.
        Assert.Equal(V.EndMediaStream, BeadaPanelProtocol.PanelLink(PanelLinkType.EndMediaStream, "video/x-raw"u8));
    }

    [Fact]
    public void A_format_string_longer_than_256_bytes_is_refused()
    {
        Assert.Throws<ArgumentException>(() => BeadaPanelProtocol.PanelLink(PanelLinkType.StartMediaStream, new byte[257]));
        Assert.Equal(270, BeadaPanelProtocol.PanelLink(PanelLinkType.StartMediaStream, new byte[256]).Length);
    }

    [Fact]
    public void The_checksum_sums_a_last_odd_byte_alone()
    {
        // StatusLinkMessage.cs:55-57. Words: 0x0201, then 0x03 alone: 0x0204, inverted 0xFDFB.
        Assert.Equal(0xFDFB, BeadaPanelProtocol.Checksum([0x01, 0x02, 0x03]));
        // Folding twice: 0xFFFF + 0xFFFF = 0x1FFFE → 0xFFFF → inverted 0.
        Assert.Equal(0x0000, BeadaPanelProtocol.Checksum([0xFF, 0xFF, 0xFF, 0xFF]));
    }

    [Theory]
    // BeadaPanelDeviceTask.cs:180: PanelLink version 1 sends (byte)(b / 100.0 × 75 + 25), others b.
    [InlineData(100, 1, 100)]
    [InlineData(50, 1, 62)]
    [InlineData(0, 1, 25)]
    [InlineData(1, 1, 25)]
    [InlineData(100, 2, 100)]
    [InlineData(50, 2, 50)]
    [InlineData(0, 2, 0)]
    public void Brightness_maps_to_the_backlight_byte(int brightness, byte panelLink, byte expected)
    {
        Assert.Equal(expected, BeadaPanelProtocol.BrightnessByte(brightness, panelLink));
    }

    [Fact]
    public void Brightness_outside_0_to_100_is_refused()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => BeadaPanelProtocol.BrightnessByte(101, 2));
        Assert.Throws<ArgumentOutOfRangeException>(() => BeadaPanelProtocol.BrightnessByte(-1, 2));
    }

    [Fact]
    public void Write_through_streams_the_models_size_and_others_the_reported_one()
    {
        // BeadaPanelDeviceTask.cs:139-150 and PanelLinkMessage.cs:53-63.
        var writeThrough = Parse(V.InfoReply(panelLink: 2, platform: 1, modelCode: 0, resX: 1024, resY: 600));
        Assert.True(writeThrough.WriteThrough);
        Assert.Equal((800, 480), (writeThrough.Width, writeThrough.Height));
        Assert.Equal(V.WriteThrough800x480, BeadaPanelProtocol.FormatString(writeThrough));
        Assert.Equal(V.StartMediaStream800x480, BeadaPanelProtocol.StartStream(writeThrough));
        Assert.Equal(V.EndMediaStream, BeadaPanelProtocol.EndStream(writeThrough));

        var platform2 = Parse(V.InfoReply(panelLink: 1, platform: 2, modelCode: 0, resX: 1024, resY: 600));
        Assert.True(platform2.WriteThrough);
        Assert.Equal(V.LegacyCommand1_800x480, BeadaPanelProtocol.StartStream(platform2));
        Assert.Equal(V.LegacyCommand2, BeadaPanelProtocol.EndStream(platform2));

        // A model the table doesn't list (code 27) streams the reported size, on video (issue 187: model 3, listed, no longer does).
        var reported = Parse(V.InfoReply(panelLink: 2, platform: 0, modelCode: 27, resX: 480, resY: 320));
        Assert.False(reported.WriteThrough);
        Assert.Equal((480, 320), (reported.Width, reported.Height));
        Assert.Equal(V.Reported480x320, BeadaPanelProtocol.FormatString(reported));
        Assert.Equal(V.StartMediaStream480x320, BeadaPanelProtocol.StartStream(reported));
    }

    [Theory]
    [InlineData(0)] // not in Status-Link's table
    [InlineData(3)]
    [InlineData(4)] // V3S
    [InlineData(5)] // T113
    [InlineData(6)] // a platform the manual doesn't list
    public void A_listed_model_streams_write_through_at_its_size_whatever_its_platform(byte platform)
    {
        // Issue 187, the reporter's first test: model 5 (code 0), its 800 × 480 reported as it is.
        var info = Parse(V.InfoReply(panelLink: 2, platform, modelCode: 0, resX: 800, resY: 480));
        Assert.True(info.WriteThrough);
        Assert.False(info.Turned);
        Assert.Equal((800, 480), (info.Width, info.Height));
        Assert.Equal(V.WriteThrough800x480, BeadaPanelProtocol.FormatString(info));
        Assert.Equal(V.StartMediaStream800x480, BeadaPanelProtocol.StartStream(info));

        var legacy = Parse(V.InfoReply(panelLink: 1, platform, modelCode: 0, resX: 800, resY: 480));
        Assert.Equal(V.LegacyCommand1_800x480, BeadaPanelProtocol.StartStream(legacy));
    }

    [Theory]
    [InlineData(1)] // Model7: in the enum, not in the table (BeadaPanelModelType.cs:12)
    [InlineData(5)]
    [InlineData(27)]
    [InlineData(255)]
    public void An_unlisted_model_code_is_driven_on_video_at_the_reported_size(byte modelCode)
    {
        // Issue 187, the reporter's second test: parsed, not refused; its id the code in decimal.
        var info = BeadaPanelInfo.Parse(V.InfoReply(2, 4, modelCode, 480, 320), out var error, out var code);
        Assert.Equal(BeadaPanelInfoError.None, error);
        Assert.Equal(modelCode, code);
        Assert.NotNull(info);
        Assert.Equal($"code-{modelCode}", info.Model.Id);
        Assert.Equal(modelCode, info.Model.Code);
        Assert.False(info.Model.Listed);
        Assert.False(info.WriteThrough);
        Assert.False(info.Turned);
        Assert.Equal((480, 320), (info.Width, info.Height));
        Assert.Equal(V.Reported480x320, BeadaPanelProtocol.FormatString(info));
        Assert.Equal(V.StartMediaStream480x320, BeadaPanelProtocol.StartStream(info));

        // Platforms 1 and 2 too: the table is the boundary, not the platform.
        var imx6 = Parse(V.InfoReply(1, 1, modelCode, 480, 320));
        Assert.False(imx6.WriteThrough);
        Assert.Equal(V.LegacyCommand1_480x320, BeadaPanelProtocol.StartStream(imx6));
    }

    [Theory]
    [InlineData(0, 320)]
    [InlineData(480, 0)]
    [InlineData(16385, 320)]
    [InlineData(480, 16385)]
    [InlineData(65535, 65535)]
    public void An_unlisted_model_reporting_no_size_or_one_over_16384_is_refused(ushort resX, ushort resY)
    {
        Assert.Null(BeadaPanelInfo.Parse(V.InfoReply(2, 4, 27, resX, resY), out var error, out var code));
        Assert.Equal(BeadaPanelInfoError.NoSize, error);
        Assert.Equal(27, code);
    }

    [Theory]
    [InlineData(0, 3, 0, 320)]
    [InlineData(4, 3, 480, 0)]
    [InlineData(4, 0, 0, 480)]
    [InlineData(5, 21, 0, 0)]
    [InlineData(6, 17, 0, 480)]
    public void A_listed_model_reporting_no_size_off_the_imx6_is_refused(byte platform, byte modelCode, ushort resX, ushort resY)
    {
        // As before write-through on every platform: a reported 0 is refused, the framebuffer never standing in for it.
        Assert.Null(BeadaPanelInfo.Parse(V.InfoReply(2, platform, modelCode, resX, resY), out var error, out var code));
        Assert.Equal(BeadaPanelInfoError.NoSize, error);
        Assert.Equal(modelCode, code);
    }

    [Theory]
    [InlineData(1, 0, 0)]
    [InlineData(2, 0, 320)]
    [InlineData(1, 480, 0)]
    public void A_listed_model_on_platforms_1_and_2_reporting_no_size_keeps_its_framebuffers_size(byte platform, ushort resX, ushort resY)
    {
        // The i.MX6 panels as in 1.x: the framebuffer's size for any size but the framebuffer's turn (a 0 included), on
        // either path.
        var info = Parse(V.InfoReply(2, platform, 3, resX, resY));
        Assert.Equal((320, 480), (info.Width, info.Height));
        Assert.Equal("JPEG, 320 x 480", BeadaPanelProtocol.Describe(info, jpeg: true));
        Assert.Equal(V.StartMediaStream320x480, BeadaPanelProtocol.StartStream(info));
    }

    [Fact]
    public void An_unlisted_model_reporting_16384_either_way_is_taken()
    {
        var info = Parse(V.InfoReply(2, 4, 27, 16384, 16384));
        Assert.Equal((16384, 16384), (info.Width, info.Height));
    }

    [Theory]
    [InlineData(2, V.WriteThrough320x480)]
    [InlineData(1, V.WriteThrough320x480)]
    public void A_model_3_reporting_its_framebuffer_turned_off_the_imx6_is_its_reported_size_and_turned(byte panelLink, string format)
    {
        // Issue 187, the reporter's third test, on platform 4: the reported 480 × 320, the framebuffer 320 × 480.
        var info = Parse(V.InfoReply(panelLink, platform: 4, modelCode: 3, resX: 480, resY: 320));
        Assert.True(info.WriteThrough);
        Assert.True(info.Turned);
        Assert.Equal((480, 320), (info.Width, info.Height));
        Assert.Equal((320, 480), (info.FramebufferWidth, info.FramebufferHeight));
        Assert.Equal(format, BeadaPanelProtocol.FormatString(info));
        Assert.Equal(panelLink == 1 ? V.LegacyCommand1_320x480 : V.StartMediaStream320x480, BeadaPanelProtocol.StartStream(info));
    }

    [Theory]
    [InlineData(2, 1)]
    [InlineData(1, 2)]
    public void A_model_3_on_platforms_1_and_2_reporting_its_framebuffer_turned_is_its_reported_size_and_turned(byte panelLink, byte platform)
    {
        // Issue 187, the reporter's Model 3 on the i.MX6 panels: the turn rule holds on every platform, so the reported
        // 480 × 320 is rotation 0 and each frame is turned into the 320 × 480 framebuffer, as on platform 4.
        var info = Parse(V.InfoReply(panelLink, platform, modelCode: 3, resX: 480, resY: 320));
        Assert.True(info.WriteThrough);
        Assert.True(info.Turned);
        Assert.Equal((480, 320), (info.Width, info.Height));
        Assert.Equal((320, 480), (info.FramebufferWidth, info.FramebufferHeight));
        Assert.Equal(V.WriteThrough320x480, BeadaPanelProtocol.FormatString(info));
        Assert.Equal(panelLink == 1 ? V.LegacyCommand1_320x480 : V.StartMediaStream320x480, BeadaPanelProtocol.StartStream(info));
        Assert.Contains("turned", BeadaPanelProtocol.Describe(info, jpeg: false));
        Assert.DoesNotContain("not turned", BeadaPanelProtocol.Describe(info, jpeg: false));
    }

    [Fact]
    public void On_platforms_1_and_2_an_odd_or_zero_size_keeps_the_framebuffers_size_unturned()
    {
        // Any reply on the i.MX6 panels that isn't the framebuffer's size turned keeps 1.x's rule: the table's size,
        // write-through, unturned, and the log says so plainly.
        var five = Parse(V.InfoReply(2, 1, 0, 1024, 600));
        Assert.False(five.Turned);
        Assert.Equal((800, 480), (five.Width, five.Height));
        Assert.Equal(V.StartMediaStream800x480, BeadaPanelProtocol.StartStream(five));
        Assert.Equal("write-through, 800 x 480 framebuffer, not turned: on platform 1 a reported size that isn't the framebuffer's turn takes the framebuffer's, as 1.x did (reported 1024 x 600)",
            BeadaPanelProtocol.Describe(five, jpeg: false));

        var zero = Parse(V.InfoReply(2, 1, 3, 0, 0));
        Assert.False(zero.Turned);
        Assert.Equal((320, 480), (zero.Width, zero.Height));
        Assert.Equal(V.StartMediaStream320x480, BeadaPanelProtocol.StartStream(zero));
        Assert.Equal("write-through, 320 x 480 framebuffer, not turned: on platform 1 a reported size that isn't the framebuffer's turn takes the framebuffer's, as 1.x did (reported 0 x 0)",
            BeadaPanelProtocol.Describe(zero, jpeg: false));

        var half = Parse(V.InfoReply(1, 2, 3, 0, 320));
        Assert.False(half.Turned);
        Assert.Equal((320, 480), (half.Width, half.Height));
        Assert.Equal(V.LegacyCommand1_320x480, BeadaPanelProtocol.StartStream(half));
        Assert.Equal("write-through, 320 x 480 framebuffer, not turned: on platform 2 a reported size that isn't the framebuffer's turn takes the framebuffer's, as 1.x did (reported 0 x 320)",
            BeadaPanelProtocol.Describe(half, jpeg: false));
    }

    [Fact]
    public void A_listed_model_reporting_neither_its_size_nor_its_turn_off_the_imx6_is_driven_on_video_at_the_reported_size_as_before()
    {
        // Model 5 (code 0) on a V3S reporting 1024 × 600: no write-through at all, so raw, JPEG and the size the panel
        // answers all agree on the reported 1024 × 600, as before write-through (fix round 2: no longer the
        // framebuffer's 800 × 480 on raw).
        var info = Parse(V.InfoReply(2, 4, 0, 1024, 600));
        Assert.True(info.Model.Listed);
        Assert.True(info.OddSize);
        Assert.False(info.WriteThrough);
        Assert.False(info.Turned);
        Assert.Equal((1024, 600), (info.Width, info.Height));
        Assert.Equal(V.Reported1024x600, BeadaPanelProtocol.FormatString(info));
        Assert.Equal(V.StartMediaStream1024x600, BeadaPanelProtocol.StartStream(info));
        Assert.Equal(V.LegacyCommand1_1024x600, BeadaPanelProtocol.StartStream(Parse(V.InfoReply(1, 4, 0, 1024, 600))));
        Assert.StartsWith("JPEG, 1024 x 600; the reported size doesn't match model 5's table entry (800 x 480)", BeadaPanelProtocol.Describe(info, jpeg: true));
        Assert.StartsWith("video, 1024 x 600 as reported; the reported size doesn't match", BeadaPanelProtocol.Describe(info, jpeg: false));

        // A BeadaPanel 8 (code 21, 480 × 1920) on a T113 reporting 1280 × 480: the same.
        var eight = Parse(V.InfoReply(2, 5, 21, 1280, 480));
        Assert.True(eight.OddSize);
        Assert.False(eight.WriteThrough);
        Assert.Equal((1280, 480), (eight.Width, eight.Height));
        Assert.Equal(V.StartMediaStream1280x480, BeadaPanelProtocol.StartStream(eight));

        Assert.False(Parse(V.InfoReply(2, 4, 0, 800, 480)).OddSize);
        Assert.False(Parse(V.InfoReply(2, 4, 3, 480, 320)).OddSize);
        Assert.False(Parse(V.InfoReply(2, 1, 0, 1024, 600)).OddSize); // platforms 1 and 2 keep the table's size
    }

    [Theory]
    [InlineData(16385, 600)]
    [InlineData(1024, 16385)]
    public void A_listed_model_reporting_an_odd_size_over_16384_is_refused(ushort resX, ushort resY)
    {
        // On the video path at the reported size, so within the API's cap on a model's size, as an unlisted model is.
        Assert.Null(BeadaPanelInfo.Parse(V.InfoReply(2, 4, 0, resX, resY), out var error, out _));
        Assert.Equal(BeadaPanelInfoError.NoSize, error);
    }

    [Fact]
    public void A_square_framebuffer_is_never_turned()
    {
        // Model 2 (code 17) is 480 × 480: its size and its turn are the same.
        var info = Parse(V.InfoReply(2, 4, 17, 480, 480));
        Assert.True(info.WriteThrough);
        Assert.False(info.Turned);
        Assert.False(info.OddSize);
    }

    [Fact]
    public void The_turn_puts_every_pixel_of_a_3_by_2_frame_where_the_convention_says()
    {
        // A 3 × 2 frame, pixel (x, y) the RGB565 word whose low byte is yx and whose high byte differs for every pixel
        // too, little-endian, so a turn that moved one byte of a pixel without the other shows. Turned a quarter
        // clockwise into a 2 × 3 framebuffer, pixel (x', y') is the frame's (y', 1 - x'): its first row is the frame's
        // left column read upwards.
        ushort[] frame = [0x1A00, 0x2B01, 0x3C02, 0x4D10, 0x5E11, 0x6F12];
        ushort[] expected = [0x4D10, 0x1A00, 0x5E11, 0x2B01, 0x6F12, 0x3C02];
        var framebuffer = new byte[12];

        BeadaPanelProtocol.TurnIntoFramebuffer(Bytes(frame), 3, 2, framebuffer);

        Assert.Equal(Bytes(expected), framebuffer);
    }

    [Fact]
    public void Four_turns_of_a_1920_by_480_frame_are_the_frame_and_each_takes_a_few_milliseconds()
    {
        var frame = new byte[1920 * 480 * 2];
        new Random(187).NextBytes(frame);
        var a = new byte[frame.Length];
        var b = new byte[frame.Length];
        BeadaPanelProtocol.TurnIntoFramebuffer(frame, 1920, 480, a); // warm-up

        var times = new double[4];
        var watch = System.Diagnostics.Stopwatch.StartNew();
        BeadaPanelProtocol.TurnIntoFramebuffer(frame, 1920, 480, a);
        times[0] = watch.Elapsed.TotalMilliseconds;
        watch.Restart();
        BeadaPanelProtocol.TurnIntoFramebuffer(a, 480, 1920, b);
        times[1] = watch.Elapsed.TotalMilliseconds;
        watch.Restart();
        BeadaPanelProtocol.TurnIntoFramebuffer(b, 1920, 480, a);
        times[2] = watch.Elapsed.TotalMilliseconds;
        watch.Restart();
        BeadaPanelProtocol.TurnIntoFramebuffer(a, 480, 1920, b);
        times[3] = watch.Elapsed.TotalMilliseconds;

        Assert.Equal(frame, b);
        TestContext.Current.TestOutputHelper?.WriteLine(
            $"a quarter turn of 1920 x 480 RGB565: {string.Join(", ", times.Select(t => t.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture)))} ms (mean {times.Average().ToString("0.00", System.Globalization.CultureInfo.InvariantCulture)} ms)");
    }

    [Fact]
    public void The_turn_refuses_buffers_of_the_wrong_length()
    {
        Assert.Throws<ArgumentException>(() => BeadaPanelProtocol.TurnIntoFramebuffer(new byte[12], 3, 2, new byte[10]));
        Assert.Throws<ArgumentException>(() => BeadaPanelProtocol.TurnIntoFramebuffer(new byte[10], 3, 2, new byte[12]));
    }

    private static byte[] Bytes(ushort[] words)
    {
        var bytes = new byte[words.Length * 2];
        for (var i = 0; i < words.Length; i++)
            (bytes[i * 2], bytes[i * 2 + 1]) = ((byte)words[i], (byte)(words[i] >> 8));
        return bytes;
    }

    [Fact]
    public void The_info_reply_is_parsed_field_by_field()
    {
        var reply = V.InfoReply(panelLink: 2, platform: 1, modelCode: 24, resX: 1920, resY: 480, serial: "934072005C", firmware: 0x0315, statusLink: 3);
        var info = BeadaPanelInfo.Parse(reply, out var error, out var code);
        Assert.Equal(BeadaPanelInfoError.None, error);
        Assert.Equal(24, code);
        Assert.NotNull(info);
        Assert.Equal(0x0315, info.Firmware);
        Assert.Equal(2, info.PanelLinkVersion);
        Assert.Equal(3, info.StatusLinkVersion);
        Assert.Equal(1, info.Platform);
        Assert.Equal("Y", info.Model.Id);
        Assert.Equal("934072005C", info.Serial);
        Assert.Equal((1920, 480), (info.ResolutionX, info.ResolutionY));
        Assert.Equal(4096u, info.StorageKb);
        Assert.Equal(100, info.MaxBrightness);
        Assert.Equal(80, info.CurrentBrightness);
        // Model Y is 480 × 1920 (BeadaPanelModelDatabase.cs:29): the reported 1920 × 480 is that framebuffer turned, so
        // it is drawn at the reported size and turned into the framebuffer, which write-through streams.
        Assert.Equal((1920, 480), (info.Width, info.Height));
        Assert.Equal((480, 1920), (info.FramebufferWidth, info.FramebufferHeight));
    }

    [Fact]
    public void A_reply_shorter_than_100_bytes_is_refused()
    {
        var reply = V.InfoReply(2, 1, 0, 800, 480);
        Assert.Null(BeadaPanelInfo.Parse(reply.AsSpan(0, 99), out var error, out _));
        Assert.Equal(BeadaPanelInfoError.Short, error);
    }

    [Fact]
    public void A_reply_without_the_status_link_header_is_refused()
    {
        var reply = V.InfoReply(2, 1, 0, 800, 480);
        reply[0] = (byte)'X';
        Assert.Null(BeadaPanelInfo.Parse(reply, out var error, out _));
        Assert.Equal(BeadaPanelInfoError.Header, error);
    }

    [Fact]
    public void A_reply_of_another_type_is_refused()
    {
        var reply = V.InfoReply(2, 1, 0, 800, 480);
        reply[12] = 2;
        Assert.Null(BeadaPanelInfo.Parse(reply, out var error, out _));
        Assert.Equal(BeadaPanelInfoError.Type, error);
    }

    [Theory]
    // BeadaPanelParser.cs:48-53: ASCII, NULs then white space trimmed, empty unless ^[a-zA-Z0-9]+$.
    [InlineData("ABC123", "ABC123")]
    [InlineData("  ABC123  ", "ABC123")]
    [InlineData("ABC-123", "")]
    [InlineData("AB C", "")]
    [InlineData("", "")]
    public void The_serial_is_trimmed_and_kept_only_when_alphanumeric(string written, string expected)
    {
        var info = BeadaPanelInfo.Parse(V.InfoReply(2, 1, 0, 800, 480, serial: written), out _, out _);
        Assert.NotNull(info);
        Assert.Equal(expected, info.Serial);
    }

    [Fact]
    public void A_serial_with_a_byte_above_ascii_is_dropped()
    {
        var reply = V.InfoReply(2, 1, 0, 800, 480, serial: "AB");
        reply[28] = 0xC3;
        var info = BeadaPanelInfo.Parse(reply, out _, out _);
        Assert.Equal("", info!.Serial);
    }

    [Fact]
    public void The_model_table_holds_the_21_models_of_1_4()
    {
        // BeadaPanelModelDatabase.cs:13-33 with the codes of BeadaPanelModelType.cs:11-32.
        (byte Code, string Id, int W, int H)[] expected =
        [
            (17, "2", 480, 480), (18, "2W", 480, 480), (3, "3", 320, 480), (4, "4", 480, 800), (13, "3C", 480, 320),
            (14, "4C", 800, 480), (10, "5C", 800, 480), (0, "5", 800, 480), (11, "5T", 800, 480), (20, "5S", 480, 854),
            (2, "6", 480, 1280), (15, "6C", 1280, 480), (16, "6S", 1280, 480), (12, "7C", 800, 480), (19, "7S", 1280, 400),
            (21, "8", 480, 1920), (24, "Y", 480, 1920), (22, "11", 440, 1920), (25, "X", 440, 1920), (23, "9", 462, 1920),
            (26, "Z", 462, 1920),
        ];
        Assert.Equal(21, BeadaPanelModel.All.Count);
        foreach (var (code, id, w, h) in expected)
            Assert.Equal(new BeadaPanelModel(code, id, w, h), BeadaPanelModel.ByCode(code));
        Assert.Null(BeadaPanelModel.ByCode(1));
    }

    private static BeadaPanelInfo Parse(byte[] reply) =>
        BeadaPanelInfo.Parse(reply, out _, out _) ?? throw new InvalidOperationException("the reply didn't parse");
}
