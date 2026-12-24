using System;
using System.Windows;
using VNotch.Controllers;
using VNotch.Controls;
using VNotch.Services;

namespace VNotch;

public partial class MainWindow
{
    private bool _pixelPetCharging;
    private bool _pixelPetLowBattery;
    private bool _compactPetVisible;
    private bool _compactPausedPetVisible;

    private void ApplyPixelPetSettings()
    {
        var species = PixelPetRules.ParseSpecies(_settings.PixelPetSpecies);
        bool reactToCursor = _settings.PixelPetReactToCursor;
        bool sleepAtNight = _settings.PixelPetSleepAtNight;
        if (PixelPet != null)
        {
            PixelPet.Visibility = _settings.ShowPixelPet ? Visibility.Visible : Visibility.Collapsed;
            PixelPet.Species = species;
            PixelPet.ReactToCursor = reactToCursor;
            PixelPet.SleepAtNight = sleepAtNight;
        }
        if (ExpandedPixelPet != null)
        {
            ExpandedPixelPet.Species = species;
            ExpandedPixelPet.ReactToCursor = reactToCursor;
            ExpandedPixelPet.SleepAtNight = sleepAtNight;
        }
        if (CompactPixelPet != null)
        {
            CompactPixelPet.Species = species;
            CompactPixelPet.ReactToCursor = reactToCursor;
            CompactPixelPet.SleepAtNight = sleepAtNight;
        }
        RefreshPixelPetTimerState();
        UpdatePixelPetState();
        UpdateExpandedPetVisibility();
    }

    private PixelPetMood ResolvePixelPetMood(out bool hasMedia, out bool isPlaying)
    {
        var info = _currentMediaInfo;
        hasMedia = info != null && !string.IsNullOrEmpty(info.CurrentTrack);
        isPlaying = hasMedia && info!.IsPlaying;
        var input = new PixelPetInput(
            HasMedia: hasMedia,
            IsPlaying: isPlaying,
            IsCharging: _pixelPetCharging,
            IsLowBattery: _pixelPetLowBattery,
            TimerDone: false,
            ReduceMotion: AnimationConfig.ReduceMotion,
            IsNight: _settings.PixelPetSleepAtNight && PixelPetRules.IsNightTime(DateTime.Now));
        return PixelPetRules.SelectMood(input);
    }

    private void UpdatePixelPetState()
    {
        if (PixelPet == null) return;
        var mood = ResolvePixelPetMood(out bool hasMedia, out bool isPlaying);
        PixelPet.Mood = mood;
        if (ExpandedPixelPet != null) ExpandedPixelPet.Mood = mood;
        UpdateCompactPetState(_settings.ShowPixelPet && _isMusicCompactMode && hasMedia, mood, isPlaying);
    }

    private void UpdateCompactPetState(bool show, PixelPetMood mood, bool isPlaying)
    {
        if (CompactPixelPet == null) return;
        CompactPixelPet.Mood = mood;
        bool pausedPet = show && !isPlaying;
        if (_compactPetVisible == show && _compactPausedPetVisible == pausedPet) return;
        _compactPetVisible = show;
        _compactPausedPetVisible = pausedPet;
        if (show)
        {
            CompactPixelPet.BeginAnimation(OpacityProperty, null);
            CompactPixelPet.Opacity = 1;
            CompactPixelPet.Visibility = Visibility.Visible;
            if (pausedPet)
            {
                MusicViz.BeginAnimation(OpacityProperty, null);
                MusicViz.Visibility = Visibility.Collapsed;
            }
            else
            {
                ShowMusicVisualizer(animate: false);
            }
        }
        else
        {
            CompactPixelPet.Visibility = Visibility.Collapsed;
            if (_isMusicCompactMode && !_isClipboardPeekActive && !_isVolumeIndicatorActive &&
                _compactPillArbiter.ActiveSlot == CompactPillSlot.None)
            {
                ShowMusicVisualizer(animate: false);
            }
        }

        if (_privacyIndicatorsVisible) UpdatePrivacyDotPosition(animate: true);
    }

    private void UpdateExpandedPetVisibility()
    {
        if (ExpandedPixelPet == null) return;
        bool show = _settings.ShowPixelPet && _navigationVisualTarget == VNotch.Models.NotchView.Media;
        ExpandedPixelPet.BeginAnimation(OpacityProperty, null);
        ExpandedPixelPet.Opacity = show ? 1 : 0;
        ExpandedPixelPet.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
    }

    private void SetPixelPetBatteryState(bool charging, bool lowBattery)
    {
        if (_pixelPetCharging == charging && _pixelPetLowBattery == lowBattery) return;
        _pixelPetCharging = charging;
        _pixelPetLowBattery = lowBattery;
        UpdatePixelPetState();
    }

    private void NotifyPixelPetTimerEnded() => PixelPet?.NotifyTimerEnded();

    private void RefreshPixelPetMotionPreference() => PixelPet?.RefreshMotionPreference();

    private void RefreshPixelPetTimerState()
    {
        bool running = _viewModel.Timer.IsRunning;
        if (PixelPet != null) PixelPet.TimerRunning = running;
        if (ExpandedPixelPet != null) ExpandedPixelPet.TimerRunning = running;
        if (CompactPixelPet != null) CompactPixelPet.TimerRunning = running;
    }
}
