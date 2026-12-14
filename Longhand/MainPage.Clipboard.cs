using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Longhand.Services;
using Windows.ApplicationModel.DataTransfer;
using Windows.Foundation;
using Windows.UI.Core;
using Windows.UI.Input.Inking;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Input;
using Windows.UI.Xaml.Media;
using Windows.UI.Xaml.Shapes;

namespace Longhand;

/// <summary>
/// The clipboard: your own ink, circled with the lasso when it takes no part of a layout, is copied (Ctrl+C), cut (Ctrl+X) or
/// deleted (Delete), in Windows' own ink format, so it pastes into other ink apps too. Ctrl+V pastes ink from the clipboard as new
/// writing (left selected), or the clipboard's text as a typed note, as if typed in the box. The model can copy text too
/// (<see cref="ClipboardTool"/>).
/// </summary>
public sealed partial class MainPage
{
    Rectangle? _inkFrame;
    bool _inkSelected;
    // Where the ink copied last was, and how many times it has been pasted, so each paste lands beside the one before.
    Rect? _copiedFrom;
    int _pastes;

    InkStroke[] SelectedInk() => Strokes.GetStrokes().Where(s => s.Selected).ToArray();

    /// <summary>Selects the strokes the lasso encloses. False when it took none.</summary>
    bool SelectInk(IReadOnlyList<Point> loop)
    {
        foreach (var s in Strokes.GetStrokes()) s.Selected = false;
        Strokes.SelectWithPolyLine(loop);
        _inkSelected = SelectedInk().Length > 0;
        UpdateInkFrame();
        if (_inkSelected) ShowToast("Selected: Ctrl+C copies, Ctrl+X cuts, Delete deletes.", 2.5);
        return _inkSelected;
    }

    void ClearInkSelection()
    {
        if (!_inkSelected) return;
        foreach (var s in Strokes.GetStrokes()) s.Selected = false;
        _inkSelected = false;
        UpdateInkFrame();
    }

    void UpdateInkFrame()
    {
        if (_inkFrame is null)
        {
            _inkFrame = new Rectangle { Stroke = _claudeInk, StrokeThickness = 1.5, StrokeDashArray = new DoubleCollection { 6, 5 }, IsHitTestVisible = false };
            EditLayer.Children.Add(_inkFrame);
        }
        var selected = SelectedInk();
        _inkSelected = selected.Length > 0;
        _inkFrame.Visibility = _inkSelected ? Visibility.Visible : Visibility.Collapsed;
        if (!_inkSelected) return;
        var box = Box(selected);
        Canvas.SetLeft(_inkFrame, box.X - 8);
        Canvas.SetTop(_inkFrame, box.Y - 8);
        _inkFrame.Width = box.Width + 16;
        _inkFrame.Height = box.Height + 16;
    }

    static Rect Box(IEnumerable<InkStroke> strokes)
    {
        Rect? all = null;
        foreach (var s in strokes)
        {
            var r = s.BoundingRect;
            if (all is { } a) { a.Union(r); all = a; }
            else all = r;
        }
        return all ?? Rect.Empty;
    }

    void CopyInk(bool cut)
    {
        var selected = SelectedInk();
        if (selected.Length == 0) return;
        Strokes.CopySelectedToClipboard();
        _copiedFrom = Box(selected);
        // A cut pastes back where it was; a copy beside its original.
        _pastes = cut ? -1 : 0;
        if (cut) DeleteInk();
        else ShowToast("Copied.", 1.5);
    }

    void DeleteInk()
    {
        var selected = SelectedInk();
        if (selected.Length == 0) return;
        var ids = selected.Select(s => s.Id).ToList();
        var restore = selected.Select(s => s.Clone()).ToList();
        Strokes.DeleteSelected();
        _inkSelected = false;
        UpdateInkFrame();
        _session.StrokesErased(ids, restore);
    }

    /// <summary>Ink on the clipboard is pasted as new writing; otherwise text becomes a typed note.</summary>
    async Task PasteAsync()
    {
        if (Strokes.CanPasteFromClipboard())
        {
            var before = Strokes.GetStrokes().Select(s => s.Id).ToHashSet();
            double zoom = Scroller.ZoomFactor, viewTop = Scroller.VerticalOffset / zoom, viewBottom = viewTop + Scroller.ViewportHeight / zoom;
            Point at;
            if (_copiedFrom is { } from && from.Y >= viewTop + 20 && from.Y + from.Height <= viewBottom - 100)
            {
                _pastes++;
                at = new Point(from.X + 24 * _pastes, from.Y + 24 * _pastes);
            }
            else at = new Point(MarginX, viewTop + 140);
            foreach (var s in Strokes.GetStrokes()) s.Selected = false;
            Strokes.PasteFromClipboard(at);
            var added = Strokes.GetStrokes().Where(s => !before.Contains(s.Id)).ToList();
            if (added.Count == 0) return;
            foreach (var s in added) s.Selected = true;
            ClearSelection();
            UpdateInkFrame();
            _session.StrokesCollected(added.Select(s => s.Id).ToList());
            return;
        }
        var content = Clipboard.GetContent();
        if (content.Contains(StandardDataFormats.Text))
        {
            var text = (await content.GetTextAsync()).Trim();
            if (text.Length > 0)
            {
                await _session.TypeAsync(text.Length > PageLayout.MaxTyped ? text[..PageLayout.MaxTyped] : text);
                return;
            }
        }
        ShowToast("Only text and ink can be pasted on the page.");
    }

    /// <summary>Puts text the model asked for on the clipboard, on the UI thread; says what happened, for the model.</summary>
    async Task<string> CopyForModelAsync(string text, CancellationToken ct)
    {
        string result = "";
        await Dispatcher.RunAsync(CoreDispatcherPriority.Normal, () =>
        {
            try
            {
                var package = new DataPackage { RequestedOperation = DataPackageOperation.Copy };
                package.SetText(text);
                Clipboard.SetContent(package);
                // Kept after the app closes, so it can still be pasted then.
                Clipboard.Flush();
                result = "Copied to the clipboard.";
                ShowToast("Copied to the clipboard.", 2);
            }
            catch (Exception ex)
            {
                // Windows only lets the app in front use the clipboard.
                result = "Not copied: Windows refused (" + ex.Message.Trim() + "). The user can try again with Longhand in front.";
            }
        });
        return result;
    }

    void OnClipboardKeyDown(CoreWindow sender, KeyEventArgs args) => Safe(() =>
    {
        if (AppKind.IsCalendar || FocusManager.GetFocusedElement() is TextBox or PasswordBox or RichEditBox or ComboBox or ListViewBase) return;
        bool control = sender.GetKeyState(Windows.System.VirtualKey.Control).HasFlag(CoreVirtualKeyStates.Down);
        switch (args.VirtualKey)
        {
            case Windows.System.VirtualKey.C when control && _inkSelected:
                args.Handled = true;
                CopyInk(cut: false);
                break;
            case Windows.System.VirtualKey.X when control && _inkSelected:
                args.Handled = true;
                CopyInk(cut: true);
                break;
            case Windows.System.VirtualKey.V when control:
                args.Handled = true;
                Guard(PasteAsync);
                break;
            case Windows.System.VirtualKey.Delete or Windows.System.VirtualKey.Back when _inkSelected && !control:
                args.Handled = true;
                DeleteInk();
                break;
            case Windows.System.VirtualKey.Escape when _inkSelected:
                args.Handled = true;
                ClearInkSelection();
                break;
        }
    });
}
