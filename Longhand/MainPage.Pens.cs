using System;
using System.Collections.Generic;
using Longhand.Services;
using Windows.Foundation;
using Windows.UI;
using Windows.UI.Input.Inking;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Automation;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Controls.Primitives;
using Windows.UI.Xaml.Media;
using Windows.UI.Xaml.Shapes;

namespace Longhand;

// The pens: three pens and a highlighter in the tray. Tap one to write with it; tap the one in use again to change its colour and
// width (a highlighter only its colour). A stroke keeps its colour as Windows Ink saves it; the colour's name is found from that
// value (see Pens.NameOf), so a red stroke is redrawn in the other theme's red when the theme changes.
public sealed partial class MainPage
{
    const string PensKey = "Pens", PenKey = "Pen";
    List<PenSlot> _pens = new(PenSlot.Defaults);
    int _penIndex;
    bool _erasing;
    readonly List<ToggleButton> _penButtons = new();
    Flyout? _penFlyout;

    static readonly Dictionary<string, string> ColorNames = new()
    {
        ["ink"] = "Ink", ["red"] = "Red", ["green"] = "Green", ["purple"] = "Purple", ["orange"] = "Orange", ["yellow"] = "Yellow", ["pink"] = "Pink",
    };

    static string PenLabel(PenSlot p) =>
        ColorNames[p.Color] + (p.Highlighter ? " highlighter" : " pen, " + p.Size);

    bool Dark => ActualTheme == ElementTheme.Dark;

    static Color ColorOf(string hex)
    {
        var (r, g, b) = Pens.Rgb(hex);
        return Color.FromArgb(255, r, g, b);
    }

    void LoadPens()
    {
        var settings = Windows.Storage.ApplicationData.Current.LocalSettings.Values;
        _pens = new List<PenSlot>(PenSlot.Parse(settings[PensKey] as string));
        _penIndex = settings[PenKey] is int i && i >= 0 && i < _pens.Count ? i : 0;
        BuildPenButtons();
    }

    void SavePens()
    {
        var settings = Windows.Storage.ApplicationData.Current.LocalSettings.Values;
        settings[PensKey] = PenSlot.Format(_pens);
        settings[PenKey] = _penIndex;
    }

    void BuildPenButtons()
    {
        PenSlots.Children.Clear();
        _penButtons.Clear();
        for (int i = 0; i < _pens.Count; i++)
        {
            int index = i;
            var button = new ToggleButton { Style = (Style)Resources["ToolToggle"] };
            button.Click += (_, _) => PenSlot_Click(index);
            _penButtons.Add(button);
            PenSlots.Children.Add(button);
        }
        UpdatePenButtons();
    }

    /// <summary>Each pen in its colour, with a bar as thick as it writes; the one in use is pressed (unless erasing).</summary>
    void UpdatePenButtons()
    {
        for (int i = 0; i < _penButtons.Count; i++)
        {
            var p = _pens[i];
            var color = ColorOf(Pens.Value(p.Color, p.Highlighter, Dark));
            var icon = new FontIcon
            {
                Glyph = p.Highlighter ? "" : "",
                FontSize = 18,
                Foreground = new SolidColorBrush(p.Highlighter ? (Dark ? Color.FromArgb(255, 0xE6, 0xC8, 0x4A) : Color.FromArgb(255, 0x9C, 0x7F, 0x00)) : color),
            };
            var bar = new Rectangle
            {
                Width = 16, Height = Math.Max(2, Math.Round(p.Highlighter ? 6 : p.Width)), RadiusX = 1.5, RadiusY = 1.5,
                Fill = new SolidColorBrush(color), VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(0, 0, 0, 4),
            };
            var content = new Grid { Width = 40, Height = 40 };
            icon.Margin = new Thickness(0, 0, 0, 6);
            content.Children.Add(icon);
            content.Children.Add(bar);
            var button = _penButtons[i];
            bool on = i == _penIndex && !_erasing;
            button.Content = content;
            button.IsChecked = on;
            ToolTipService.SetToolTip(button, PenLabel(p) + (on ? ". Tap again to change it." : ""));
            AutomationProperties.SetName(button, PenLabel(p));
        }
    }

