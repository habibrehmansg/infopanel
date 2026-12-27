using System;
using System.Collections.Generic;
using System.Linq;

namespace InfoPanel.Panels.BeadaPanel;

/// <summary>
/// A BeadaPanel model: the code its info reply carries, its id (<c>6C</c>), and its framebuffer's size, which a
/// write-through stream uses (0 × 0 for a model the table doesn't list). Names and physical sizes are the client's.
/// </summary>
public sealed record BeadaPanelModel(byte Code, string Id, int Width, int Height)
{
    /// <summary>The model's name in InfoPanel 1.x (<c>Model6C</c>): 1.4's model enum's name, which 1.4 stored with each panel.</summary>
    public string V1Model => "Model" + Id;

    /// <summary>Whether the table lists the model, so its framebuffer's size is known and it streams write-through.</summary>
    public bool Listed => ByCode(Code) == this;

    /// <summary>
    /// The 21 models InfoPanel 1.4 knows. Code 1 has no entry: a panel reporting it, or any code not here, is an
    /// <see cref="Unlisted"/> model.
    /// </summary>
    public static IReadOnlyList<BeadaPanelModel> All { get; } =
    [
        new(17, "2", 480, 480),
        new(18, "2W", 480, 480),
        new(3, "3", 320, 480),
        new(4, "4", 480, 800),
        new(13, "3C", 480, 320),
        new(14, "4C", 800, 480),
        new(10, "5C", 800, 480),
        new(0, "5", 800, 480),
        new(11, "5T", 800, 480),
        new(20, "5S", 480, 854),
        new(2, "6", 480, 1280),
        new(15, "6C", 1280, 480),
        new(16, "6S", 1280, 480),
        new(12, "7C", 800, 480),
        new(19, "7S", 1280, 400),
        new(21, "8", 480, 1920),
        new(24, "Y", 480, 1920),
        new(22, "11", 440, 1920),
        new(25, "X", 440, 1920),
        new(23, "9", 462, 1920),
        new(26, "Z", 462, 1920),
    ];

    private static readonly Dictionary<byte, BeadaPanelModel> ByCodes = All.ToDictionary(m => m.Code);

    /// <summary>The model with <paramref name="code"/>, or null.</summary>
    public static BeadaPanelModel? ByCode(byte code) => ByCodes.GetValueOrDefault(code);

    /// <summary>
    /// A model the table doesn't list: its id <c>code-{n}</c>, the code in decimal (never a bare number, which could pass
    /// for a model's id such as <c>11</c>), and no framebuffer. It streams on the video path at the size it reports.
    /// </summary>
    public static BeadaPanelModel Unlisted(byte code) => new(code, FormattableString.Invariant($"code-{code}"), 0, 0);
}
