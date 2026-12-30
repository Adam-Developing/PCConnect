using System.Globalization;
using System.IO.Packaging;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace PCConnect.Companion.Views;

public partial class ColourPickerButton : UserControl
{
    public static readonly DependencyProperty ColourHexProperty =
        DependencyProperty.Register(
            nameof(ColourHex),
            typeof(string),
            typeof(ColourPickerButton),
            new FrameworkPropertyMetadata("#2563EB", FrameworkPropertyMetadataOptions.BindsTwoWayByDefault, OnColourHexChanged));

    public static readonly DependencyProperty IsCustomSelectedProperty =
        DependencyProperty.Register(
            nameof(IsCustomSelected),
            typeof(bool),
            typeof(ColourPickerButton),
            new PropertyMetadata(false));

    public static readonly DependencyProperty PickerTitleProperty =
        DependencyProperty.Register(
            nameof(PickerTitle),
            typeof(string),
            typeof(ColourPickerButton),
            new PropertyMetadata("Custom colour"));

    public static readonly DependencyProperty ActiveColourBrushProperty =
        DependencyProperty.Register(
            nameof(ActiveColourBrush),
            typeof(Brush),
            typeof(ColourPickerButton),
            new PropertyMetadata(Brushes.DodgerBlue));

    private double _hue = 220;
    private double _sat = 0.85;
    private double _val = 0.92;
    private bool _isUpdatingInternally;
    private bool _isDraggingSatVal;
    private bool _isDraggingHue;
    private string _colourOnOpen = "#2563EB";
    private DateTime _popupClosedAt = DateTime.MinValue;

    internal TextBox HexBox => HexInput;

    public string ColourHex
    {
        get => (string)GetValue(ColourHexProperty);
        set => SetValue(ColourHexProperty, value);
    }

    public bool IsCustomSelected
    {
        get => (bool)GetValue(IsCustomSelectedProperty);
        set => SetValue(IsCustomSelectedProperty, value);
    }

    public string PickerTitle
    {
        get => (string)GetValue(PickerTitleProperty);
        set => SetValue(PickerTitleProperty, value);
    }

    public Brush ActiveColourBrush
    {
        get => (Brush)GetValue(ActiveColourBrushProperty);
        private set => SetValue(ActiveColourBrushProperty, value);
    }

    public ColourPickerButton()
    {
        if (Application.Current is null)
        {
            _ = PackUriHelper.UriSchemePack;
            Resources.MergedDictionaries.Add(new ResourceDictionary
            {
                Source = new Uri("pack://application:,,,/PCConnect.Companion;component/Resources/Theme.xaml", UriKind.Absolute),
            });
        }

        InitializeComponent();
        SyncFromHex(ColourHex, updateHexInput: true);
    }