    void PenSlot_Click(int index)
    {
        if (index == _penIndex && !_erasing)
        {
            UpdatePenButtons(); // a toggle button unchecks itself on a tap: the pen in use stays pressed
            ShowPenFlyout();
            return;
        }
        _penIndex = index;
        SavePens();
        SetErasing(false);
    }

    /// <summary>The colours (and for a pen, the widths) of the pen in use, above its button.</summary>
    void ShowPenFlyout()
    {
        var p = _pens[_penIndex];
        var panel = new StackPanel { Spacing = 10 };
        var colors = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        foreach (var name in p.Highlighter ? Pens.HighlighterColors : Pens.PenColors)
        {
            var color = ColorOf(Pens.Value(name, p.Highlighter, Dark));
            bool on = name == p.Color;
            var swatch = new Button
            {
                Width = 40, Height = 40, Padding = new Thickness(0), CornerRadius = new CornerRadius(20),
                Background = new SolidColorBrush(color),
                BorderBrush = on ? _uiText : new SolidColorBrush(Color.FromArgb(0x1F, 0, 0, 0)),
                BorderThickness = new Thickness(on ? 3 : 1),
            };
            ToolTipService.SetToolTip(swatch, ColorNames[name]);
            AutomationProperties.SetName(swatch, ColorNames[name] + (on ? ", chosen" : ""));
            swatch.Click += (_, _) => ChangePen(p with { Color = name });
            colors.Children.Add(swatch);
        }
        panel.Children.Add(colors);
        if (!p.Highlighter)
        {
            var sizes = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            foreach (var (name, width) in Pens.Sizes)
            {
                bool on = name == p.Size;
                var size = new Button
                {
                    Width = 52, Height = 40, Padding = new Thickness(0), CornerRadius = new CornerRadius(10),
                    Background = on ? _trayLine : new SolidColorBrush(Colors.Transparent),
                    BorderBrush = on ? _uiText : _trayLine, BorderThickness = new Thickness(1),
                    Content = new Ellipse { Width = width * 3, Height = width * 3, Fill = new SolidColorBrush(ColorOf(Pens.Value(p.Color, false, Dark))) },
                };
                ToolTipService.SetToolTip(size, char.ToUpperInvariant(name[0]) + name[1..]);
                AutomationProperties.SetName(size, name + (on ? ", chosen" : ""));
                size.Click += (_, _) => ChangePen(p with { Size = name });
                sizes.Children.Add(size);
            }
            panel.Children.Add(sizes);
        }
        _penFlyout?.Hide();
        _penFlyout = new Flyout { Content = panel, Placement = FlyoutPlacementMode.Top };
        _penFlyout.ShowAt(_penButtons[_penIndex]);
    }

    void ChangePen(PenSlot pen)
    {
        _pens[_penIndex] = pen;
        SavePens();
        UpdatePenButtons();
        UpdatePenAttributes();
        ShowPenFlyout();
    }

    /// <summary>What the next stroke is drawn with: the pen in use, in this theme's colour.</summary>
    void UpdatePenAttributes()
    {
        var p = _pens[_penIndex];
        Ink.InkPresenter.UpdateDefaultDrawingAttributes(new InkDrawingAttributes
        {
            Color = ColorOf(Pens.Value(p.Color, p.Highlighter, Dark)),
            Size = new Size(p.Width, p.Width),
            FitToCurve = true,
            IgnorePressure = p.Highlighter,
            PenTip = PenTipShape.Circle,
            DrawAsHighlighter = p.Highlighter,
        });
    }

    /// <summary>A stroke redrawn in this theme's value of its colour.</summary>
    void Recolor(InkStroke stroke)
    {
        var a = stroke.DrawingAttributes;
        var name = Pens.NameOf(a.Color.R, a.Color.G, a.Color.B, a.DrawAsHighlighter);
        var color = ColorOf(Pens.Value(name, a.DrawAsHighlighter, Dark));
        if (a.Color == color) return;
        a.Color = color;
        stroke.DrawingAttributes = a;
    }
}
