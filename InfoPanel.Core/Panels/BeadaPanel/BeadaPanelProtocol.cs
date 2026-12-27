using System;
using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text;

namespace InfoPanel.Panels.BeadaPanel;

/// <summary>STATUS-LINK message types (the control channel, endpoints 0x02 and 0x82).</summary>
public enum StatusLinkType : byte
{
    GetPanelInfo = 1,
    PanelLinkReset = 2,
    SetBacklight = 3,
}

/// <summary>PANEL-LINK message types (the stream channel, endpoint 0x01).</summary>
public enum PanelLinkType : byte
{
    LegacyCommand1 = 1,
    LegacyCommand2 = 2,
    ResetDisplay = 3,
    ClearScreen = 4,
    StartMediaStream = 5,
    EndMediaStream = 6,
}

/// <summary>
/// BeadaPanel's USB protocol as InfoPanel 1.4 speaks it, byte for byte: the ids, endpoints, timeouts and waits, the two
/// message kinds and their checksum, the stream's format string and the brightness byte.
/// </summary>
public static class BeadaPanelProtocol
{
    public const ushort VendorId = 0x4E58;
    public const ushort ProductId = 0x1001;
    public const int Configuration = 1;
    public const int Interface = 0;

    /// <summary>STATUS-LINK out.</summary>
    public const byte StatusOut = 0x02;

    /// <summary>STATUS-LINK in.</summary>
    public const byte StatusIn = 0x82;

    /// <summary>PANEL-LINK messages and pixels out.</summary>
    public const byte PanelOut = 0x01;

    /// <summary>Every transfer's timeout in a session.</summary>
    public const int SessionTimeoutMs = 2000;

    /// <summary>The info query's timeouts when a new panel is identified.</summary>
    public const int IdentifyTimeoutMs = 1000;

    /// <summary>The info reply's length.</summary>
    public const int InfoLength = 100;

    /// <summary>The wait before a session opens the panel.</summary>
    public static readonly TimeSpan StartDelay = TimeSpan.FromMilliseconds(300);

    /// <summary>The wait after the PANEL-LINK reset, before the backlight and the stream's start.</summary>
    public static readonly TimeSpan ResetDelay = TimeSpan.FromMilliseconds(1000);

    public const int StatusLinkHeaderLength = 20;
    public const int PanelLinkLength = 270;
    private const int PanelLinkChecked = 268;
    private const int FormatStringMax = 256;

