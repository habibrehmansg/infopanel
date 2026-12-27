using System;
using System.Buffers.Binary;
using System.Text;

namespace InfoPanel.Panels.BeadaPanel;

/// <summary>Why an info reply was refused.</summary>
public enum BeadaPanelInfoError
{
    None,
    /// <summary>Fewer than 100 bytes.</summary>
    Short,
    /// <summary>No <c>STATUS-LINK</c> at byte 0.</summary>
    Header,
    /// <summary>Not a GetPanelInfo reply (byte 12).</summary>
    Type,
    /// <summary>
    /// A reported size of zero pixels across or down (refused before any framebuffer stands in for it; on platforms 1
    /// and 2 a model in the table takes its framebuffer's size for any size but the framebuffer's turn (a 0 included),
    /// as in 1.x), or a reported size the
    /// panel is driven at (on the video path) over <see cref="BeadaPanelInfo.MaxReportedSize"/> either way.
    /// </summary>
    NoSize,
}

/// <summary>A panel's answer to GetPanelInfo.</summary>
public sealed record BeadaPanelInfo(
    ushort Firmware,
    byte PanelLinkVersion,
    byte StatusLinkVersion,
    byte Platform,
    BeadaPanelModel Model,
    string Serial,
    int ResolutionX,
    int ResolutionY,
    uint StorageKb,
    byte MaxBrightness,
    byte CurrentBrightness)
{
    /// <summary>
    /// The most pixels across or down a panel on the video path may report (the API's cap on a model's size): a model the
    /// table doesn't list, or a listed one reporting an <see cref="OddSize"/>.
    /// </summary>
    public const int MaxReportedSize = 16384;

    /// <summary>
    /// Write-through mode: the model is in the table, whatever the platform, and its reported size is its framebuffer's
    /// or that size turned (not <see cref="OddSize"/>). Raw frames go straight into its framebuffer (<c>image/x-raw</c>
    /// at the table's size); any other panel streams on the video path at the reported size.
    /// </summary>
    public bool WriteThrough => Model.Listed && !OddSize;

    /// <summary>
    /// A model in the table, off platforms 1 and 2, reporting a size that is neither its framebuffer's nor that size
    /// turned: no write-through at all. It is driven as before write-through (the video path's start tag, raw or JPEG,
    /// the probe and the devices list, all at the reported size), and its session says in the log that the reported
    /// size doesn't match the table, so write-through is off. Platforms 1 and 2 take the table's size for any size but
    /// the framebuffer's turn (a 0 included), as in 1.x. (Whether a panel ever reports such a size, and what it would
    /// mean, is an open question.)
    /// </summary>
    public bool OddSize => Model.Listed && Platform is not (1 or 2)
        && (ResolutionX, ResolutionY) != (Model.Width, Model.Height)
        && (ResolutionX, ResolutionY) != (Model.Height, Model.Width);

    /// <summary>
    /// Whether each raw frame, drawn at the reported size, is turned a quarter into the framebuffer
    /// (<see cref="BeadaPanelProtocol.TurnIntoFramebuffer"/>): write-through, a framebuffer that isn't square, and the
    /// reported size exactly the framebuffer's turned, on every platform. On platforms 1 and 2 (the i.MX6 panels) any
    /// other reported size (a 0 included) keeps 1.x's rule: the framebuffer's size, unturned.
    /// </summary>
    public bool Turned => WriteThrough && Model.Width != Model.Height
        && ResolutionX == Model.Height && ResolutionY == Model.Width;

    /// <summary>
    /// The panel's width in pixels, at rotation 0: what a frame is drawn at, raw or JPEG, and the size the panel answers.
    /// The reported one on the video path and when <see cref="Turned"/>; else the framebuffer's.
    /// </summary>
    public int Width => !WriteThrough || Turned ? ResolutionX : Model.Width;

    /// <summary>The panel's height in pixels, at rotation 0 (<see cref="Width"/>).</summary>
    public int Height => !WriteThrough || Turned ? ResolutionY : Model.Height;

    /// <summary>The width of what the raw stream writes: the framebuffer's when write-through, else <see cref="Width"/>.</summary>
    public int FramebufferWidth => WriteThrough ? Model.Width : Width;

    /// <summary>The height of what the raw stream writes (<see cref="FramebufferWidth"/>).</summary>
    public int FramebufferHeight => WriteThrough ? Model.Height : Height;

    /// <summary>
    /// Parses a GetPanelInfo reply: at least 100 bytes, <c>STATUS-LINK</c> at 0, type 1 at 12, the payload from 20.
    /// Null, with the <paramref name="error"/> and the <paramref name="modelCode"/> read (when it got that far), otherwise;
    /// a reported size of no width or height is refused too (but on platforms 1 and 2 for a model in the table, which
    /// takes its framebuffer's size, as in 1.x), and a stream over <see cref="MaxReportedSize"/> either way. Any model
    /// code is taken: one the table doesn't list is an <see cref="BeadaPanelModel.Unlisted"/> model.
    /// </summary>
    public static BeadaPanelInfo? Parse(ReadOnlySpan<byte> reply, out BeadaPanelInfoError error, out byte modelCode)
    {
        modelCode = 0;
        if (reply.Length < BeadaPanelProtocol.InfoLength)
        {
            error = BeadaPanelInfoError.Short;
            return null;
        }
        if (!reply[..11].SequenceEqual("STATUS-LINK"u8))
        {
            error = BeadaPanelInfoError.Header;
            return null;
        }
        if (reply[12] != (byte)StatusLinkType.GetPanelInfo)
        {
            error = BeadaPanelInfoError.Type;
            return null;
        }
        var payload = reply.Slice(20, 80);
        modelCode = payload[5];
        var model = BeadaPanelModel.ByCode(modelCode) ?? BeadaPanelModel.Unlisted(modelCode);
        var info = new BeadaPanelInfo(
            Firmware: BinaryPrimitives.ReadUInt16LittleEndian(payload),
            PanelLinkVersion: payload[2],
            StatusLinkVersion: payload[3],
            Platform: payload[4],
            Model: model,
            Serial: SerialOf(payload.Slice(6, 64)),
            ResolutionX: BinaryPrimitives.ReadUInt16LittleEndian(payload[70..]),
            ResolutionY: BinaryPrimitives.ReadUInt16LittleEndian(payload[72..]),
            StorageKb: BinaryPrimitives.ReadUInt32LittleEndian(payload[74..]),
            MaxBrightness: payload[78],
            CurrentBrightness: payload[79]);
        // A reported 0 off platforms 1 and 2 is an odd size, so it is the size here and is refused: the framebuffer's size
        // never stands in for it.
        if (info.Width <= 0 || info.Height <= 0 || info.Width > MaxReportedSize || info.Height > MaxReportedSize)
        {
            error = BeadaPanelInfoError.NoSize;
            return null;
        }
        error = BeadaPanelInfoError.None;
        return info;
    }

    /// <summary>1.4's rule: ASCII, NULs then white space trimmed from both ends, empty unless letters and digits only.</summary>
    private static string SerialOf(ReadOnlySpan<byte> bytes)
    {
        var text = Encoding.ASCII.GetString(bytes).Trim('\0').Trim();
        foreach (var c in text)
            if (!char.IsAsciiLetterOrDigit(c))
                return "";
        return text;
    }
}
