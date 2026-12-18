using System.Diagnostics;
using System.Runtime.InteropServices.WindowsRuntime;
using Clipsy.Localization;
using Clipsy.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;

namespace Clipsy.Views.Settings;

public sealed partial class SettingsWindow
{
    private readonly Stopwatch _simulation = new();
    private DispatcherTimer? _previewTimer;

    private void ConnectInputPreview()
    {
        var gradient = InputCanvas.Background;
        InputBackground.SelectionChanged += (_, _) => InputCanvas.Background = InputBackground.SelectedIndex switch
        {
            0 => new SolidColorBrush(Microsoft.UI.Colors.Black),
            1 => new SolidColorBrush(Microsoft.UI.Colors.White),
            _ => gradient
        };
        foreach (var button in new Microsoft.UI.Xaml.Controls.Primitives.ToggleButton[]
            { InputRecordSwitch, InputKeys, InputHold, InputClicks, InputDirection, InputDelta, InputSpeed })
            button.Click += (_, _) => InputChanged();
        foreach (var slider in new[] { InputScale, InputOpacity, InputDuration, InputHistory })
            slider.ValueChanged += (_, _) => InputChanged();
        InputStyle.SelectionChanged += (_, _) => MarkChanged();
        InputPosition.SelectionChanged += (_, _) => MarkChanged();
    }

    private void InputChanged()
    {
        if (_loading) return;
        MarkChanged();
        RenderInputPreview();
    }

    private void LoadInputOptions(InputOptions o)
    {
        StopInputPreview();
        InputRecordSwitch.IsChecked = o.Enabled;
        InputKeys.IsChecked = o.Keys;
        InputHold.IsChecked = o.Hold;
        InputClicks.IsChecked = o.Clicks;
        InputDirection.IsChecked = o.Direction;
        InputDelta.IsChecked = o.Delta;
        InputSpeed.IsChecked = o.Speed;
        InputScale.Value = o.Scale;
        InputOpacity.Value = o.Opacity;
        InputDuration.Value = o.Duration;
        InputHistory.Value = o.History;
        InputStyle.SelectedIndex = o.Style;
        InputPosition.SelectedIndex = o.Corner;
        if (PaneDebug.Visibility == Visibility.Visible) RenderInputPreview();
    }

    private InputOptions ReadInputOptions() => new(InputRecordSwitch.IsChecked == true, InputKeys.IsChecked == true,
        InputHold.IsChecked == true, InputClicks.IsChecked == true, InputDirection.IsChecked == true,
        InputDelta.IsChecked == true, InputSpeed.IsChecked == true, (int)InputScale.Value,
        (int)InputOpacity.Value, Math.Round(InputDuration.Value, 1), (int)InputHistory.Value,
        InputStyle.SelectedIndex, InputPosition.SelectedIndex);

    private void ToggleInputPreview(object sender, RoutedEventArgs e)
    {
        if (_simulation.IsRunning) StopInputPreview();
        else
        {
            if (_previewTimer == null)
            {
                _previewTimer = new() { Interval = TimeSpan.FromMilliseconds(50) };
                _previewTimer.Tick += (_, _) => RenderInputPreview();
            }
            _simulation.Restart();
            _previewTimer.Start();
            InputPlayLabel.Text = Strings.Get("InputStop");
            InputPlayIcon.Glyph = "\uE71A";
        }
        RenderInputPreview();
    }

    private void StopInputPreview()
    {
        if (!_simulation.IsRunning) return;
        _previewTimer?.Stop();
        _simulation.Reset();
        InputPlayLabel.Text = Strings.Get("InputPlay");
        InputPlayIcon.Glyph = "\uE768";
    }

    private void RenderInputPreview()
    {
        var o = ReadInputOptions() with { Style = 0, Corner = 0 };
        long t = _simulation.IsRunning ? _simulation.ElapsedMilliseconds : 1140;
        long cycle = 2400 + (long)(o.Duration * 1000);
        long now = t % cycle;
        var sample = new InputHistory(o);
        void Press(int key, string label, int start, int end)
        {
            if (now >= start) sample.Key(key, label, true, start);
            if (now >= end) sample.Key(key, label, false, end);
        }
        if (o.Clicks) Press(256, Strings.Get("InputMouse1"), 0, 150);
        else if (o.Keys) Press(65, "A", 0, 150);
        if (o.Keys)
        {
            Press(32, "Space", 350, 2150);
            if (now >= 1000) sample.Key(17, "Ctrl", true, 1000);
            Press(67, "C", 1000, 1180);
            if (now >= 1180) sample.Key(17, "Ctrl", false, 1180);
        }
        sample.Move((int)(25 * Math.Sin(t * .003)), (int)(18 * Math.Cos(t * .005)));
        var image = InputPainter.Draw(o, sample.Snapshot(now, 50));
        InputPrivacy.Visibility = o.Enabled && o.Keys ? Visibility.Visible : Visibility.Collapsed;
        InputCanvas.Height = Math.Max(210, 32 + 151 * o.Scale / 100d);
        if (image.Width == 0) { InputImage.Source = null; return; }
        var bitmap = new WriteableBitmap(image.Width, image.Height);
        using (var stream = bitmap.PixelBuffer.AsStream()) stream.Write(image.Pixels);
        bitmap.Invalidate();
        InputImage.Width = image.Width;
        InputImage.Height = image.Height;
        InputImage.Source = bitmap;
    }
}