    private static void OnColourHexChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is ColourPickerButton picker && !picker._isUpdatingInternally)
        {
            picker.SyncFromHex(e.NewValue as string, updateHexInput: !picker.HexInput.IsKeyboardFocusWithin);
        }
    }

    private void SyncFromHex(string? hex, bool updateHexInput)
    {
        if (!TryParseHex(hex, out var color))
        {
            color = Color.FromRgb(0x25, 0x63, 0xEB);
        }

        var (h, s, v) = ColorToHsv(color);
        if (s > 0.001)
        {
            _hue = h;
        }
        _sat = s;
        _val = v;

        UpdateVisuals(color, updateHexInput);
    }

    private void PushFromHsv(bool updateHexInput)
    {
        var color = HsvToColor(_hue, _sat, _val);
        var hex = FormatHex(color);

        _isUpdatingInternally = true;
        try
        {
            ColourHex = hex;
        }
        finally
        {
            _isUpdatingInternally = false;
        }

        UpdateVisuals(color, updateHexInput);
    }

    private void UpdateVisuals(Color color, bool updateHexInput)
    {
        var currentBrush = CreateFrozenBrush(color);
        ActiveColourBrush = currentBrush;

        if (PreviewChip is not null)
        {
            PreviewChip.Background = currentBrush;
        }

        var pureHue = HsvToColor(_hue, 1.0, 1.0);
        var pureHueBrush = CreateFrozenBrush(pureHue);

        if (HueBaseLayer is not null)
        {
            HueBaseLayer.Background = pureHueBrush;
        }

        if (HueThumb is not null)
        {
            HueThumb.Background = pureHueBrush;
            var hueWidth = HueCanvas.ActualWidth > 1 ? HueCanvas.ActualWidth : HueCanvas.Width;
            var hueX = Math.Clamp(_hue / 360.0, 0.0, 1.0) * hueWidth;
            Canvas.SetLeft(HueThumb, hueX - (HueThumb.Width / 2.0));
        }

        if (SatValThumb is not null)
        {
            var svWidth = SatValCanvas.ActualWidth > 1 ? SatValCanvas.ActualWidth : SatValCanvas.Width;
            var svHeight = SatValCanvas.ActualHeight > 1 ? SatValCanvas.ActualHeight : SatValCanvas.Height;
            var svX = Math.Clamp(_sat, 0.0, 1.0) * svWidth;
            var svY = Math.Clamp(1.0 - _val, 0.0, 1.0) * svHeight;
            Canvas.SetLeft(SatValThumb, svX - (SatValThumb.Width / 2.0));
            Canvas.SetTop(SatValThumb, svY - (SatValThumb.Height / 2.0));
        }

        if (updateHexInput && HexInput is not null)
        {
            var formatted = FormatHex(color);
            if (!string.Equals(HexInput.Text, formatted, StringComparison.OrdinalIgnoreCase))
            {
                _isUpdatingInternally = true;
                try
                {
                    HexInput.Text = formatted;
                }
                finally
                {
                    _isUpdatingInternally = false;
                }
            }
        }
    }

    // ── Trigger & Popup Lifecycle ────────────────────────────────────────────

    private void OnTriggerClick(object sender, RoutedEventArgs e)
    {
        if (PickerPopup.IsOpen)
        {
            PickerPopup.IsOpen = false;
            return;
        }

        if ((DateTime.UtcNow - _popupClosedAt).TotalMilliseconds < 180)
        {
            return;
        }

        _colourOnOpen = TryParseHex(ColourHex, out var initial) ? FormatHex(initial) : "#2563EB";
        SyncFromHex(_colourOnOpen, updateHexInput: true);
        PickerPopup.IsOpen = true;
    }

    private void OnPopupClosed(object? sender, EventArgs e)
    {
        _popupClosedAt = DateTime.UtcNow;
        _isDraggingSatVal = false;
        _isDraggingHue = false;
    }

    private void OnPopupPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            RevertAndClose();
            e.Handled = true;
        }
    }

    private void OnCancelClick(object sender, RoutedEventArgs e) => RevertAndClose();

    private void OnDoneClick(object sender, RoutedEventArgs e)
    {
        CommitHexInput();
        PickerPopup.IsOpen = false;
    }

    private void RevertAndClose()
    {
        _isUpdatingInternally = true;
        try
        {
            ColourHex = _colourOnOpen;
        }
        finally
        {
            _isUpdatingInternally = false;
        }

        SyncFromHex(_colourOnOpen, updateHexInput: true);
        PickerPopup.IsOpen = false;
    }

    // ── Saturation / Brightness Canvas ───────────────────────────────────────

    private void OnSatValMouseDown(object sender, MouseButtonEventArgs e)
    {
        _isDraggingSatVal = true;
        SatValCanvas.CaptureMouse();
        UpdateSatValFromPoint(e.GetPosition(SatValCanvas));
        e.Handled = true;
    }

    private void OnSatValMouseMove(object sender, MouseEventArgs e)
    {
        if (!_isDraggingSatVal) return;
        UpdateSatValFromPoint(e.GetPosition(SatValCanvas));
    }

    private void OnSatValMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (!_isDraggingSatVal) return;
        _isDraggingSatVal = false;
        if (SatValCanvas.IsMouseCaptured)
        {
            SatValCanvas.ReleaseMouseCapture();
        }
        UpdateSatValFromPoint(e.GetPosition(SatValCanvas));
        e.Handled = true;
    }

    private void OnSatValLostCapture(object sender, MouseEventArgs e) => _isDraggingSatVal = false;

    private void UpdateSatValFromPoint(Point pt)
    {
        var w = SatValCanvas.ActualWidth > 1 ? SatValCanvas.ActualWidth : SatValCanvas.Width;
        var h = SatValCanvas.ActualHeight > 1 ? SatValCanvas.ActualHeight : SatValCanvas.Height;
        _sat = Math.Clamp(pt.X / w, 0.0, 1.0);
        _val = Math.Clamp(1.0 - (pt.Y / h), 0.0, 1.0);
        PushFromHsv(updateHexInput: true);
    }

    // ── Hue Slider ───────────────────────────────────────────────────────────

    private void OnHueMouseDown(object sender, MouseButtonEventArgs e)
    {
        _isDraggingHue = true;
        HueCanvas.CaptureMouse();
        UpdateHueFromPoint(e.GetPosition(HueCanvas));
        e.Handled = true;
    }

    private void OnHueMouseMove(object sender, MouseEventArgs e)
    {
        if (!_isDraggingHue) return;
        UpdateHueFromPoint(e.GetPosition(HueCanvas));
    }

    private void OnHueMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (!_isDraggingHue) return;
        _isDraggingHue = false;
        if (HueCanvas.IsMouseCaptured)
        {
            HueCanvas.ReleaseMouseCapture();
        }
        UpdateHueFromPoint(e.GetPosition(HueCanvas));
        e.Handled = true;
    }

    private void OnHueLostCapture(object sender, MouseEventArgs e) => _isDraggingHue = false;

    private void UpdateHueFromPoint(Point pt)
    {
        var w = HueCanvas.ActualWidth > 1 ? HueCanvas.ActualWidth : HueCanvas.Width;
        _hue = Math.Clamp(pt.X / w, 0.0, 1.0) * 359.99;
        PushFromHsv(updateHexInput: true);
    }

    // ── Quick Swatches & Hex Input ───────────────────────────────────────────

    private void OnQuickSwatchClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string hex } && TryParseHex(hex, out var color))
        {
            var normalized = FormatHex(color);
            _isUpdatingInternally = true;
            try
            {
                ColourHex = normalized;
            }
            finally
            {
                _isUpdatingInternally = false;
            }

            SyncFromHex(normalized, updateHexInput: true);
        }
    }

    private void OnHexTextChanged(object sender, TextChangedEventArgs e)
    {
        if (_isUpdatingInternally || HexInput is null)
        {
            return;
        }

        if (TryParseHex(HexInput.Text, out var color))
        {
            var normalized = FormatHex(color);
            var (h, s, v) = ColorToHsv(color);
            if (s > 0.001)
            {
                _hue = h;
            }
            _sat = s;
            _val = v;

            _isUpdatingInternally = true;
            try
            {
                ColourHex = normalized;
            }
            finally
            {
                _isUpdatingInternally = false;
            }

            UpdateVisuals(color, updateHexInput: false);
        }
    }

    private void OnHexLostFocus(object sender, RoutedEventArgs e) => CommitHexInput();

    private void OnHexPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            CommitHexInput();
            PickerPopup.IsOpen = false;
            e.Handled = true;
        }
    }

    private void CommitHexInput()
    {
        if (HexInput is null) return;
        if (TryParseHex(HexInput.Text, out var color))
        {
            var normalized = FormatHex(color);
            _isUpdatingInternally = true;
            try
            {
                ColourHex = normalized;
            }
            finally
            {
                _isUpdatingInternally = false;
            }
            SyncFromHex(normalized, updateHexInput: true);
        }
        else
        {
            SyncFromHex(ColourHex, updateHexInput: true);
        }
    }

    // ── Colour Math Helpers ──────────────────────────────────────────────────

    internal static string FormatHex(Color c) =>
        $"#{c.R:X2}{c.G:X2}{c.B:X2}";

    internal static bool TryParseHex(string? text, out Color color)
    {
        color = default;
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        var trimmed = text.Trim();
        if (trimmed.StartsWith('#'))
        {
            trimmed = trimmed[1..];
        }

        if (trimmed.Length == 3)
        {
            if (byte.TryParse($"{trimmed[0]}{trimmed[0]}", NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var r3) &&
                byte.TryParse($"{trimmed[1]}{trimmed[1]}", NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var g3) &&
                byte.TryParse($"{trimmed[2]}{trimmed[2]}", NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var b3))
            {
                color = Color.FromRgb(r3, g3, b3);
                return true;
            }
            return false;
        }

        if (trimmed.Length == 6)
        {
            if (byte.TryParse(trimmed[0..2], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var r6) &&
                byte.TryParse(trimmed[2..4], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var g6) &&
                byte.TryParse(trimmed[4..6], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var b6))
            {
                color = Color.FromRgb(r6, g6, b6);
                return true;
            }
        }

        return false;
    }

    internal static (double H, double S, double V) ColorToHsv(Color c)
    {
        var r = c.R / 255.0;
        var g = c.G / 255.0;
        var b = c.B / 255.0;

        var max = Math.Max(r, Math.Max(g, b));
        var min = Math.Min(r, Math.Min(g, b));
        var delta = max - min;

        double h = 0;
        if (delta > 1e-6)
        {
            if (Math.Abs(max - r) < 1e-6)
            {
                h = 60.0 * (((g - b) / delta) % 6.0);
            }
            else if (Math.Abs(max - g) < 1e-6)
            {
                h = 60.0 * (((b - r) / delta) + 2.0);
            }
            else
            {
                h = 60.0 * (((r - g) / delta) + 4.0);
            }
        }

        if (h < 0) h += 360.0;
        var s = max < 1e-6 ? 0.0 : delta / max;
        return (h, s, max);
    }

    internal static Color HsvToColor(double h, double s, double v)
    {
        var hh = ((h % 360.0) + 360.0) % 360.0;
        var ss = Math.Clamp(s, 0.0, 1.0);
        var vv = Math.Clamp(v, 0.0, 1.0);

        var c = vv * ss;
        var x = c * (1.0 - Math.Abs(((hh / 60.0) % 2.0) - 1.0));
        var m = vv - c;

        var (r1, g1, b1) = hh switch
        {
            < 60 => (c, x, 0.0),
            < 120 => (x, c, 0.0),
            < 180 => (0.0, c, x),
            < 240 => (0.0, x, c),
            < 300 => (x, 0.0, c),
            _ => (c, 0.0, x),
        };

        return Color.FromRgb(
            (byte)Math.Clamp(Math.Round((r1 + m) * 255.0), 0, 255),
            (byte)Math.Clamp(Math.Round((g1 + m) * 255.0), 0, 255),
            (byte)Math.Clamp(Math.Round((b1 + m) * 255.0), 0, 255));
    }

    private static SolidColorBrush CreateFrozenBrush(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }
}
