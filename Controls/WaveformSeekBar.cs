using System;
using System.Globalization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;

namespace SpotLite.Controls;

/// <summary>
/// SoundCloud-style interactive waveform visualizer &amp; seek bar:
/// - Deterministic per-track waveform peaks with classic SoundCloud top/bottom reflection
/// - Dynamic theme AccentBrush for played bars, subtle frosted white for unplayed bars
/// - Subtle live beat bounce near the playhead driven by real-time audio RMS level
/// - Hover scrub highlight + floating timestamp preview pill
/// - Smooth mouse-captured click &amp; drag scrubbing
/// </summary>
public sealed class WaveformSeekBar : FrameworkElement
{
    public static readonly DependencyProperty ValueProperty = DependencyProperty.Register(
        nameof(Value), typeof(double), typeof(WaveformSeekBar),
        new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsRender, OnValueChanged));

    public static readonly DependencyProperty AccentBrushProperty = DependencyProperty.Register(
        nameof(AccentBrush), typeof(Brush), typeof(WaveformSeekBar),
        new FrameworkPropertyMetadata(new SolidColorBrush(Color.FromRgb(255, 95, 162)), FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty BarCountProperty = DependencyProperty.Register(
        nameof(BarCount), typeof(int), typeof(WaveformSeekBar),
        new FrameworkPropertyMetadata(72, FrameworkPropertyMetadataOptions.AffectsRender, OnBarCountChanged));

    public double Value
    {
        get => (double)GetValue(ValueProperty);
        set => SetValue(ValueProperty, Math.Clamp(value, 0.0, 100.0));
    }

    public Brush AccentBrush
    {
        get => (Brush)GetValue(AccentBrushProperty);
        set => SetValue(AccentBrushProperty, value);
    }

    public int BarCount
    {
        get => (int)GetValue(BarCountProperty);
        set => SetValue(BarCountProperty, Math.Clamp(value, 24, 140));
    }

    public bool IsScrubbing { get; private set; }
    public TimeSpan TotalDuration { get; set; } = TimeSpan.Zero;

    public event EventHandler<double>? ScrubPreview;
    public event EventHandler<double>? SeekCommitted;

    private float[] _peaks = Array.Empty<float>();
    private float _liveLevel;
    private double _animPhase;
    private bool _isPlaying;
    private bool _isHovering;
    private double _hoverPct;
    private double _hoverX;

    private static readonly SolidColorBrush UnplayedTopBrush = Freeze(new SolidColorBrush(Color.FromArgb(82, 232, 238, 248)));
    private static readonly SolidColorBrush UnplayedBotBrush = Freeze(new SolidColorBrush(Color.FromArgb(34, 232, 238, 248)));
    private static readonly SolidColorBrush HoverTintBrush = Freeze(new SolidColorBrush(Color.FromArgb(140, 255, 255, 255)));
    private static readonly SolidColorBrush PillBgBrush = Freeze(new SolidColorBrush(Color.FromArgb(228, 14, 17, 24)));
    private static readonly Pen PillBorderPen = FreezePen(new Pen(new SolidColorBrush(Color.FromArgb(80, 255, 255, 255)), 1));
    private static readonly Pen PlayheadPen = FreezePen(new Pen(new SolidColorBrush(Color.FromArgb(220, 255, 255, 255)), 1.5));
    private static readonly Pen AxisPen = FreezePen(new Pen(new SolidColorBrush(Color.FromArgb(28, 255, 255, 255)), 1));
    private static readonly Typeface PillTypeface = new(new FontFamily("Consolas"), FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);

    public WaveformSeekBar()
    {
        Cursor = Cursors.Hand;
        ClipToBounds = false;
        GenerateWaveform("default");
    }

    private static SolidColorBrush Freeze(SolidColorBrush b) { b.Freeze(); return b; }
    private static Pen FreezePen(Pen p) { p.Freeze(); return p; }

    private static void OnValueChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is WaveformSeekBar w) w.InvalidateVisual();
    }

    private static void OnBarCountChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is WaveformSeekBar w) w.GenerateWaveform(w._lastSeed);
    }

    private string _lastSeed = "default";

    public void SetTrackSeed(string? seed)
    {
        _lastSeed = string.IsNullOrWhiteSpace(seed) ? "default" : seed;
        GenerateWaveform(_lastSeed);
        InvalidateVisual();
    }

    public void UpdateLiveAudio(float level, bool isPlaying)
    {
        _isPlaying = isPlaying;
        _liveLevel = isPlaying ? Math.Clamp(level, 0f, 1f) : 0f;
        if (isPlaying)
        {
            _animPhase += 0.28;
            if (_animPhase > Math.PI * 200) _animPhase = 0;
            InvalidateVisual();
        }
    }

    private void GenerateWaveform(string seed)
    {
        int n = Math.Clamp(BarCount, 24, 140);
        var peaks = new float[n];
        unchecked
        {
            int hash = 23;
            foreach (char c in seed) hash = hash * 31 + c;
            var rng = new Random(hash);

            // Musical song structure envelope: intro -> chorus -> verse -> chorus -> outro
            for (int i = 0; i < n; i++)
            {
                double t = i / (double)(n - 1);
                double env = 0.55;
                if (t < 0.08) env = 0.28 + (t / 0.08) * 0.45;
                else if (t > 0.90) env = 0.24 + ((1.0 - t) / 0.10) * 0.45;
                else
                {
                    // Gentle verse/chorus waves
                    double wave = 0.5 + 0.5 * Math.Sin(t * Math.PI * 5.2 + (hash & 7));
                    env = 0.42 + wave * 0.46;
                }

                double jitter = 0.45 + rng.NextDouble() * 0.72;
                peaks[i] = (float)Math.Clamp(env * jitter, 0.14, 0.98);
            }

            // Light 3-tap smoothing so adjacent bars feel musical, not jagged static
            for (int i = 1; i < n - 1; i++)
                peaks[i] = peaks[i - 1] * 0.20f + peaks[i] * 0.60f + peaks[i + 1] * 0.20f;
        }
        _peaks = peaks;
    }

    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth;
        double h = ActualHeight;
        if (w < 10 || h < 8) return;

        // Transparent hit-test backdrop across the entire control
        dc.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, w, h));

        int count = _peaks.Length;
        if (count == 0) return;

        double gap = w > 300 ? 2.0 : 1.5;
        double barW = Math.Max(1.6, (w - gap * (count - 1)) / count);
        double totalW = count * barW + (count - 1) * gap;
        double startX = Math.Max(0, (w - totalW) * 0.5);

        double axisY = h * 0.68;
        double maxTopH = axisY - 2.0;
        double maxBotH = (h - axisY) - 2.0;

        // Hairline SoundCloud reflection axis
        dc.DrawLine(AxisPen, new Point(startX, axisY), new Point(startX + totalW, axisY));

        double pct = Math.Clamp(Value, 0.0, 100.0) / 100.0;
        double playX = startX + totalW * pct;
        double hoverP = Math.Clamp(_hoverPct, 0.0, 100.0) / 100.0;

        Brush accentTop = AccentBrush ?? Brushes.HotPink;
        Brush accentBot = accentTop.CloneCurrentValue();
        accentBot.Opacity = 0.40;
        if (accentBot.CanFreeze) accentBot.Freeze();

        double corner = Math.Min(1.5, barW * 0.45);

        for (int i = 0; i < count; i++)
        {
            double barCenterNorm = (i + 0.5) / count;
            double x = startX + i * (barW + gap);
            float amp = _peaks[i];

            // Subtle live beat bounce near the active playhead when playing
            if (_isPlaying && _liveLevel > 0.01f)
            {
                double dist = Math.Abs(barCenterNorm - pct);
                if (dist < 0.22)
                {
                    double proximity = 1.0 - (dist / 0.22);
                    double ripple = 0.5 + 0.5 * Math.Sin(_animPhase + i * 0.65);
                    amp = (float)Math.Clamp(amp + _liveLevel * 0.34 * proximity * ripple, 0.14, 1.0);
                }
                else
                {
                    amp = (float)Math.Clamp(amp + _liveLevel * 0.05 * Math.Sin(_animPhase * 0.6 + i * 0.4), 0.12, 1.0);
                }
            }

            double topH = Math.Max(2.5, amp * maxTopH);
            double botH = Math.Max(1.5, amp * maxBotH);

            bool isPlayed = barCenterNorm <= pct;
            bool inHoverSpan = _isHovering && !IsScrubbing &&
                               ((hoverP > pct && barCenterNorm > pct && barCenterNorm <= hoverP) ||
                                (hoverP < pct && barCenterNorm < pct && barCenterNorm >= hoverP));

            Brush topBrush = isPlayed ? accentTop : UnplayedTopBrush;
            Brush botBrush = isPlayed ? accentBot : UnplayedBotBrush;
            if (inHoverSpan) topBrush = HoverTintBrush;

            dc.DrawRoundedRectangle(topBrush, null, new Rect(x, axisY - topH, barW, topH), corner, corner);
            dc.DrawRoundedRectangle(botBrush, null, new Rect(x, axisY + 1.0, barW, botH), corner, corner);
        }

        // Crisp vertical playhead indicator
        if (pct > 0.001 || IsScrubbing)
        {
            double px = Math.Clamp(playX, startX, startX + totalW);
            dc.DrawLine(PlayheadPen, new Point(px, 1), new Point(px, h - 1));
        }

        // Hover / Scrub timestamp pill
        if ((_isHovering || IsScrubbing) && TotalDuration.TotalSeconds > 0.5)
        {
            double targetPct = IsScrubbing ? pct : hoverP;
            double pillAnchorX = IsScrubbing ? playX : _hoverX;
            var ts = TimeSpan.FromSeconds(TotalDuration.TotalSeconds * targetPct);
            string label = ts.TotalHours >= 1 ? ts.ToString(@"h\:mm\:ss") : ts.ToString(@"m\:ss");

            var ft = new FormattedText(
                label,
                CultureInfo.InvariantCulture,
                FlowDirection.LeftToRight,
                PillTypeface,
                10.0,
                Brushes.White,
                VisualTreeHelper.GetDpi(this).PixelsPerDip);

            double padX = 5;
            double pw = ft.Width + padX * 2;
            double ph = ft.Height + 3;
            double px = Math.Clamp(pillAnchorX - pw * 0.5, 0, Math.Max(0, w - pw));
            double py = -ph - 3;

            dc.DrawRoundedRectangle(PillBgBrush, PillBorderPen, new Rect(px, py, pw, ph), 4, 4);
            dc.DrawText(ft, new Point(px + padX, py + 1.5));
        }
    }

    private double ComputePercentFromPoint(Point p)
    {
        if (ActualWidth <= 1) return Value;
        return Math.Clamp((p.X / ActualWidth) * 100.0, 0.0, 100.0);
    }

    protected override void OnMouseEnter(MouseEventArgs e)
    {
        base.OnMouseEnter(e);
        _isHovering = true;
        var pt = e.GetPosition(this);
        _hoverX = pt.X;
        _hoverPct = ComputePercentFromPoint(pt);
        InvalidateVisual();
    }

    protected override void OnMouseLeave(MouseEventArgs e)
    {
        base.OnMouseLeave(e);
        _isHovering = false;
        InvalidateVisual();
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        IsScrubbing = true;
        var pt = e.GetPosition(this);
        _hoverX = pt.X;
        double pct = ComputePercentFromPoint(pt);
        _hoverPct = pct;
        Value = pct;
        CaptureMouse();
        ScrubPreview?.Invoke(this, pct);
        InvalidateVisual();
        e.Handled = true;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        var pt = e.GetPosition(this);
        _hoverX = pt.X;
        double pct = ComputePercentFromPoint(pt);
        _hoverPct = pct;

        if (IsScrubbing && e.LeftButton == MouseButtonState.Pressed)
        {
            Value = pct;
            ScrubPreview?.Invoke(this, pct);
            e.Handled = true;
        }
        InvalidateVisual();
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);
        if (!IsScrubbing) return;
        double pct = ComputePercentFromPoint(e.GetPosition(this));
        Value = pct;
        IsScrubbing = false;
        if (IsMouseCaptured) ReleaseMouseCapture();
        SeekCommitted?.Invoke(this, pct);
        InvalidateVisual();
        e.Handled = true;
    }

    protected override void OnLostMouseCapture(MouseEventArgs e)
    {
        base.OnLostMouseCapture(e);
        if (!IsScrubbing) return;
        IsScrubbing = false;
        SeekCommitted?.Invoke(this, Value);
        InvalidateVisual();
    }
}
