using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace Longhand.Services;

/// <summary>
/// The pens the user writes with: a colour and a width each, or a highlighter. A stroke keeps its colour as a name, not a value,
/// so it follows the theme the way the plain ink always has: "red" is one red on a light page and a lighter one on a dark page.
/// None of the colours is the blue the model writes in, so the user's ink and the model's replies never look alike.
/// </summary>
public static class Pens
{
    public const string Ink = "ink";
    public const double RegularWidth = 2.4, HighlighterWidth = 14;
    /// <summary>How see-through a highlighter is drawn, over the paper and under the ink.</summary>
    public const double HighlighterOpacity = 0.45;

    /// <summary>Pen colours, in the order the picker shows them. The layout palette's colours, so a red pen is a layout's red.</summary>
    public static readonly IReadOnlyList<string> PenColors = new[] { Ink, "red", "green", "purple", "orange" };
    public static readonly IReadOnlyList<string> HighlighterColors = new[] { "yellow", "green", "pink", "orange" };
    public static readonly IReadOnlyList<(string Name, double Width)> Sizes = new[] { ("fine", 1.6), ("regular", RegularWidth), ("bold", 3.6), ("marker", 5.5) };

    static readonly (string Light, string Dark) InkValue = ("#22262C", "#E6E8EC");
    static readonly IReadOnlyDictionary<string, (string Light, string Dark)> Highlights = new Dictionary<string, (string, string)>
    {
        ["yellow"] = ("#FFE14D", "#B39B12"),
        ["green"] = ("#8EE08E", "#3E8F4A"),
        ["pink"] = ("#FFA3C8", "#A84874"),
        ["orange"] = ("#FFBE73", "#B0651F"),
    };

    public static bool IsColor(string? name, bool highlighter) =>
        name is not null && (highlighter ? HighlighterColors : PenColors).Contains(name);

    /// <summary>A known colour name, or the default (ink, or a yellow highlighter) for anything else.</summary>
    public static string ColorOrDefault(string? name, bool highlighter) => IsColor(name, highlighter) ? name! : highlighter ? HighlighterColors[0] : Ink;

    /// <summary>The colour as shown on a light or a dark page, as #rrggbb.</summary>
    public static string Value(string? name, bool highlighter, bool dark)
    {
        name = ColorOrDefault(name, highlighter);
        var pair = highlighter ? Highlights[name] : name == Ink ? InkValue : Layout.Palette[name];
        return dark ? pair.Dark : pair.Light;
    }

    /// <summary>
    /// The colour in the picture the model reads, which is drawn on white. The newest ink is at full strength (the plain ink in
    /// black); ink written earlier is faded towards white (the plain ink in grey), so new marks over it read as annotations.
    /// </summary>
    public static string SnapshotValue(string? name, bool highlighter, bool earlier)
    {
        name = ColorOrDefault(name, highlighter);
        if (!highlighter && name == Ink) return earlier ? "#8C9098" : "#000000";
        var light = Value(name, highlighter, dark: false);
        return earlier ? Mix(light, 0.5) : light;
    }

    /// <summary>The colour name of a stroke given its colour value in either theme; the default when it is none of them (ink pasted from another app).</summary>
    public static string NameOf(byte r, byte g, byte b, bool highlighter)
    {
        var hex = $"#{r:X2}{g:X2}{b:X2}";
        foreach (var name in highlighter ? HighlighterColors : PenColors)
            if (string.Equals(Value(name, highlighter, false), hex, StringComparison.OrdinalIgnoreCase) || string.Equals(Value(name, highlighter, true), hex, StringComparison.OrdinalIgnoreCase))
                return name;
        return ColorOrDefault(null, highlighter);
    }

    /// <summary>The nearest width the picker offers (strokes keep any width; the picker shows the closest).</summary>
    public static string SizeName(double width) => Sizes.OrderBy(s => Math.Abs(s.Width - width)).First().Name;
    public static double Width(string? size)
    {
        foreach (var s in Sizes) if (s.Name == size) return s.Width;
        return RegularWidth;
    }

    public static (byte R, byte G, byte B) Rgb(string hex)
    {
        int n = int.Parse(hex.AsSpan(1), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        return ((byte)(n >> 16), (byte)(n >> 8), (byte)n);
    }

    static string Mix(string hex, double towardsWhite)
    {
        var (r, g, b) = Rgb(hex);
        byte M(byte c) => (byte)Math.Round(c + (255 - c) * towardsWhite, MidpointRounding.AwayFromZero); // as JavaScript rounds
        return $"#{M(r):X2}{M(g):X2}{M(b):X2}";
    }
}

/// <summary>One of the pens in the tray: its colour and width, or a highlighter (whose width is fixed).</summary>
public sealed record PenSlot(string Color, string Size, bool Highlighter)
{
    public double Width => Highlighter ? Pens.HighlighterWidth : Pens.Width(Size);

    /// <summary>The tray's pens until the user changes them: ink, red and purple, and a yellow highlighter.</summary>
    public static IReadOnlyList<PenSlot> Defaults { get; } = new[]
    {
        new PenSlot(Pens.Ink, "regular", false), new PenSlot("red", "regular", false), new PenSlot("purple", "regular", false), new PenSlot("yellow", "regular", true),
    };

    /// <summary>The pens as saved: "ink/regular,red/bold,purple/fine,hl:yellow".</summary>
    public static string Format(IEnumerable<PenSlot> slots) =>
        string.Join(",", slots.Select(s => s.Highlighter ? "hl:" + s.Color : s.Color + "/" + s.Size));

    /// <summary>Saved pens back; anything missing or not understood is the default pen in that place.</summary>
    public static IReadOnlyList<PenSlot> Parse(string? saved)
    {
        var parts = (saved ?? "").Split(',');
        var slots = new List<PenSlot>();
        for (int i = 0; i < Defaults.Count; i++)
        {
            var d = Defaults[i];
            var part = i < parts.Length ? parts[i].Trim() : "";
            if (d.Highlighter)
                slots.Add(part.StartsWith("hl:", StringComparison.Ordinal) && Pens.IsColor(part[3..], true) ? d with { Color = part[3..] } : d);
            else
            {
                var bits = part.Split('/');
                slots.Add(bits.Length == 2 && Pens.IsColor(bits[0], false) && Pens.Sizes.Any(s => s.Name == bits[1]) ? d with { Color = bits[0], Size = bits[1] } : d);
            }
        }
        return slots;
    }
}