    /// <summary>A STATUS-LINK message: the 20-byte header (its checksum over bytes 0–17) and the payload.</summary>
    public static byte[] StatusLink(StatusLinkType type, ReadOnlySpan<byte> payload = default)
    {
        var length = StatusLinkHeaderLength + payload.Length;
        var buffer = new byte[length];
        "STATUS-LINK"u8.CopyTo(buffer);
        buffer[11] = 1;           // version
        buffer[12] = (byte)type;
        buffer[13] = 0;           // reserved
        BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(14), 0); // sequence
        BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(16), (ushort)length);
        payload.CopyTo(buffer.AsSpan(StatusLinkHeaderLength));
        // Over the header's first 18 bytes only, as 1.4 sums it.
        BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(18), Checksum(buffer.AsSpan(0, 18)));
        return buffer;
    }

    /// <summary>A PANEL-LINK message: 270 bytes, the format string from byte 12 for types 1 and 5, the checksum at 268.</summary>
    public static byte[] PanelLink(PanelLinkType type, ReadOnlySpan<byte> format = default)
    {
        var buffer = new byte[PanelLinkLength];
        "PANEL-LINK"u8.CopyTo(buffer);
        buffer[10] = 1;           // version
        buffer[11] = (byte)type;
        if (type is PanelLinkType.LegacyCommand1 or PanelLinkType.StartMediaStream)
        {
            if (format.Length > FormatStringMax)
                throw new ArgumentException("A format string is at most 256 bytes.", nameof(format));
            format.CopyTo(buffer.AsSpan(12));
        }
        BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(PanelLinkChecked), Checksum(buffer.AsSpan(0, PanelLinkChecked)));
        return buffer;
    }

    /// <summary>The 16-bit one's-complement sum of little-endian words (a last odd byte alone), folded twice, inverted.</summary>
    public static ushort Checksum(ReadOnlySpan<byte> bytes)
    {
        uint sum = 0;
        for (var i = 0; i < bytes.Length; i += 2)
            sum += i + 1 < bytes.Length ? BinaryPrimitives.ReadUInt16LittleEndian(bytes[i..]) : bytes[i];
        sum = (sum >> 16) + (sum & 0xFFFF);
        sum += sum >> 16;
        return (ushort)~sum;
    }

    /// <summary>
    /// The stream's format string for a panel (write-through: the framebuffer's size; otherwise the reported one). Under
    /// <c>BGR16</c> the pixels are RGB565 little-endian with red in the top five bits, as 1.x sent them on every platform;
    /// nothing documents another order on any platform.
    /// </summary>
    public static string FormatString(BeadaPanelInfo info) =>
        info.WriteThrough
            ? FormattableString.Invariant($"image/x-raw, format=BGR16, width={info.Model.Width}, height={info.Model.Height}, framerate=0/1")
            : FormattableString.Invariant($"video/x-raw, format=RGB16, width={info.ResolutionX}, height={info.ResolutionY}, framerate=0/1");

    /// <summary>
    /// Turns a <paramref name="width"/> × <paramref name="height"/> RGB565 frame a quarter clockwise into
    /// <paramref name="framebuffer"/> (<paramref name="height"/> × <paramref name="width"/>), as rotation 90 turns a
    /// picture: framebuffer pixel (x′, y′) is frame pixel (y′, height − 1 − x′), so the framebuffer's first row is the
    /// frame's left column from the bottom up and the frame's top-left pixel lands at the framebuffer's top-right.
    /// Clockwise is a default: nothing documents which way a framebuffer sits, and a panel turned the other way shows
    /// the picture upside down (rotation 180 puts it right); another answer is this one function.
    /// </summary>
    public static void TurnIntoFramebuffer(ReadOnlySpan<byte> frame, int width, int height, Span<byte> framebuffer)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(width, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(height, 1);
        var length = width * height * 2;
        if (frame.Length != length || framebuffer.Length != length)
            throw new ArgumentException($"A {width} x {height} RGB565 frame and its framebuffer are {length} bytes each; these are {frame.Length} and {framebuffer.Length}.");
        var from = MemoryMarshal.Cast<byte, ushort>(frame);
        var to = MemoryMarshal.Cast<byte, ushort>(framebuffer);
        // Row by row of the framebuffer (height wide): its row y′ is the frame's column y′, read from the bottom up.
        for (var y = 0; y < width; y++)
        {
            var row = to.Slice(y * height, height);
            var source = (height - 1) * width + y;
            for (var x = 0; x < height; x++, source -= width)
                row[x] = from[source];
        }
    }

    /// <summary>
    /// The path a session's frames take, for the log: <c>JPEG, 1920 x 480</c>; <c>write-through, 480 x 1920 framebuffer,
    /// turned</c>; <c>write-through, 800 x 480 framebuffer</c>; or <c>video, 480 x 320 as reported</c>. A listed model
    /// reporting an odd size (<see cref="BeadaPanelInfo.OddSize"/>) says, raw or JPEG, that the reported size doesn't
    /// match its table entry, so write-through is off. On platforms 1 and 2 an odd or zero reported size says, raw, that
    /// it took the framebuffer's size, as 1.x did.
    /// </summary>
    public static string Describe(BeadaPanelInfo info, bool jpeg)
    {
        var odd = info.OddSize
            ? FormattableString.Invariant($"; the reported size doesn't match model {info.Model.Id}'s table entry ({info.Model.Width} x {info.Model.Height}), so write-through is off")
            : "";
        if (jpeg)
            return FormattableString.Invariant($"JPEG, {info.Width} x {info.Height}{odd}");
        if (info.OddSize)
            return FormattableString.Invariant($"video, {info.Width} x {info.Height} as reported{odd}");
        if (!info.WriteThrough)
            return FormattableString.Invariant($"video, {info.Width} x {info.Height} as reported (model code {info.Model.Code} isn't in the table)");
        var framebuffer = FormattableString.Invariant($"write-through, {info.FramebufferWidth} x {info.FramebufferHeight} framebuffer");
        if (info.Turned)
            return FormattableString.Invariant($"{framebuffer}, turned (drawn at the reported {info.Width} x {info.Height})");
        if ((info.ResolutionX, info.ResolutionY) != (info.Width, info.Height))
            return FormattableString.Invariant($"{framebuffer}, not turned: on platform {info.Platform} a reported size that isn't the framebuffer's turn takes the framebuffer's, as 1.x did (reported {info.ResolutionX} x {info.ResolutionY})");
        return framebuffer;
    }

    /// <summary>The backlight byte for a brightness of 0–100: PanelLink version 1 maps it to 25–100.</summary>
    public static byte BrightnessByte(int brightness, byte panelLinkVersion)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(brightness, 0);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(brightness, 100);
        return panelLinkVersion == 1 ? (byte)(brightness / 100.0 * 75 + 25) : (byte)brightness;
    }

    /// <summary>
    /// The message that starts the stream (PanelLink version 1: LegacyCommand1). Write-through starts with the same type 5
    /// tag on every platform, as 1.x started it on the i.MX6 panels (platforms 1 and 2); other platforms taking it is
    /// the reporter's word in issue 187, not yet seen on one.
    /// </summary>
    public static byte[] StartStream(BeadaPanelInfo info) =>
        PanelLink(info.PanelLinkVersion == 1 ? PanelLinkType.LegacyCommand1 : PanelLinkType.StartMediaStream,
            Encoding.ASCII.GetBytes(FormatString(info)));

    /// <summary>The JPEG stream's format string (Panel-Link Rev 1.0 p. 7, table 2-5): no size fields.</summary>
    public const string JpegFormat = "image/jpeg";

    /// <summary>The quality frames are encoded at: within 7 % of q75's rate on a BeadaPanel 8, and safest for thin text.</summary>
    public const int JpegQuality = 90;

    /// <summary>
    /// Whether <see cref="PanelEncoding.Auto"/> streams JPEG to a panel. Nothing documents which panels decode it (no
    /// format list or capability bit in the info reply, Status-Link Rev 1.3 p. 7), so only where it has been seen to work:
    /// platform 5 (T113) with PanelLink 2 or later (PanelLink 1 takes the legacy tags, not type 5). Everything else: raw.
    /// </summary>
    public static bool TakesJpeg(BeadaPanelInfo info) => info.Platform == 5 && info.PanelLinkVersion >= 2;

    /// <summary>Whether a session with <paramref name="encoding"/> starts a JPEG stream on this panel.</summary>
    public static bool StreamsJpeg(PanelEncoding encoding, BeadaPanelInfo info) => encoding switch
    {
        PanelEncoding.Jpeg => true,
        PanelEncoding.Raw => false,
        _ => TakesJpeg(info),
    };

    /// <summary>The JPEG stream's start: type 5 with <see cref="JpegFormat"/>, on any PanelLink version.</summary>
    public static byte[] StartJpegStream() => PanelLink(PanelLinkType.StartMediaStream, Encoding.ASCII.GetBytes(JpegFormat));

    /// <summary>The JPEG stream's end: type 6, as the start was type 5.</summary>
    public static byte[] EndJpegStream() => PanelLink(PanelLinkType.EndMediaStream);

    /// <summary>The message that ends the stream (PanelLink version 1: LegacyCommand2).</summary>
    public static byte[] EndStream(BeadaPanelInfo info) =>
        PanelLink(info.PanelLinkVersion == 1 ? PanelLinkType.LegacyCommand2 : PanelLinkType.EndMediaStream);
}

