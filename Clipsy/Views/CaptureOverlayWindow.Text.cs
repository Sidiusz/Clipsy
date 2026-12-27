using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Clipsy.Drawing;
using Clipsy.Services;
using Windows.Foundation;
using Windows.System;
using Windows.UI;
using Point = Windows.Foundation.Point;

namespace Clipsy.Views;

public sealed partial class CaptureOverlayWindow
{
    // ---------- Text entry ----------

    // Padding inside the active TextBox. Extracted so StartTextEntry and
    // CommitText agree on the visual offset between the box and the glyph.
    private static readonly Thickness TextEntryPadding = new(4, 2, 4, 2);

    private bool _draggingActiveText;
    private Point _dragStartPointer;
    private Point _dragStartAnchor;
    private double _textEntryLeft;

    private void StartTextEntry(Point pos)
    {
        // Commit any prior entry before opening a new one.
        if (_activeTextBox != null) CommitText();

        var family = new Microsoft.UI.Xaml.Media.FontFamily(_drawing.Settings.TextFont);
        var (glyphW, glyphH) = MeasureText("A", _drawing.Settings.TextSize, family);
        TextTools.Visibility = Visibility.Visible;
        TextTools.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));

        var tb = new TextBox
        {
            MinWidth = TextTools.DesiredSize.Width,
            Width = TextTools.DesiredSize.Width,
            AcceptsReturn = true,
            // Constrain the inner viewport to the full line width measured in ResizeTextEntry.
            // NoWrap retains the old scroll extent when a right-aligned line shrinks.
            TextWrapping = TextWrapping.Wrap,
            Background = new SolidColorBrush(Color.FromArgb(160, 0, 0, 0)),
            Foreground = new SolidColorBrush(_drawing.Settings.Color),
            BorderBrush = new SolidColorBrush(_drawing.Settings.Color),
            BorderThickness = new Thickness(1),
            FontFamily = family,
            FontSize = _drawing.Settings.TextSize,
            // Committed text renders SemiBold; match it so text doesn't jump on commit.
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            Padding = TextEntryPadding,
        };
        // Scoped styles override the app-global font pinned on the inner text host.
        InstallScopedFont(tb, family);
        _activeTextBox = tb;
        var alignment = SettingsService.Instance.Settings.LastTextAlignment;
        // Place the first glyph under the cursor even when restoring center or right alignment.
        _textEntryLeft = TextElement.AlignedLeft(pos.X - glyphW / 2 - TextEntryPadding.Left,
            glyphW + TextEntryPadding.Left + TextEntryPadding.Right, tb.MinWidth, alignment);
        Canvas.SetTop(tb, pos.Y - glyphH / 2 - TextEntryPadding.Top);
        DrawingCanvas.Children.Add(tb);
        tb.SizeChanged += (_, _) => { if (_activeTextBox == tb) PositionTextTools(tb); };
        SetTextAlignment(tb, alignment);
        _liveFontApplied = false;
        tb.LostFocus += (_, _) =>
        {
            // A late LostFocus from a previous box must not commit (and discard) the new one;
            // dragging the handle also moves focus off the box.
            if (_activeTextBox != tb || _draggingActiveText) return;
            CommitText();
        };
        tb.PreviewKeyDown += (_, ke) =>
        {
            if (_activeTextBox != tb) return;
            var hotkeys = SettingsService.Instance.Settings;
            if (ke.Key == VirtualKey.Escape)
            {
                ke.Handled = true;
                CancelText();
            }
            else if (HotkeyService.MatchesBinding(hotkeys.HotkeyApplyText, ke.Key))
            {
                ke.Handled = true;
                CommitText();
            }
            else if (HotkeyService.MatchesBinding(hotkeys.HotkeyNewLine, ke.Key))
            {
                ke.Handled = true;
                InsertLineBreak(tb);
            }
            else if (ke.Key == VirtualKey.Enter)
            {
                // A remapped Enter must not trigger the TextBox's built-in newline.
                ke.Handled = true;
            }
        };
        // TextChanged can arrive a frame after WinUI has scrolled to the new caret.
        tb.TextChanging += OnActiveTextBoxTextChanging;
        // The built-in clear (X) button scales with font size and sits off-screen
        // when text overflows; hide it once the template is realized.
        tb.Loaded += (_, _) => HideTextBoxClearButton(tb);
        // Eat pointer events so RootGrid handlers don't re-trigger StartToolPress
        // when the user clicks inside the active text box.
        tb.PointerPressed += (_, ev) => ev.Handled = true;
        tb.PointerReleased += (_, ev) => ev.Handled = true;
        DrawingCanvas.IsHitTestVisible = true;

        tb.Focus(FocusState.Programmatic);
        // The inner text view is realized on focus; re-apply the font once it exists.
        DispatcherQueue.TryEnqueue(() => ReapplyLiveFont(tb));
    }

    private static void InsertLineBreak(TextBox box)
    {
        int start = box.SelectionStart;
        box.SelectedText = "\r";
        box.Select(start + 1, 0);
    }

    private bool _liveFontApplied;

    // WinUI 3 doesn't inherit FontFamily into the TextBox's inner text host.
    private static void InstallScopedFont(TextBox tb, Microsoft.UI.Xaml.Media.FontFamily fam)
    {
        try
        {
            var rd = new ResourceDictionary();
            void Add(System.Type t, Microsoft.UI.Xaml.DependencyProperty prop)
            {
                var st = new Style(t);
                st.Setters.Add(new Setter(prop, fam));
                rd.Add(t, st);
            }
            Add(typeof(TextBlock), TextBlock.FontFamilyProperty);
            Add(typeof(ContentPresenter), ContentPresenter.FontFamilyProperty);
            tb.Resources = rd;
        }
        catch { /* keep inherited */ }
    }

    private void ReapplyLiveFont(TextBox tb)
    {
        try
        {
            var fam = new Microsoft.UI.Xaml.Media.FontFamily(_drawing.Settings.TextFont);
            tb.FontFamily = fam;
            ApplyFontToDescendants(tb, fam);
            _liveFontApplied = true;
        }
        catch { /* keep inherited */ }
    }

    private static void ApplyFontToDescendants(Microsoft.UI.Xaml.DependencyObject root, Microsoft.UI.Xaml.Media.FontFamily fam)
    {
        int count = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            var child = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChild(root, i);
            if (child is TextBlock tbk) tbk.FontFamily = fam;
            else if (child is ContentPresenter cp) cp.FontFamily = fam;
            else if (child is Control ctl) ctl.FontFamily = fam;
            ApplyFontToDescendants(child, fam);
        }
    }

    private void OnTextAlignmentClick(object sender, RoutedEventArgs e)
    {
        if (_activeTextBox is not { } tb || sender is not ToggleButton button) return;
        SetTextAlignment(tb, button == TextAlignCenter ? TextAlignment.Center :
            button == TextAlignRight ? TextAlignment.Right : TextAlignment.Left);
    }

    private void SetTextAlignment(TextBox tb, TextAlignment alignment)
    {
        TextAlignLeft.IsChecked = alignment == TextAlignment.Left;
        TextAlignCenter.IsChecked = alignment == TextAlignment.Center;
        TextAlignRight.IsChecked = alignment == TextAlignment.Right;
        tb.TextAlignment = alignment;
        if (tb.Width > tb.MinWidth) ResizeTextEntry(tb);
        else PositionTextEntry(tb);
    }

    private void ResizeTextEntry(TextBox tb)
    {
        var text = tb.Text.ReplaceLineEndings("\n");
        var (textWidth, textHeight) = MeasureText(text, tb.FontSize, tb.FontFamily);
        if (text.Contains('\t'))
            textWidth = Math.Max(textWidth, MeasureTabbedLines(text, tb));
        double required = textWidth + tb.Padding.Left + tb.Padding.Right
            + tb.BorderThickness.Left + tb.BorderThickness.Right;
        double width = TextElement.EditorWidth(tb.MinWidth, required, tb.TextAlignment,
            tb.XamlRoot?.RasterizationScale ?? 1);
        // Only explicit line breaks should change the height, even while the previous width is in use.
        double height = Math.Max(32, Math.Ceiling(textHeight) + tb.Padding.Top + tb.Padding.Bottom
            + tb.BorderThickness.Top + tb.BorderThickness.Bottom);
        tb.MinHeight = tb.MaxHeight = height;
        if (tb.Width != width) tb.Width = width;
        PositionTextEntry(tb);
    }

    private void PositionTextEntry(TextBox tb)
    {
        // Only the width beyond the original field changes sides when switching alignment.
        Canvas.SetLeft(tb, TextElement.AlignedLeft(_textEntryLeft, tb.MinWidth, tb.Width, tb.TextAlignment));
        PositionTextTools(tb);
    }

    private static double MeasureTabbedLines(string text, TextBox tb)
    {
        // The editor uses half-inch tab stops. TextBlock's font-dependent stops can be narrower.
        const double tabStep = 48;
        double widest = 0;
        foreach (string line in text.Split('\n'))
        {
            if (!line.Contains('\t')) continue;
            double end = 0;
            foreach (string part in line.Split('\t'))
            {
                end += MeasureText(part, tb.FontSize, tb.FontFamily).w;
                widest = Math.Max(widest, end);
                end = (Math.Floor(end / tabStep) + 1) * tabStep;
            }
        }
        return widest + 1; // Leave room for the caret.
    }

    private void PositionTextTools(TextBox tb)
    {
        double top = Canvas.GetTop(tb);
        var size = TextTools.DesiredSize;
        Canvas.SetLeft(TextTools, Math.Clamp(_textEntryLeft, 0, Math.Max(0, RootGrid.ActualWidth - size.Width)));
        Canvas.SetTop(TextTools, top >= size.Height + 4 ? top - size.Height - 4 : top + tb.ActualHeight + 4);
    }

    private void OnDragHandlePressed(object sender, PointerRoutedEventArgs e)
    {
        if (_activeTextBox == null || sender is not UIElement el) return;
        _draggingActiveText = true;
        _dragStartPointer = e.GetCurrentPoint(DrawingCanvas).Position;
        _dragStartAnchor = new Point(_textEntryLeft, Canvas.GetTop(_activeTextBox));
        el.CapturePointer(e.Pointer);
        e.Handled = true;
    }

    private void OnDragHandleMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!_draggingActiveText || _activeTextBox == null) return;
        var p = e.GetCurrentPoint(DrawingCanvas).Position;
        _textEntryLeft = _dragStartAnchor.X + p.X - _dragStartPointer.X;
        Canvas.SetTop(_activeTextBox, _dragStartAnchor.Y + p.Y - _dragStartPointer.Y);
        PositionTextEntry(_activeTextBox);
        e.Handled = true;
    }

    private void OnDragHandleReleased(object sender, PointerRoutedEventArgs e)
    {
        if (sender is UIElement el) el.ReleasePointerCaptures();
        _draggingActiveText = false;
        // Return focus to the textbox so the user can keep typing without
        // an extra click.
        _activeTextBox?.Focus(FocusState.Programmatic);
        e.Handled = true;
    }

    private void OnActiveTextBoxTextChanging(TextBox sender, TextBoxTextChangingEventArgs e)
    {
        if (_activeTextBox == null || !ReferenceEquals(sender, _activeTextBox)) return;
        // First keystroke realizes the text view; force the picked font onto it.
        if (!_liveFontApplied) ReapplyLiveFont(_activeTextBox);
        ResizeTextEntry(_activeTextBox);
    }

    private static (double w, double h) MeasureText(string text, double size, Microsoft.UI.Xaml.Media.FontFamily family)
    {
        var probe = new TextBlock
        {
            Text = text,
            FontSize = size,
            FontFamily = family,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
        };
        probe.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        return (probe.DesiredSize.Width, probe.DesiredSize.Height);
    }

    private static void HideTextBoxClearButton(Microsoft.UI.Xaml.DependencyObject root)
    {
        int count = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            var child = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChild(root, i);
            if (child is Button b && b.Name == "DeleteButton")
            {
                // Remove from the tree: a plain Collapse is overridden by the
                // TextBox's own visual states when text is entered.
                if (Microsoft.UI.Xaml.Media.VisualTreeHelper.GetParent(b) is Panel p)
                    p.Children.Remove(b);
                else
                {
                    b.Visibility = Visibility.Collapsed;
                    b.Width = 0;
                }
                return;
            }
            HideTextBoxClearButton(child);
        }
    }

    private void CommitText()
    {
        if (_activeTextBox == null) return;
        var text = _activeTextBox.Text.ReplaceLineEndings("\n");
        var alignment = _activeTextBox.TextAlignment;
        // Preserve the visible alignment even for text shorter than the editor's minimum width.
        double left = Canvas.GetLeft(_activeTextBox) + TextEntryPadding.Left;
        double width = _activeTextBox.Width - TextEntryPadding.Left - TextEntryPadding.Right;
        double y = Canvas.GetTop(_activeTextBox) + TextEntryPadding.Top;
        var family = _activeTextBox.FontFamily;
        CancelText();
        if (string.IsNullOrWhiteSpace(text)) return;
        var (textWidth, textHeight) = MeasureText(text, _drawing.Settings.TextSize, family);
        _drawing.Add(new TextElement
        {
            Position = new Point(TextElement.AlignedLeft(left, width, textWidth, alignment), y),
            Alignment = alignment,
            Text = text,
            FontSize = _drawing.Settings.TextSize,
            FontFamily = _drawing.Settings.TextFont,
            MeasuredSize = new Size(textWidth, textHeight),
            Color = _drawing.Settings.Color,
        });
        var service = SettingsService.Instance;
        if (service.Settings.LastTextAlignment != alignment)
        {
            service.Settings.LastTextAlignment = alignment;
            service.SaveState();
        }
    }

    private void CancelText()
    {
        if (_activeTextBox == null) return;
        var tb = _activeTextBox;
        _activeTextBox = null;
        tb.TextChanging -= OnActiveTextBoxTextChanging;
        DrawingCanvas.Children.Remove(tb);
        TextTools.Visibility = Visibility.Collapsed;
        _draggingActiveText = false;
        DrawingCanvas.IsHitTestVisible = false;
    }
}
