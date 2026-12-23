using System.Windows;
using System.Windows.Interop;
using VNotch.Interop;
using VNotch.Models;
using VNotch.Services;

namespace VNotch.Controllers;

internal enum GlobalShortcutAction
{
    ToggleNotch,
    ToggleKeepAwake,
    MuteMicrophone,
    ToggleTimer
}

internal sealed class GlobalShortcutsController : IDisposable
{
    private const uint ModNoRepeat = 0x4000;
    private const int ToggleNotchId = 0x5651;
    private const int ToggleKeepAwakeId = 0x5652;
    private const int MuteMicrophoneId = 0x5653;
    private const int ToggleTimerId = 0x5654;

    private readonly Window _host;
    private readonly Dictionary<GlobalShortcutAction, (int Id, Action Handler, string Gesture, bool Registered, string? Error)> _bindings;
    private HwndSource? _source;
    private bool _disposed;

    internal GlobalShortcutsController(
        Window host,
        Action toggleNotch,
        Action toggleKeepAwake,
        Action muteMicrophone,
        Action toggleTimer)
    {
        _host = host;
        _bindings = new()
        {
            [GlobalShortcutAction.ToggleNotch] = (ToggleNotchId, toggleNotch, string.Empty, false, null),
            [GlobalShortcutAction.ToggleKeepAwake] = (ToggleKeepAwakeId, toggleKeepAwake, string.Empty, false, null),
            [GlobalShortcutAction.MuteMicrophone] = (MuteMicrophoneId, muteMicrophone, string.Empty, false, null),
            [GlobalShortcutAction.ToggleTimer] = (ToggleTimerId, toggleTimer, string.Empty, false, null),
        };
        host.SourceInitialized += OnSourceInitialized;
        Attach();
    }

    internal string? GetError(GlobalShortcutAction action) => _bindings[action].Error;

    internal string? GetErrorForGesture(string gesture)
    {
        string normalized = gesture.Trim();
        foreach (var entry in _bindings.Values)
        {
            if (string.Equals(entry.Gesture, normalized, StringComparison.OrdinalIgnoreCase))
            {
                return entry.Error;
            }
        }
        return null;
    }

    internal bool IsRegistered(GlobalShortcutAction action) => _bindings[action].Registered;

    internal void Apply(NotchSettings settings)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ApplySingle(GlobalShortcutAction.ToggleNotch, settings.ToggleNotchHotkey);
        ApplySingle(GlobalShortcutAction.ToggleKeepAwake, settings.KeepAwakeHotkey);
        ApplySingle(GlobalShortcutAction.MuteMicrophone, settings.MuteMicHotkey);
        ApplySingle(GlobalShortcutAction.ToggleTimer, settings.TimerHotkey);
    }

    internal static string? ValidateGesture(string gesture)
    {
        if (string.IsNullOrWhiteSpace(gesture))
        {
            return null;
        }

        if (string.Equals(gesture.Trim(), "Alt+Space", StringComparison.OrdinalIgnoreCase))
        {
            return Loc.Get("shortcut.reservedSpotlight");
        }

        if (!ClipboardHotkeyController.TryParse(gesture, out uint modifiers, out uint key))
        {
            return Loc.Get("shortcut.invalid");
        }

        NativeResult.RequireSuccess(
            PlatformShellNative.vn_hotkey_is_os_reserved(modifiers, key, out byte reserved),
            nameof(PlatformShellNative.vn_hotkey_is_os_reserved));
        return reserved != 0 ? Loc.Get("shortcut.osReserved") : null;
    }

    private void ApplySingle(GlobalShortcutAction action, string? gesture)
    {
        var current = _bindings[action];
        string normalized = gesture?.Trim() ?? string.Empty;
        if (_source is { IsDisposed: false } && current.Registered)
        {
            Win32Interop.UnregisterHotKey(_source.Handle, current.Id);
        }

        if (string.IsNullOrEmpty(normalized) || _source == null || _source.IsDisposed)
        {
            _bindings[action] = (current.Id, current.Handler, normalized, false, null);
            return;
        }

        string? error = ValidateGesture(normalized);
        if (error != null)
        {
            _bindings[action] = (current.Id, current.Handler, normalized, false, error);
            RuntimeLog.Warn("SHORTCUTS", $"{action} rejected ({normalized}): {error}");
            return;
        }

        ClipboardHotkeyController.TryParse(normalized, out uint modifiers, out uint key);
        bool ok = Win32Interop.RegisterHotKey(_source.Handle, current.Id, modifiers | ModNoRepeat, key);
        string? regError = ok ? null : Loc.Get("clipboard.hotkeyConflict");
        if (!ok)
        {
            RuntimeLog.Warn("SHORTCUTS", $"{action} unavailable ({normalized})");
        }

        _bindings[action] = (current.Id, current.Handler, normalized, ok, regError);
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        Attach();
        foreach (var action in _bindings.Keys.ToArray())
        {
            ApplySingle(action, _bindings[action].Gesture);
        }
    }

    private void Attach()
    {
        if (_disposed)
        {
            return;
        }

        var hwnd = new WindowInteropHelper(_host).Handle;
        if (hwnd == IntPtr.Zero || _source != null)
        {
            return;
        }

        _source = HwndSource.FromHwnd(hwnd);
        _source?.AddHook(WndProc);
    }

    private IntPtr WndProc(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (message != Win32Interop.WM_HOTKEY)
        {
            return IntPtr.Zero;
        }

        long id = wParam.ToInt64();
        foreach (var entry in _bindings.Values)
        {
            if (entry.Id == id)
            {
                handled = true;
                var handler = entry.Handler;
                _host.Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (_source != null)
                    {
                        handler();
                    }
                }));
                break;
            }
        }

        return IntPtr.Zero;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _host.SourceInitialized -= OnSourceInitialized;
        if (_source is { IsDisposed: false })
        {
            foreach (var entry in _bindings.Values)
            {
                if (entry.Registered)
                {
                    Win32Interop.UnregisterHotKey(_source.Handle, entry.Id);
                }
            }

            _source.RemoveHook(WndProc);
        }

        _source = null;
    }
}
