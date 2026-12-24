using System;
using System.Collections.Generic;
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
            new FrameworkPropertyMetadata(PixelPetMood.Idle, FrameworkPropertyMetadataOptions.AffectsRender, OnVisualPropertyChanged));

    public static readonly DependencyProperty SpeciesProperty =
        DependencyProperty.Register(nameof(Species), typeof(PixelPetSpecies), typeof(PixelPet),
            new FrameworkPropertyMetadata(PixelPetSpecies.Cat, FrameworkPropertyMetadataOptions.AffectsRender, OnVisualPropertyChanged));

    public static readonly DependencyProperty ReactToCursorProperty =
        DependencyProperty.Register(nameof(ReactToCursor), typeof(bool), typeof(PixelPet),
            new FrameworkPropertyMetadata(true, FrameworkPropertyMetadataOptions.AffectsRender, OnVisualPropertyChanged));

    public static readonly DependencyProperty SleepAtNightProperty =
        DependencyProperty.Register(nameof(SleepAtNight), typeof(bool), typeof(PixelPet),
            new FrameworkPropertyMetadata(true, FrameworkPropertyMetadataOptions.AffectsRender, OnVisualPropertyChanged));

    public static readonly DependencyProperty TimerRunningProperty =
        DependencyProperty.Register(nameof(TimerRunning), typeof(bool), typeof(PixelPet),
            new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.AffectsRender, OnVisualPropertyChanged));

    private sealed record SpeciesBrushes(Brush Body, Brush Shade, Brush Accent, Brush Wing, Brush Horn);

    private static readonly Brush OutlineBrush = FrozenBrush(0x3A, 0x25, 0x28);
    private static readonly Brush PinkBrush = FrozenBrush(0xFF, 0x8F, 0xA8);
    private static readonly Brush EyeBrush = FrozenBrush(0x2B, 0x1C, 0x1F);
    private static readonly Brush LightEyeBrush = FrozenBrush(0xFF, 0xF8, 0xF2);
    private static readonly Brush HeartBrush = FrozenBrush(0xFF, 0x5D, 0x7A);
    private static readonly Brush SparkleBrush = FrozenBrush(0xFF, 0xE5, 0x78);
    private static readonly Brush ZBrush = FrozenBrush(0xBD, 0xE6, 0xFF);
    private static readonly Brush FlameOuterBrush = FrozenBrush(0xFF, 0x8A, 0x3D);
    private static readonly Brush FlameInnerBrush = FrozenBrush(0xFF, 0xE0, 0x66);
    private static readonly Brush BallBrush = FrozenBrush(0xE0, 0x52, 0x4E);
    private static readonly Brush BambooBrush = FrozenBrush(0x6F, 0xBF, 0x5A);
    private static readonly Brush BambooLeafBrush = FrozenBrush(0x9A, 0xDD, 0x7C);
    private static readonly Brush FlyBrush = FrozenBrush(0x2B, 0x2A, 0x3A);
    private static readonly Brush SnowBrush = FrozenBrush(0xD8, 0xEE, 0xFF);

    private static readonly IReadOnlyDictionary<PixelPetSpecies, SpeciesBrushes> Palettes = BuildPalettes();

    private readonly UiScheduledTimer _timer;
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private Window? _hostWindow;
    private bool _hasWaved;
    private double _waveUntil;
    private double _petUntil;
    private double _trickUntil;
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

    public PixelPetSpecies Species
    {
        get => (PixelPetSpecies)GetValue(SpeciesProperty);
        set => SetValue(SpeciesProperty, value);
    }

    public bool ReactToCursor
    {
        get => (bool)GetValue(ReactToCursorProperty);
        set => SetValue(ReactToCursorProperty, value);
    }

    public bool SleepAtNight
    {
        get => (bool)GetValue(SleepAtNightProperty);
        set => SetValue(SleepAtNightProperty, value);
    }

    public bool TimerRunning
    {
        get => (bool)GetValue(TimerRunningProperty);
        set => SetValue(TimerRunningProperty, value);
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

    private static Brush FrozenBrush(uint rgb) =>
        FrozenBrush((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb);

    private static IReadOnlyDictionary<PixelPetSpecies, SpeciesBrushes> BuildPalettes()
    {
        var map = new Dictionary<PixelPetSpecies, SpeciesBrushes>();
        foreach (var design in PixelPetArt.All)
            map[design.Species] = new SpeciesBrushes(
                FrozenBrush(design.BodyColor),
                FrozenBrush(design.ShadeColor),
                FrozenBrush(design.AccentColor),
                FrozenBrush(design.WingColor != 0 ? design.WingColor : design.AccentColor),
                FrozenBrush(design.HornColor != 0 ? design.HornColor : design.AccentColor));
        return map;
    }

    private static void OnVisualPropertyChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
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
        if (e.ClickCount >= 2) TriggerTrick();
        else ReactToPet();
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

    private void TriggerTrick()
    {
        if (_disposed || AnimationConfig.ReduceMotion) return;
        _trickUntil = Now + PixelPetRules.TrickSeconds;
        UpdateRenderingState();
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext drawingContext)
    {
        double width = ActualWidth;
        double height = ActualHeight;
        if (!double.IsFinite(width) || !double.IsFinite(height) || width <= 0 || height <= 0) return;

        double now = Now;
        bool reduce = PixelPetRules.UsesStaticFrame(AnimationConfig.ReduceMotion);
        bool timerDone = !reduce && now < _timerDoneUntil;
        bool petting = !reduce && now < _petUntil;
        bool trick = !reduce && now < _trickUntil;
        bool waving = !reduce && now < _waveUntil;
        PixelPetMood mood = timerDone || petting || trick ? PixelPetMood.Happy : Mood;
        mood = PixelPetRules.ApplyNightSleep(mood, SleepAtNight, PixelPetRules.IsNightTime(DateTime.Now));
        PixelPetActivity activity = petting || trick || timerDone
            ? PixelPetActivity.None
            : PixelPetRules.SelectActivity(Species, mood, now, reduce, TimerRunning);
        int look = 0;
        if (ReactToCursor && !reduce && mood is not (PixelPetMood.Nap or PixelPetMood.Sleepy))
        {
            Point cursor = Mouse.GetPosition(this);
            double cellSize = PixelPetRules.GetCellSize(Math.Min(width, height));
            look = PixelPetRules.GetLookOffset(cursor.X, width / 2.0, cellSize);
        }
        double trickElapsed = trick ? PixelPetRules.TrickSeconds - (_trickUntil - now) : 0;
        RenderFrame(drawingContext, Species, width, height, now, reduce, mood, activity, waving, petting, trick, timerDone, trickElapsed, look);
    }

    internal static void RenderPreview(DrawingContext drawingContext, PixelPetSpecies species, double width, double height,
        double now, bool reduceMotion, PixelPetMood mood, PixelPetActivity activity,
        bool waving = false, bool petting = false, bool trick = false, bool timerDone = false, double trickElapsed = 0,
        int look = 0) =>
        RenderFrame(drawingContext, species, width, height, now, reduceMotion, mood, activity, waving, petting, trick, timerDone, trickElapsed, look);

    private static void RenderFrame(DrawingContext drawingContext, PixelPetSpecies species, double width, double height,
        double now, bool reduce, PixelPetMood mood, PixelPetActivity activity,
        bool waving, bool petting, bool trick, bool timerDone, double trickElapsed, int look)
    {
        drawingContext.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, width, height));

        double drawnSize = Math.Min(width, height);
        int cell = PixelPetRules.GetCellSize(drawnSize);
        double pixel = cell;
        double gridSize = cell * PixelPetRules.GridSize;
        double originX = Math.Floor((width - gridSize) / 2.0);
        double originY = Math.Floor((height - gridSize) / 2.0);
        var design = PixelPetArt.Get(species);
        var brushes = Palettes.TryGetValue(species, out var palette) ? palette : Palettes[PixelPetSpecies.Cat];

        int shift = mood == PixelPetMood.Nap ? 1 : 0;
        if (mood == PixelPetMood.Playing && !reduce)
        {
            shift += (int)Math.Round(PixelPetRules.GetBobOffsetPixels(mood, now, reduce));
        }
        if (activity == PixelPetActivity.Hop)
        {
            shift += PixelPetRules.GetHopPixels(now % PixelPetRules.ActivityCycleSeconds, PixelPetRules.ActivitySeconds);
        }
        if (trick)
        {
            shift += PixelPetRules.GetHopPixels(trickElapsed, PixelPetRules.TrickSeconds);
        }
        if (petting && !trick)
        {
            shift -= (int)(now * 9.0) % 2;
        }
        if (activity == PixelPetActivity.Slide)
        {
            originX += PixelPetRules.GetSlidePixels(now) * pixel;
        }

        bool speciesMotion = PixelPetRules.UsesSpeciesMotion(species, mood, activity, reduce);
        int motionFrame = speciesMotion ? PixelPetRules.GetSpeciesMotionFrame(now) : 0;
        DrawSprite(drawingContext, design, brushes, shift, originX, originY, pixel, motionFrame);
        if (species == PixelPetSpecies.Cat && speciesMotion && mood is not (PixelPetMood.Nap or PixelPetMood.Sleepy))
        {
            DrawCatTail(drawingContext, brushes, motionFrame, shift, originX, originY, pixel);
        }
        int headTilt = species == PixelPetSpecies.Owl && speciesMotion ? motionFrame : 0;
        DrawFace(drawingContext, design, mood, waving, reduce, now, shift, originX, originY, pixel, look, headTilt, petting);

        if (waving)
        {
            if (species == PixelPetSpecies.Cat)
            {
                int waveOffset = ((int)(now * 6.0) % 2 == 0) ? 0 : -1;
                DrawPixel(drawingContext, 17, 8 + waveOffset, OutlineBrush, originX, originY, pixel);
                DrawPixel(drawingContext, 17, 9 + waveOffset, brushes.Body, originX, originY, pixel);
                DrawPixel(drawingContext, 17, 10 + waveOffset, brushes.Body, originX, originY, pixel);
                DrawPixel(drawingContext, 16, 10 + waveOffset, OutlineBrush, originX, originY, pixel);
            }
            else
            {
                DrawSparkle(drawingContext, 17, 3, 0, SparkleBrush, originX, originY, pixel);
            }
        }

        if (mood == PixelPetMood.Nap)
        {
            int zShift = reduce ? 0 : (int)(now * 2.0) % 2;
            DrawZ(drawingContext, 16, 1 + zShift, ZBrush, originX, originY, pixel);
        }

        switch (activity)
        {
            case PixelPetActivity.Butterfly:
                DrawButterfly(drawingContext, now, originX, originY, pixel);
                break;
            case PixelPetActivity.Flame:
                DrawFlame(drawingContext, design.Face, now, originX, originY, pixel);
                break;
            case PixelPetActivity.Hoot:
                DrawNote(drawingContext, now, originX, originY, pixel);
                break;
            case PixelPetActivity.Ball:
                DrawBall(drawingContext, now, originX, originY, pixel);
                break;
            case PixelPetActivity.Bamboo:
                DrawBamboo(drawingContext, now, originX, originY, pixel);
                break;
            case PixelPetActivity.Fly:
                DrawFly(drawingContext, now, originX, originY, pixel);
                break;
            case PixelPetActivity.Slide:
                DrawSlide(drawingContext, now, originX, originY, pixel);
                break;
            case PixelPetActivity.Sparkle:
                DrawUnicornSparkle(drawingContext, now, originX, originY, pixel);
                break;
        }

        if (petting || trick)
        {
            DrawHeart(drawingContext, 16, 0, HeartBrush, originX, originY, pixel);
        }

        if (trick)
        {
            int phase = (int)(now * 6.0) % 3;
            DrawSparkle(drawingContext, 2, 2, phase == 0 ? 1 : 0, SparkleBrush, originX, originY, pixel);
            DrawSparkle(drawingContext, 17, 2, phase == 1 ? 1 : 0, SparkleBrush, originX, originY, pixel);
            DrawSparkle(drawingContext, 2, 9, phase == 2 ? 1 : 0, SparkleBrush, originX, originY, pixel);
        }

        if (timerDone)
        {
            int phase = (int)(now * 6.0) % 3;
            DrawSparkle(drawingContext, 1, 1, phase == 0 ? 1 : 0, SparkleBrush, originX, originY, pixel);
            DrawSparkle(drawingContext, 16, 2, phase == 1 ? 1 : 0, SparkleBrush, originX, originY, pixel);
            DrawSparkle(drawingContext, 2, 5, phase == 2 ? 1 : 0, SparkleBrush, originX, originY, pixel);
        }
    }

    private static void DrawSprite(DrawingContext dc, PixelPetDesign design, SpeciesBrushes brushes,
        int shift, double originX, double originY, double pixel, int motionFrame)
    {
        for (int y = 0; y < design.Rows.Length; y++)
        {
            string row = design.Rows[y];
            for (int x = 0; x < row.Length && x < PixelPetRules.GridSize; x++)
            {
                char cell = row[x];
                Brush? brush = cell switch
                {
                    '#' => OutlineBrush,
                    'b' => brushes.Body,
                    's' => brushes.Shade,
                    'w' => brushes.Wing,
                    'h' => brushes.Horn,
                    'a' => brushes.Accent,
                    'p' => PinkBrush,
                    _ => null
                };
                if (brush == null) continue;
                int dx = 0;
                int dy = 0;
                if (motionFrame != 0) AdjustMotionCell(design.Species, cell, x, y, ref dx, ref dy);
                DrawPixel(dc, x + dx, y + dy + shift, brush, originX, originY, pixel);
            }
        }
    }

    private static void AdjustMotionCell(PixelPetSpecies species, char cell, int x, int y, ref int dx, ref int dy)
    {
        switch (species)
        {
            case PixelPetSpecies.Dragon:
                if (cell == 'w' && y <= 9) dy = -1;
                break;
            case PixelPetSpecies.Bunny:
                if (y <= 1 && x <= 7) dx = 1;
                else if (y <= 1 && x >= 12) dx = -1;
                break;
            case PixelPetSpecies.Owl:
                if (y <= 6) dx = 1;
                break;
        }
    }

    private static void DrawCatTail(DrawingContext dc, SpeciesBrushes brushes, int frame, int shift,
        double ox, double oy, double pixel)
    {
        int dy = frame == 0 ? 0 : 1;
        DrawPixel(dc, 19, 12 + dy + shift, brushes.Body, ox, oy, pixel);
        DrawPixel(dc, 19, 13 + dy + shift, brushes.Body, ox, oy, pixel);
        DrawPixel(dc, 18, 14 + dy + shift, brushes.Shade, ox, oy, pixel);
    }

    private static int ClampGridX(int x) => Math.Clamp(x, 0, PixelPetRules.GridSize - 1);

    private static void DrawFace(DrawingContext dc, PixelPetDesign design, PixelPetMood mood, bool waving,
        bool reduce, double now, int shift, double originX, double originY, double pixel,
        int look, int headTilt, bool petting)
    {
        var face = design.Face;
        foreach (int x in face.CheekColumns)
            DrawPixel(dc, x, face.CheekRow + shift, PinkBrush, originX, originY, pixel);

        int[] eyes = [ClampGridX(face.EyeLeftX + look + headTilt), ClampGridX(face.EyeRightX + look + headTilt)];
        int eyeY = face.EyeTopY + shift;
        Brush mouthBrush = design.Beak ? Palettes.TryGetValue(design.Species, out var palette) ? palette.Accent : EyeBrush : EyeBrush;
        Brush eyeBrush = design.LightEyes ? LightEyeBrush : EyeBrush;
        bool happyFace = mood == PixelPetMood.Happy || waving;

        if (mood == PixelPetMood.Nap)
        {
            foreach (int x in eyes)
                for (int dx = -1; dx <= 1; dx++)
                    DrawPixel(dc, x + dx, eyeY + 1, eyeBrush, originX, originY, pixel);
        }
        else if (mood == PixelPetMood.Sleepy)
        {
            foreach (int x in eyes)
                for (int dx = -1; dx <= 1; dx++)
                    DrawPixel(dc, x + dx, eyeY + 1, eyeBrush, originX, originY, pixel);
            DrawPixel(dc, face.MouthX, face.MouthY + shift, mouthBrush, originX, originY, pixel);
            DrawPixel(dc, face.MouthX + 1, face.MouthY + shift, mouthBrush, originX, originY, pixel);
        }
        else if (petting)
        {
            // Closed happy eyes while petted, with a soft smile.
            foreach (int x in eyes)
            {
                DrawPixel(dc, x - 1, eyeY + 1, eyeBrush, originX, originY, pixel);
                DrawPixel(dc, x, eyeY, eyeBrush, originX, originY, pixel);
                DrawPixel(dc, x + 1, eyeY + 1, eyeBrush, originX, originY, pixel);
            }
            DrawPixel(dc, face.MouthX, face.MouthY + shift, mouthBrush, originX, originY, pixel);
            DrawPixel(dc, face.MouthX + 1, face.MouthY + shift, mouthBrush, originX, originY, pixel);
            DrawPixel(dc, face.MouthX - 1, face.MouthY - 1 + shift, mouthBrush, originX, originY, pixel);
            DrawPixel(dc, face.MouthX + 2, face.MouthY - 1 + shift, mouthBrush, originX, originY, pixel);
        }
        else if (happyFace)
        {
            foreach (int x in eyes)
            {
                DrawPixel(dc, x, eyeY, eyeBrush, originX, originY, pixel);
                DrawPixel(dc, x - 1, eyeY + 1, eyeBrush, originX, originY, pixel);
                DrawPixel(dc, x + 1, eyeY + 1, eyeBrush, originX, originY, pixel);
            }
            DrawPixel(dc, face.MouthX, face.MouthY + shift, mouthBrush, originX, originY, pixel);
            DrawPixel(dc, face.MouthX + 1, face.MouthY + shift, mouthBrush, originX, originY, pixel);
            DrawPixel(dc, face.MouthX - 1, face.MouthY - 1 + shift, mouthBrush, originX, originY, pixel);
            DrawPixel(dc, face.MouthX + 2, face.MouthY - 1 + shift, mouthBrush, originX, originY, pixel);
        }
        else
        {
            bool blink = mood == PixelPetMood.Idle && !reduce && now % 3.6 > 3.45;
            foreach (int x in eyes)
            {
                if (blink)
                {
                    for (int dx = -1; dx <= 1; dx++)
                        DrawPixel(dc, x + dx, eyeY + 1, eyeBrush, originX, originY, pixel);
                }
                else
                {
                    DrawPixel(dc, x, eyeY, eyeBrush, originX, originY, pixel);
                    DrawPixel(dc, x, eyeY + 1, eyeBrush, originX, originY, pixel);
                    if (look != 0) DrawPixel(dc, x + look, eyeY + 1, eyeBrush, originX, originY, pixel);
                }
            }
            DrawPixel(dc, face.MouthX, face.MouthY + shift, mouthBrush, originX, originY, pixel);
            DrawPixel(dc, face.MouthX + 1, face.MouthY + shift, mouthBrush, originX, originY, pixel);
        }
    }

    private static void DrawButterfly(DrawingContext dc, double now, double ox, double oy, double pixel)
    {
        int bx = 13 + (int)Math.Round(Math.Sin(now * 3.1) * 2.0);
        int by = 2 + (int)Math.Round(Math.Cos(now * 2.3));
        bool open = ((int)(now * 12.0) & 1) == 0;
        Brush wing = open ? PinkBrush : SparkleBrush;
        DrawPixel(dc, bx, by, wing, ox, oy, pixel);
        DrawPixel(dc, bx + 2, by, wing, ox, oy, pixel);
        DrawPixel(dc, bx + 1, by + (open ? 0 : 1), OutlineBrush, ox, oy, pixel);
    }

    private static void DrawFlame(DrawingContext dc, PixelPetFace face, double now, double ox, double oy, double pixel)
    {
        int flick = (int)(now * 12.0) & 1;
        int fx = face.MouthX + 2;
        int fy = face.MouthY;
        DrawPixel(dc, fx, fy, FlameOuterBrush, ox, oy, pixel);
        DrawPixel(dc, fx, fy - 1, FlameOuterBrush, ox, oy, pixel);
        DrawPixel(dc, fx + 1, fy - 1, FlameInnerBrush, ox, oy, pixel);
        DrawPixel(dc, fx + 1, fy - 2, FlameInnerBrush, ox, oy, pixel);
        DrawPixel(dc, fx + 2, fy - 2, FlameOuterBrush, ox, oy, pixel);
        DrawPixel(dc, fx + 2, fy - 3 + flick, FlameInnerBrush, ox, oy, pixel);
    }

    private static void DrawNote(DrawingContext dc, double now, double ox, double oy, double pixel)
    {
        double phase = now % PixelPetRules.ActivityCycleSeconds;
        int rise = Math.Clamp((int)(phase / PixelPetRules.ActivitySeconds * 3.0), 0, 3);
        int nx = 16;
        int ny = Math.Max(0, 3 - rise);
        DrawPixel(dc, nx, ny + 3, SparkleBrush, ox, oy, pixel);
        DrawPixel(dc, nx + 1, ny + 3, SparkleBrush, ox, oy, pixel);
        DrawPixel(dc, nx + 1, ny + 1, SparkleBrush, ox, oy, pixel);
        DrawPixel(dc, nx + 1, ny + 2, SparkleBrush, ox, oy, pixel);
        DrawPixel(dc, nx + 2, ny + 1, SparkleBrush, ox, oy, pixel);
    }

    private static void DrawBall(DrawingContext dc, double now, double ox, double oy, double pixel)
    {
        double phase = now % PixelPetRules.ActivityCycleSeconds;
        int bounce = (int)Math.Round(Math.Abs(Math.Sin(phase / PixelPetRules.ActivitySeconds * Math.PI * 2.0)) * 2.0);
        int bx = 16;
        int by = 14 - bounce;
        DrawPixel(dc, bx, by, BallBrush, ox, oy, pixel);
        DrawPixel(dc, bx + 1, by, BallBrush, ox, oy, pixel);
        DrawPixel(dc, bx, by + 1, BallBrush, ox, oy, pixel);
        DrawPixel(dc, bx + 1, by + 1, OutlineBrush, ox, oy, pixel);
    }

    private static void DrawBamboo(DrawingContext dc, double now, double ox, double oy, double pixel)
    {
        double phase = now % PixelPetRules.ActivityCycleSeconds;
        int nibble = (int)(phase * 8.0) & 1;
        int bx = 15;
        for (int y = 0; y <= 14; y++)
            DrawPixel(dc, bx, y, BambooBrush, ox, oy, pixel);
        for (int y = 3; y <= 12; y += 3)
            DrawPixel(dc, bx, y, BambooLeafBrush, ox, oy, pixel);
        DrawPixel(dc, bx + 1, 2 + nibble, BambooLeafBrush, ox, oy, pixel);
        DrawPixel(dc, bx + 2, 2 + nibble, BambooLeafBrush, ox, oy, pixel);
    }

    private static void DrawFly(DrawingContext dc, double now, double ox, double oy, double pixel)
    {
        int fx = 13 + (int)Math.Round(Math.Sin(now * 5.0) * 2.0);
        int fy = 3 + (int)Math.Round(Math.Cos(now * 3.7));
        bool wingsUp = ((int)(now * 12.0) & 1) == 0;
        DrawPixel(dc, fx, fy, FlyBrush, ox, oy, pixel);
        DrawPixel(dc, fx, fy + 1, FlyBrush, ox, oy, pixel);
        DrawPixel(dc, fx - 1, fy - (wingsUp ? 1 : 0), SnowBrush, ox, oy, pixel);
        DrawPixel(dc, fx + 1, fy - (wingsUp ? 1 : 0), SnowBrush, ox, oy, pixel);
    }

    private static void DrawSlide(DrawingContext dc, double now, double ox, double oy, double pixel)
    {
        int frame = (int)(now * 10.0) & 1;
        DrawPixel(dc, 17, 17 - frame, SnowBrush, ox, oy, pixel);
        DrawPixel(dc, 18, 17 - frame, SnowBrush, ox, oy, pixel);
        DrawPixel(dc, 1, 17 - frame, SnowBrush, ox, oy, pixel);
        DrawPixel(dc, 2, 17 - frame, SnowBrush, ox, oy, pixel);
    }

    private static void DrawUnicornSparkle(DrawingContext dc, double now, double ox, double oy, double pixel)
    {
        int phase = (int)(now * 8.0) % 3;
        DrawSparkle(dc, 2, 3, phase == 0 ? 1 : 0, SparkleBrush, ox, oy, pixel);
        DrawSparkle(dc, 17, 3, phase == 1 ? 1 : 0, SparkleBrush, ox, oy, pixel);
        DrawSparkle(dc, 3, 12, phase == 2 ? 1 : 0, SparkleBrush, ox, oy, pixel);
    }

    private static void DrawPixel(DrawingContext dc, int x, int y, Brush brush, double ox, double oy, double pixel)
    {
        if (x < 0 || y < 0 || x >= PixelPetRules.GridSize || y >= PixelPetRules.GridSize) return;
        dc.DrawRectangle(brush, null, new Rect(ox + x * pixel, oy + y * pixel, pixel + 0.01, pixel + 0.01));
    }

    private static void DrawHeart(DrawingContext dc, int x, int y, Brush brush, double ox, double oy, double pixel)
    {
        DrawPixel(dc, x, y, brush, ox, oy, pixel);
        DrawPixel(dc, x + 2, y, brush, ox, oy, pixel);
        foreach (int dx in new[] { 0, 1, 2 })
            DrawPixel(dc, x + dx, y + 1, brush, ox, oy, pixel);
        DrawPixel(dc, x + 1, y + 2, brush, ox, oy, pixel);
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
