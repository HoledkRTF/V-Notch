using System.Windows.Threading;
using VNotch.Interop;
using VNotch.Models;
using VNotch.Services;
using static VNotch.Services.Win32Interop;

namespace VNotch.Controllers;

public sealed class FullscreenAutoHideController : IDisposable
{
    private const int PollIntervalMs = 300;
    private const uint FlagHideExclusive = 1u;
    private const uint FlagHideWindowed = 2u;
    private const uint FlagSuppressed = 4u;
    private const uint FlagForce = 8u;
    private const uint FlagFrozen = 16u;
    private const uint FlagCurrentHidden = 32u;
    private const uint FlagSyncHidden = 64u;

    private readonly Func<IntPtr> _getNotchHwnd;
    private readonly Func<bool>? _isAutoHideSuppressed;
    private readonly Func<bool>? _isVisibilityFrozen;
    private readonly Func<IntPtr> _getForegroundWindow;
    private readonly Func<IntPtr, IntPtr, bool> _probeFullscreenAppActive;
    private readonly ShellCoordinatorSafeHandle _coordinator = ShellCoordinatorSafeHandle.Create();
    private NotchSettings _settings;
    private readonly Timer _pollTimer;
    private readonly Dispatcher _dispatcher;
    private readonly Action _applyPolledState;
    private int _pollRunning;
    private int _wakePending;
    private bool _pollActive;
    private bool _isHiddenByFullscreen;
    private bool _isFullscreenAppActive;
    private bool _disposed;

    public bool IsHiddenByFullscreen => _isHiddenByFullscreen;
    public bool IsFullscreenAppActive => _isFullscreenAppActive;

    public event Action<bool>? HideStateChanged;
    public event Action<bool>? FullscreenAppStateChanged;

    public event Action? RecheckNeeded;

    public FullscreenAutoHideController(
        Func<IntPtr> getNotchHwnd,
        NotchSettings settings,
        Func<bool>? isAutoHideSuppressed = null,
        Func<bool>? isVisibilityFrozen = null)
        : this(getNotchHwnd, settings, isAutoHideSuppressed, isVisibilityFrozen, null, null)
    {
    }

