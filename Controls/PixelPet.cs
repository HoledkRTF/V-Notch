using System;
using System.Diagnostics;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using VNotch.Services;

namespace VNotch.Controls;

public sealed class PixelPet : FrameworkElement
{
    public static readonly DependencyProperty MoodProperty =
        DependencyProperty.Register(nameof(Mood), typeof(PixelPetMood), typeof(PixelPet),
            new FrameworkPropertyMetadata(PixelPetMood.Idle, FrameworkPropertyMetadataOptions.AffectsRender, OnMoodChanged));

    private static readonly string[] Sprite =
    [
        "................",
        "...#........#...",
        "..#b#......#b#..",
        "..#pb#....#bp#..",
        ".#bbbb#..#bbbb#.",
        ".#bbbbbbbbbbbb#.",
        "#bbbbbbbbbbbbbb#",
        "#bbbbbbbbbbbbbb#",
        "#bbbbbbbbbbbbbb#",
        "#bbsbbbbbbbbssb#",
        ".#bbbbbbbbbbbb#.",
        "..#bbbbbbbbbb#..",
        "..#bb#....#bb#..",
        "...#s#....#s#...",
        "................",
        "................"
    ];

    private static readonly Brush OutlineBrush = FrozenBrush(0x3A, 0x25, 0x28);
    private static readonly Brush BodyBrush = FrozenBrush(0xFF, 0xD6, 0xA5);
    private static readonly Brush ShadeBrush = FrozenBrush(0xE8, 0xA3, 0x70);
    private static readonly Brush PinkBrush = FrozenBrush(0xFF, 0x8F, 0xA8);
    private static readonly Brush EyeBrush = FrozenBrush(0x2B, 0x1C, 0x1F);
    private static readonly Brush HeartBrush = FrozenBrush(0xFF, 0x5D, 0x7A);
    private static readonly Brush SparkleBrush = FrozenBrush(0xFF, 0xE5, 0x78);
    private static readonly Brush ZBrush = FrozenBrush(0xBD, 0xE6, 0xFF);

    private readonly UiScheduledTimer _timer;
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private Window? _hostWindow;
    private bool _hasWaved;
    private double _waveUntil;
    private double _petUntil;
    private double _timerDoneUntil;
    private bool _disposed;

