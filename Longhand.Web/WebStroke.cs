using System;
using System.Linq;
using System.Text.Json.Serialization;
using Longhand.Services;

namespace Longhand.Web;

/// <summary>
/// A stroke as the browser drew it: points on the page, as [x, y] pairs, and the pen: its colour by name (see <see cref="Pens"/>),
/// its width, and whether it is a highlighter. A stroke saved before there were pens has none of them: plain ink, regular width.
/// </summary>
public sealed class WebStroke
{
    public const int MaxPoints = 20000;

    public uint Id { get; set; }
    public double[][] Pts { get; set; } = Array.Empty<double[]>();
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Pen { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public double? W { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public bool Hl { get; set; }

    [JsonIgnore] public double Width => W ?? (Hl ? Pens.HighlighterWidth : Pens.RegularWidth);
    /// <summary>Half the pen's width, so a stroke's extent matches what is seen.</summary>
    [JsonIgnore] double Half => Width / 2;
    [JsonIgnore] public double Top => Pts.Min(p => p[1]) - Half;
    [JsonIgnore] public double Bottom => Pts.Max(p => p[1]) + Half;

    public void Move(double dx, double dy)
    {
        foreach (var p in Pts)
        {
            p[0] += dx;
            p[1] += dy;
        }
    }

    /// <summary>False for anything a browser shouldn't send: no points, too many, numbers that aren't finite, or a pen there isn't.</summary>
    public bool IsValid() => Id != 0 && Pts.Length is > 0 and <= MaxPoints && Pts.All(p => p is { Length: 2 } && double.IsFinite(p[0]) && double.IsFinite(p[1]))
        && (Pen is null || Pens.IsColor(Pen, Hl)) && (W is null || (double.IsFinite(W.Value) && W.Value is >= 0.5 and <= 20));

    public WebStroke Copy() => new() { Id = Id, Pts = Pts.Select(p => new[] { p[0], p[1] }).ToArray(), Pen = Pen, W = W, Hl = Hl };
}