    internal FullscreenAutoHideController(
        Func<IntPtr> getNotchHwnd,
        NotchSettings settings,
        Func<bool>? isAutoHideSuppressed,
        Func<bool>? isVisibilityFrozen,
        Func<IntPtr>? getForegroundWindow,
        Func<IntPtr, IntPtr, bool>? isFullscreenAppActive)
    {
        _getNotchHwnd = getNotchHwnd ?? throw new ArgumentNullException(nameof(getNotchHwnd));
        _isAutoHideSuppressed = isAutoHideSuppressed;
        _isVisibilityFrozen = isVisibilityFrozen;
        _getForegroundWindow = getForegroundWindow ?? GetForegroundWindow;
        _probeFullscreenAppActive = isFullscreenAppActive ?? ((hwnd, notchHwnd) =>
            FullscreenDetector.ShouldHideForFullscreen(hwnd, notchHwnd, true, true));
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));

        _dispatcher = Dispatcher.CurrentDispatcher;
        _applyPolledState = ApplyPolledState;
        _pollTimer = new Timer(PollTimer_Tick, null, Timeout.Infinite, Timeout.Infinite);
        SyncTimerState();
    }

    public void UpdateSettings(NotchSettings settings)
    {
        Volatile.Write(ref _settings, settings ?? throw new ArgumentNullException(nameof(settings)));
        SyncTimerState();
        Evaluate(default, force: true);
    }

    public bool Evaluate(IntPtr foregroundHwnd = default, bool force = false)
    {
        if (_disposed)
        {
            return false;
        }

        IntPtr notchHwnd = _getNotchHwnd();
        if (notchHwnd == IntPtr.Zero)
        {
            return false;
        }

        bool hideExcl = _settings.HideOnExclusiveFullscreen || _settings.HideUnderFullscreenWhenIdle;
        bool hideWin = _settings.HideOnWindowedFullscreen || _settings.HideUnderFullscreenWhenIdle;
        bool frozen = _isVisibilityFrozen?.Invoke() == true;
        bool suppressed = _isAutoHideSuppressed?.Invoke() == true;
        IntPtr targetHwnd = !frozen && foregroundHwnd == IntPtr.Zero && !suppressed
            && (hideExcl || hideWin)
            ? _getForegroundWindow()
            : foregroundHwnd;

        bool currentHidden = Volatile.Read(ref _isHiddenByFullscreen);
        uint flags = (hideExcl ? FlagHideExclusive : 0u)
            | (hideWin ? FlagHideWindowed : 0u)
            | (suppressed ? FlagSuppressed : 0u)
            | (force ? FlagForce : 0u)
            | (frozen ? FlagFrozen : 0u)
            | (currentHidden ? FlagCurrentHidden : 0u)
            | FlagSyncHidden;

        var eval = _coordinator.EvaluateFullscreen(new PlatformShellNative.VnFullscreenEvalRequest
        {
            FgHwnd = targetHwnd,
            NotchHwnd = notchHwnd,
            NowMs = Environment.TickCount64,
            Flags = flags
        });

        if (eval.RecheckNeeded != 0)
        {
            RecheckNeeded?.Invoke();
        }

        bool shrinkEnabled = _settings.ShrinkOnFullscreen;
        if (shrinkEnabled)
        {
            IntPtr fg = !frozen && foregroundHwnd == IntPtr.Zero ? _getForegroundWindow() : foregroundHwnd;
            bool fsActive = !frozen && fg != IntPtr.Zero && _probeFullscreenAppActive(fg, notchHwnd);
            bool prevFs = Volatile.Read(ref _isFullscreenAppActive);
            if (fsActive != prevFs)
            {
                Volatile.Write(ref _isFullscreenAppActive, fsActive);
                FullscreenAppStateChanged?.Invoke(fsActive);
            }
        }
        else if (Volatile.Read(ref _isFullscreenAppActive))
        {
            Volatile.Write(ref _isFullscreenAppActive, false);
            FullscreenAppStateChanged?.Invoke(false);
        }

        if (eval.Changed == 0)
        {
            return false;
        }

        Volatile.Write(ref _isHiddenByFullscreen, eval.Hidden != 0);
        HideStateChanged?.Invoke(eval.Hidden != 0);
        return true;
    }

    public void Reset()
    {
        if (_disposed)
        {
            return;
        }

        bool wasHidden = Volatile.Read(ref _isHiddenByFullscreen);
        var eval = _coordinator.EvaluateFullscreen(new PlatformShellNative.VnFullscreenEvalRequest
        {
            FgHwnd = IntPtr.Zero,
            NotchHwnd = IntPtr.Zero,
            NowMs = Environment.TickCount64,
            Flags = FlagSuppressed | FlagForce | (wasHidden ? FlagCurrentHidden : 0u) | FlagSyncHidden
        });

        Volatile.Write(ref _isHiddenByFullscreen, false);
        if (wasHidden || eval.Changed != 0)
        {
            HideStateChanged?.Invoke(false);
        }
    }

    private void SyncTimerState()
    {
        if (_disposed)
        {
            return;
        }

        bool enabled = _settings.HideOnExclusiveFullscreen || _settings.HideOnWindowedFullscreen || _settings.HideUnderFullscreenWhenIdle || _settings.ShrinkOnFullscreen;
        if (enabled == _pollActive)
        {
            return;
        }

        _pollActive = enabled;
        _pollTimer.Change(enabled ? PollIntervalMs : Timeout.Infinite, enabled ? PollIntervalMs : Timeout.Infinite);
    }

    private void PollTimer_Tick(object? state)
    {
        if (_disposed || Interlocked.Exchange(ref _pollRunning, 1) != 0)
        {
            return;
        }

        try
        {
            var settings = Volatile.Read(ref _settings);
            IntPtr notchHwnd = _getNotchHwnd();
            if (notchHwnd == IntPtr.Zero || _isVisibilityFrozen?.Invoke() == true)
            {
                return;
            }

            bool hidden = Volatile.Read(ref _isHiddenByFullscreen);
            bool suppressed = _isAutoHideSuppressed?.Invoke() == true;
            bool wake = hidden && suppressed;
            if (!wake)
            {
                IntPtr foreground = _getForegroundWindow();
                if (!suppressed)
                {
                    bool hideExcl = settings.HideOnExclusiveFullscreen || settings.HideUnderFullscreenWhenIdle;
                    bool hideWin = settings.HideOnWindowedFullscreen || settings.HideUnderFullscreenWhenIdle;
                    wake = FullscreenDetector.ShouldHideForFullscreen(
                        foreground,
                        notchHwnd,
                        hideExcl,
                        hideWin) != hidden;
                }
                if (!wake && settings.ShrinkOnFullscreen)
                {
                    bool fs = Volatile.Read(ref _isFullscreenAppActive);
                    wake = _probeFullscreenAppActive(foreground, notchHwnd) != fs;
                }
            }

            if (!wake || _dispatcher.HasShutdownStarted || Interlocked.Exchange(ref _wakePending, 1) != 0)
            {
                return;
            }

            _dispatcher.BeginInvoke(DispatcherPriority.Background, _applyPolledState);
        }
        catch (Exception)
        {
            // Sampling is best effort; the next tick retries.
        }
        finally
        {
            Volatile.Write(ref _pollRunning, 0);
        }
    }

    private void ApplyPolledState()
    {
        Volatile.Write(ref _wakePending, 0);
        if (!_disposed)
        {
            Evaluate(default, force: false);
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _pollActive = false;
        _pollTimer.Dispose();
        _coordinator.Dispose();
    }
}