    public PixelPet()
    {
        UseLayoutRounding = false;
        SnapsToDevicePixels = true;
        RenderOptions.SetEdgeMode(this, EdgeMode.Aliased);
        Focusable = false;
        _timer = new UiScheduledTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(PixelPetRules.FrameIntervalSeconds) };
        _timer.Tick += OnTick;
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        IsVisibleChanged += OnIsVisibleChanged;
    }

    public PixelPetMood Mood
    {
        get => (PixelPetMood)GetValue(MoodProperty);
        set => SetValue(MoodProperty, value);
    }

    internal bool IsAnimationRunning => _timer.IsEnabled;

    internal void NotifyTimerEnded()
    {
        if (_disposed || AnimationConfig.ReduceMotion) return;
        _timerDoneUntil = Now + PixelPetRules.TimerDoneSeconds;
        UpdateRenderingState();
        InvalidateVisual();
    }

    internal void RefreshMotionPreference()
    {
        UpdateRenderingState();
        InvalidateVisual();
    }

    internal void Shutdown()
    {
        if (_disposed) return;
        _disposed = true;
        DetachHostWindow();
        _timer.Stop();
        _timer.Dispose();
    }

    private static double Now => Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency;

    private static Brush FrozenBrush(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }

    private static void OnMoodChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is PixelPet pet)
        {
            pet.UpdateRenderingState();
            pet.InvalidateVisual();
        }
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        AttachHostWindow();
        BeginWaveIfNeeded();
        UpdateRenderingState();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e) => DetachHostWindow();

    private void OnIsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (IsVisible) BeginWaveIfNeeded();
        UpdateRenderingState();
    }

    private void AttachHostWindow()
    {
        var window = Window.GetWindow(this);
        if (ReferenceEquals(_hostWindow, window)) return;
        DetachHostWindow();
        _hostWindow = window;
        if (_hostWindow != null) _hostWindow.StateChanged += OnHostWindowStateChanged;
    }

    private void DetachHostWindow()
    {
        if (_hostWindow == null) return;
        _hostWindow.StateChanged -= OnHostWindowStateChanged;
        _hostWindow = null;
    }

    private void OnHostWindowStateChanged(object? sender, EventArgs e) => UpdateRenderingState();

    private void BeginWaveIfNeeded()
    {
        if (_hasWaved || !IsLoaded || !IsVisible) return;
        _hasWaved = true;
        if (!AnimationConfig.ReduceMotion)
        {
            _waveUntil = Now + PixelPetRules.WaveSeconds;
        }
    }

    private void UpdateRenderingState()
    {
        if (_disposed) return;
        bool hostVisible = _hostWindow == null || (_hostWindow.IsVisible && _hostWindow.WindowState != WindowState.Minimized);
        if (PixelPetRules.ShouldAnimate(IsLoaded, IsVisible, hostVisible, AnimationConfig.ReduceMotion))
        {
            _timer.Start();
        }
        else
        {
            _timer.Stop();
        }
    }

    private void OnTick(object? sender, EventArgs e)
    {
        if (_disposed)
        {
            _timer.Stop();
            return;
        }
        bool hostVisible = _hostWindow == null || (_hostWindow.IsVisible && _hostWindow.WindowState != WindowState.Minimized);
        if (!PixelPetRules.ShouldAnimate(IsLoaded, IsVisible, hostVisible, AnimationConfig.ReduceMotion))
        {
            UpdateRenderingState();
            InvalidateVisual();
            return;
        }
        InvalidateVisual();
    }

    protected override void OnMouseEnter(MouseEventArgs e)
    {
        base.OnMouseEnter(e);
        ReactToPet();
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        ReactToPet();
        // Stay passive: let the normal notch click behavior continue.
        base.OnMouseLeftButtonDown(e);
    }

    private void ReactToPet()
    {
        if (_disposed || AnimationConfig.ReduceMotion) return;
        _petUntil = Now + PixelPetRules.PetReactionSeconds;
        UpdateRenderingState();
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext drawingContext)
    {
        double width = ActualWidth;
        double height = ActualHeight;
        if (!double.IsFinite(width) || !double.IsFinite(height) || width <= 0 || height <= 0) return;

        drawingContext.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, width, height));

        double drawnSize = Math.Min(width, height);
        double pixel = drawnSize / PixelPetRules.GridSize;
        double originX = (width - drawnSize) / 2.0;
        double originY = (height - drawnSize) / 2.0;
        double now = Now;
        bool reduce = PixelPetRules.UsesStaticFrame(AnimationConfig.ReduceMotion);
        bool timerDone = !reduce && now < _timerDoneUntil;
        bool petting = !reduce && now < _petUntil;
        bool waving = !reduce && now < _waveUntil;
        PixelPetMood mood = timerDone || petting ? PixelPetMood.Happy : Mood;

        int shift = mood == PixelPetMood.Nap ? 1 : 0;
        if (mood == PixelPetMood.Playing)
        {
            shift += (int)Math.Round(PixelPetRules.GetBobOffsetPixels(mood, now, reduce));
        }
        else if (petting)
        {
            shift -= (int)(now * 9.0) % 2;
        }

        for (int y = 0; y < Sprite.Length; y++)
        {
            string row = Sprite[y];
            for (int x = 0; x < row.Length && x < PixelPetRules.GridSize; x++)
            {
                char c = row[x];
                Brush? brush = c switch
                {
                    '#' => OutlineBrush,
                    'b' => BodyBrush,
                    's' => ShadeBrush,
                    'p' => PinkBrush,
                    _ => null
                };
                if (brush != null) DrawPixel(drawingContext, x, y + shift, brush, originX, originY, pixel);
            }
        }

        // Cheeks.
        foreach (int x in new[] { 3, 4, 11, 12 })
            DrawPixel(drawingContext, x, 9 + shift, PinkBrush, originX, originY, pixel);

        bool happyFace = mood == PixelPetMood.Happy || waving;
        if (mood == PixelPetMood.Nap)
        {
            foreach (int x in new[] { 4, 5, 6, 9, 10, 11 })
                DrawPixel(drawingContext, x, 8 + shift, EyeBrush, originX, originY, pixel);
        }
        else if (mood == PixelPetMood.Sleepy)
        {
            foreach (int x in new[] { 4, 5, 6, 9, 10, 11 })
                DrawPixel(drawingContext, x, 8 + shift, EyeBrush, originX, originY, pixel);
            DrawPixel(drawingContext, 7, 10 + shift, EyeBrush, originX, originY, pixel);
            DrawPixel(drawingContext, 8, 10 + shift, EyeBrush, originX, originY, pixel);
        }
        else if (happyFace)
        {
            foreach (int x in new[] { 4, 6, 9, 11 })
                DrawPixel(drawingContext, x, 8 + shift, EyeBrush, originX, originY, pixel);
            DrawPixel(drawingContext, 5, 7 + shift, EyeBrush, originX, originY, pixel);
            DrawPixel(drawingContext, 10, 7 + shift, EyeBrush, originX, originY, pixel);
            foreach (int x in new[] { 7, 8 })
                DrawPixel(drawingContext, x, 10 + shift, EyeBrush, originX, originY, pixel);
            DrawPixel(drawingContext, 6, 9 + shift, EyeBrush, originX, originY, pixel);
            DrawPixel(drawingContext, 9, 9 + shift, EyeBrush, originX, originY, pixel);
        }
        else
        {
            bool blink = mood == PixelPetMood.Idle && !reduce && now % 3.6 > 3.45;
            if (blink)
            {
                foreach (int x in new[] { 4, 5, 6, 9, 10, 11 })
                    DrawPixel(drawingContext, x, 8 + shift, EyeBrush, originX, originY, pixel);
            }
            else
            {
                foreach (int x in new[] { 5, 10 })
                {
                    DrawPixel(drawingContext, x, 7 + shift, EyeBrush, originX, originY, pixel);
                    DrawPixel(drawingContext, x, 8 + shift, EyeBrush, originX, originY, pixel);
                }
            }
            DrawPixel(drawingContext, 7, 10 + shift, EyeBrush, originX, originY, pixel);
            DrawPixel(drawingContext, 8, 10 + shift, EyeBrush, originX, originY, pixel);
        }

        if (waving)
        {
            int waveOffset = ((int)(now * 6.0) % 2 == 0) ? 0 : -1;
            DrawPixel(drawingContext, 14, 4 + waveOffset, OutlineBrush, originX, originY, pixel);
            DrawPixel(drawingContext, 14, 5 + waveOffset, BodyBrush, originX, originY, pixel);
            DrawPixel(drawingContext, 14, 6 + waveOffset, BodyBrush, originX, originY, pixel);
            DrawPixel(drawingContext, 13, 6 + waveOffset, OutlineBrush, originX, originY, pixel);
        }

        if (mood == PixelPetMood.Nap)
        {
            int zShift = reduce ? 0 : (int)(now * 2.0) % 2;
            DrawZ(drawingContext, 12, 0 + zShift, ZBrush, originX, originY, pixel);
        }

        if (petting)
        {
            DrawPixel(drawingContext, 11, 0, HeartBrush, originX, originY, pixel);
            DrawPixel(drawingContext, 13, 0, HeartBrush, originX, originY, pixel);
            foreach (int x in new[] { 11, 12, 13 })
                DrawPixel(drawingContext, x, 1, HeartBrush, originX, originY, pixel);
            DrawPixel(drawingContext, 12, 2, HeartBrush, originX, originY, pixel);
        }

        if (timerDone)
        {
            int phase = (int)(now * 6.0) % 3;
            DrawSparkle(drawingContext, 1, 1, phase == 0 ? 1 : 0, SparkleBrush, originX, originY, pixel);
            DrawSparkle(drawingContext, 14, 2, phase == 1 ? 1 : 0, SparkleBrush, originX, originY, pixel);
            DrawSparkle(drawingContext, 2, 5, phase == 2 ? 1 : 0, SparkleBrush, originX, originY, pixel);
        }
    }

    private static void DrawPixel(DrawingContext dc, int x, int y, Brush brush, double ox, double oy, double pixel)
    {
        if (x < 0 || y < 0 || x >= PixelPetRules.GridSize || y >= PixelPetRules.GridSize) return;
        dc.DrawRectangle(brush, null, new Rect(ox + x * pixel, oy + y * pixel, pixel + 0.01, pixel + 0.01));
    }

    private static void DrawZ(DrawingContext dc, int x, int y, Brush brush, double ox, double oy, double pixel)
    {
        DrawPixel(dc, x, y, brush, ox, oy, pixel);
        DrawPixel(dc, x + 1, y, brush, ox, oy, pixel);
        DrawPixel(dc, x + 2, y, brush, ox, oy, pixel);
        DrawPixel(dc, x + 1, y + 1, brush, ox, oy, pixel);
        DrawPixel(dc, x, y + 2, brush, ox, oy, pixel);
        DrawPixel(dc, x + 1, y + 2, brush, ox, oy, pixel);
        DrawPixel(dc, x + 2, y + 2, brush, ox, oy, pixel);
    }

    private static void DrawSparkle(DrawingContext dc, int x, int y, int extra, Brush brush, double ox, double oy, double pixel)
    {
        DrawPixel(dc, x, y, brush, ox, oy, pixel);
        DrawPixel(dc, x - 1, y, brush, ox, oy, pixel);
        DrawPixel(dc, x + 1, y, brush, ox, oy, pixel);
        DrawPixel(dc, x, y - 1, brush, ox, oy, pixel);
        DrawPixel(dc, x, y + 1, brush, ox, oy, pixel);
        if (extra == 0) return;
        DrawPixel(dc, x - 2, y, brush, ox, oy, pixel);
        DrawPixel(dc, x + 2, y, brush, ox, oy, pixel);
        DrawPixel(dc, x, y - 2, brush, ox, oy, pixel);
        DrawPixel(dc, x, y + 2, brush, ox, oy, pixel);
    }
}
