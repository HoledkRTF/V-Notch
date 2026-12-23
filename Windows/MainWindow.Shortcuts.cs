using System;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Input;
using VNotch.Controllers;
using VNotch.Services;

namespace VNotch;

public partial class MainWindow
{
    private GlobalShortcutsController? _globalShortcuts;
    private KeepAwakeService? _keepAwake;
    private Func<AudioMixerService>? _audioMixerFactory;
    private AudioMixerService? _shortcutAudioMixer;
    private float _micVolumeBeforeMute = 0.5f;

    internal KeepAwakeService KeepAwake => _keepAwake ??= CreateKeepAwakeService();
    internal bool IsGlobalShortcutRegistered(GlobalShortcutAction action) =>
        _globalShortcuts?.IsRegistered(action) == true;

    private KeepAwakeService CreateKeepAwakeService()
    {
        var service = new KeepAwakeService();
        service.StateChanged += KeepAwake_StateChanged;
        return service;
    }

    private void InitializeGlobalShortcuts()
    {
        _ = KeepAwake;
        _globalShortcuts ??= new GlobalShortcutsController(
            this,
            ToggleNotchFromShortcut,
            ToggleKeepAwake,
            ToggleMicrophoneMute,
            ToggleTimerFromShortcut);
        _globalShortcuts.Apply(_settings);
        LocalizeKeepAwake();
        UpdateKeepAwakeButton();
    }

    private void ToggleNotchFromShortcut()
    {
        if (_cleanedUp || IsGreetingInteractionBlocked) return;
        ToggleNotch_Click(this, new RoutedEventArgs());
    }

    private void ToggleKeepAwake()
    {
        if (_cleanedUp) return;
        var keepAwake = KeepAwake;
        if (keepAwake.IsActive)
        {
            keepAwake.Disable();
        }
        else
        {
            keepAwake.Enable(_settings.KeepAwakeMinutes);
        }
    }

    private void ToggleMicrophoneMute()
    {
        if (_cleanedUp) return;
        try
        {
            var mixer = _shortcutAudioMixer ??= _audioMixerFactory?.Invoke();
            if (mixer == null)
            {
                RuntimeLog.Warn("SHORTCUTS", "Microphone mute is unavailable: no audio mixer service.");
                return;
            }

            float current = mixer.GetCaptureVolume();
            if (current > 0.0001f)
            {
                _micVolumeBeforeMute = current;
                mixer.SetCaptureVolume(0f);
            }
            else
            {
                mixer.SetCaptureVolume(_micVolumeBeforeMute > 0.0001f ? _micVolumeBeforeMute : 0.5f);
            }
        }
        catch (Exception ex)
        {
            RuntimeLog.Warn("SHORTCUTS", $"Microphone mute failed: {ex.Message}");
        }
    }

    private void ToggleTimerFromShortcut()
    {
        if (_cleanedUp || IsGreetingInteractionBlocked) return;
        if (_isCountdownRunning)
        {
            CountdownController.Pause();
            CountdownWidget.SetCountdownStartVisual(false);
        }
        else
        {
            if (_viewModel.Timer.Remaining <= TimeSpan.Zero)
            {
                CountdownController.Reset();
            }
            CountdownController.Start();
            CountdownWidget.SetCountdownStartVisual(true);
        }
        CountdownWidget.RefreshProgress();
    }

    private void KeepAwake_StateChanged(object? sender, EventArgs e)
    {
        if (_cleanedUp) return;
        if (Dispatcher.CheckAccess())
        {
            UpdateKeepAwakeButton();
        }
        else
        {
            Dispatcher.BeginInvoke(new Action(UpdateKeepAwakeButton));
        }
    }

    private void KeepAwake_Click(object sender, MouseButtonEventArgs e) => ToggleKeepAwake();

    private void KeepAwake30_Click(object sender, RoutedEventArgs e)
    {
        if (_cleanedUp) return;
        KeepAwake.Enable(30);
        PersistKeepAwakeMinutes(30);
    }

    private void KeepAwake60_Click(object sender, RoutedEventArgs e)
    {
        if (_cleanedUp) return;
        KeepAwake.Enable(60);
        PersistKeepAwakeMinutes(60);
    }

    private void KeepAwakeOff_Click(object sender, RoutedEventArgs e)
    {
        if (_cleanedUp) return;
        KeepAwake.Disable();
    }

    private void PersistKeepAwakeMinutes(int minutes)
    {
        _settings.KeepAwakeMinutes = minutes;
        _settingsService.SaveAsync(_settings).SafeFireAndForget("SETTINGS-SAVE");
    }

    private void UpdateKeepAwakeButton()
    {
        if (KeepAwakeButton == null) return;
        bool active = _keepAwake?.IsActive == true;
        KeepAwakeButton.Opacity = active ? 1.0 : 0.68;
        KeepAwakeButton.ToolTip = Loc.Get(active ? "settings.keepAwake.on" : "settings.keepAwake.off");
        AutomationProperties.SetName(KeepAwakeButton, Loc.Get("settings.shortcuts.keepAwake"));
        if (KeepAwakeMenuOff != null) KeepAwakeMenuOff.Header = Loc.Get("keepAwake.turnOff");
    }

    private void LocalizeKeepAwake()
    {
        if (KeepAwakeMenu30 != null) KeepAwakeMenu30.Header = Loc.Get("settings.keepAwake.30");
        if (KeepAwakeMenu60 != null) KeepAwakeMenu60.Header = Loc.Get("settings.keepAwake.60");
        UpdateKeepAwakeButton();
    }

    internal string? GetGlobalShortcutError(string gesture)
    {
        if (_globalShortcuts == null || string.IsNullOrWhiteSpace(gesture)) return null;
        return _globalShortcuts.GetErrorForGesture(gesture);
    }

    private void SetAudioMixerFactory(Func<AudioMixerService>? audioMixerFactory)
    {
        _audioMixerFactory = audioMixerFactory;
    }

    private void DisposeGlobalShortcuts()
    {
        _globalShortcuts?.Dispose();
        _globalShortcuts = null;
        if (_keepAwake != null)
        {
            _keepAwake.StateChanged -= KeepAwake_StateChanged;
            _keepAwake.Dispose();
            _keepAwake = null;
        }
        _shortcutAudioMixer = null;
    }
}
