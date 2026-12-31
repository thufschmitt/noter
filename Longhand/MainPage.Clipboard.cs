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
/// Your own ink, circled with the lasso when it takes no part of a layout, is moved by dragging inside its frame, and the clipboard:
/// it is copied (Ctrl+C), cut (Ctrl+X) or deleted (Delete), in Windows' own ink format, so it pastes into other ink apps too. Ctrl+V pastes ink from the clipboard as new
/// writing (left selected), or the clipboard's text as a typed note, as if typed in the box. The model can copy text too
/// (<see cref="ClipboardTool"/>).
/// </summary>
public sealed partial class MainPage
{
    /// <summary>A drag of the selected strokes: how far they are now from where they were.</summary>
    sealed class InkDrag
    {
        public required Pointer Pointer;
        public required Point Start;
        public required List<uint> Ids;
        public required HitRect Box;
        public bool Moved;
        public double Dx, Dy;
    }

    /// <summary>The dashed frame round the selected strokes, and what takes hold of them: everything inside it (nothing is seen of it).</summary>
    Rectangle _inkFrame = null!, _inkGrab = null!;
    bool _inkSelected;
    InkDrag? _inkDrag;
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
        if (_inkSelected) ShowToast("Selected: drag to move, Ctrl+C copies, Ctrl+X cuts, Delete deletes.", 2.5);
        return _inkSelected;
    }

    void ClearInkSelection()
    {
        if (!_inkSelected) return;
        AbortInkDrag();
        foreach (var s in Strokes.GetStrokes()) s.Selected = false;
        _inkSelected = false;
        UpdateInkFrame();
    }

    void BuildInkFrame()
    {
        _inkFrame = new Rectangle { Stroke = _claudeInk, StrokeThickness = 1.5, StrokeDashArray = new DoubleCollection { 6, 5 }, IsHitTestVisible = false, Visibility = Visibility.Collapsed };
        _inkGrab = new Rectangle { Fill = new SolidColorBrush(Windows.UI.Colors.Transparent), Visibility = Visibility.Collapsed, ManipulationMode = ManipulationModes.None };
        _inkGrab.PointerEntered += (_, e) => Safe(() => UpdateInkEnabled(e.GetCurrentPoint(Sheet)));
        _inkGrab.PointerExited += (_, _) => Safe(InkBack);
        _inkGrab.PointerPressed += (_, e) => Safe(() => BeginInkDrag(e));
        _inkGrab.PointerMoved += (_, e) => Safe(() => MoveInkDrag(e));
        _inkGrab.PointerReleased += (_, e) => Safe(() => EndInkDrag(e, cancelled: false));
        _inkGrab.PointerCanceled += (_, e) => Safe(() => { EndInkDrag(e, cancelled: true); InkBack(); });
        _inkGrab.PointerCaptureLost += (_, e) => Safe(() => { EndInkDrag(e, cancelled: true); InkBack(); });
    }

    void UpdateInkFrame()
    {
        var selected = SelectedInk();
        _inkSelected = selected.Length > 0;
        _inkFrame.Visibility = _inkGrab.Visibility = _inkSelected ? Visibility.Visible : Visibility.Collapsed;
        if (!_inkSelected)
        {
            InkBack(); // the pointer may have been over the frame, with writing switched off
            return;
        }
        var box = Box(selected);
        PlaceAt(_inkFrame, box.X - 8, box.Y - 8, box.Width + 16, box.Height + 16);
        PlaceAt(_inkGrab, box.X - 8, box.Y - 8, box.Width + 16, box.Height + 16);
    }

    // ---------- dragging the selected ink ----------

    void BeginInkDrag(PointerRoutedEventArgs e)
    {
        // Only a plain press grabs, as for the parts of a layout.
        var props = e.GetCurrentPoint(Sheet).Properties;
        if (!props.IsLeftButtonPressed || props.IsRightButtonPressed || props.IsBarrelButtonPressed || props.IsEraser || _erasing)
        {
            ClearInkSelection(); // which gives this place back to the lasso and the eraser
            return;
        }
        if (_drag is not null || _inkDrag is not null) return;
        var selected = SelectedInk();
        if (selected.Length == 0) return;
        var box = Box(selected);
        _inkGrab.CapturePointer(e.Pointer);
        _inkDrag = new InkDrag
        {
            Pointer = e.Pointer,
            Start = e.GetCurrentPoint(Sheet).Position,
            Ids = selected.Select(s => s.Id).ToList(),
            Box = new HitRect(box.Left, box.Top, box.Right, box.Bottom),
        };
        e.Handled = true;
    }

    /// <summary>The strokes follow the pointer; the page hears how far they went once they are let go.</summary>
    void MoveInkDrag(PointerRoutedEventArgs e)
    {
        if (_inkDrag is not { } d || e.Pointer.PointerId != d.Pointer.PointerId) return;
        e.Handled = true;
        var p = e.GetCurrentPoint(Sheet).Position;
        double x = p.X - d.Start.X, y = p.Y - d.Start.Y;
        d.Moved |= double.Hypot(x, y) > 4;
        if (!d.Moved) return;
        var (dx, dy) = LayoutHit.KeepOnSheet(d.Box, x, y, _sheetWidth);
        MoveInk(d.Ids, dx - d.Dx, dy - d.Dy);
        (d.Dx, d.Dy) = (dx, dy);
    }

    void EndInkDrag(PointerRoutedEventArgs e, bool cancelled)
    {
        if (_inkDrag is not { } d || e.Pointer.PointerId != d.Pointer.PointerId) return;
        e.Handled = true;
        if (cancelled)
        {
            AbortInkDrag();
            return;
        }
        _inkDrag = null; // before the capture goes, which would cancel it
        _inkGrab.ReleasePointerCapture(d.Pointer);
        _session.StrokesMoved(d.Ids, d.Dx, d.Dy);
    }

    /// <summary>Puts the strokes back where the drag took them from.</summary>
    void AbortInkDrag()
    {
        if (_inkDrag is not { } d) return;
        _inkDrag = null;
        _inkGrab.ReleasePointerCapture(d.Pointer);
        if (d.Dx != 0 || d.Dy != 0) MoveInk(d.Ids, -d.Dx, -d.Dy);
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
        AbortInkDrag();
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
