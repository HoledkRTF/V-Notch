using System;
using System.Windows;
using System.Windows.Controls;
using VNotch.Controllers;
using VNotch.Models;
using VNotch.Services;

namespace VNotch;

public partial class SettingsWindow
{
    private readonly Func<string, string?>? _shortcutError;

    private void LoadShortcuts(NotchSettings settings)
    {
        ShortcutToggleNotchBox.Text = settings.ToggleNotchHotkey ?? "";
        ShortcutKeepAwakeBox.Text = settings.KeepAwakeHotkey ?? "";
        ShortcutMuteMicBox.Text = settings.MuteMicHotkey ?? "";
        ShortcutTimerBox.Text = settings.TimerHotkey ?? "";
        PopulateKeepAwakeDurations(settings.KeepAwakeMinutes);
        ShortcutHint.Text = Loc.Get("settings.shortcuts.hint");
    }

    private void PopulateKeepAwakeDurations(int selectedMinutes)
    {
        if (KeepAwakeDurationCombo == null) return;
        KeepAwakeDurationCombo.Items.Clear();
        var options = new (string Key, int Minutes)[]
        {
            ("settings.keepAwake.always", 0),
            ("settings.keepAwake.30", 30),
            ("settings.keepAwake.60", 60),
        };
        int selectedIndex = 0;
        for (int i = 0; i < options.Length; i++)
        {
            KeepAwakeDurationCombo.Items.Add(new ComboBoxItem
            {
                Content = Loc.Get(options[i].Key),
                Tag = options[i].Minutes
            });
            if (options[i].Minutes == selectedMinutes) selectedIndex = i;
        }
        KeepAwakeDurationCombo.SelectedIndex = selectedIndex;
    }

    private void ReadShortcuts(NotchSettings snapshot)
    {
        snapshot.ToggleNotchHotkey = ShortcutToggleNotchBox.Text.Trim();
        snapshot.KeepAwakeHotkey = ShortcutKeepAwakeBox.Text.Trim();
        snapshot.MuteMicHotkey = ShortcutMuteMicBox.Text.Trim();
        snapshot.TimerHotkey = ShortcutTimerBox.Text.Trim();
        if (KeepAwakeDurationCombo.SelectedItem is ComboBoxItem item && item.Tag is int minutes)
        {
            snapshot.KeepAwakeMinutes = minutes;
        }
    }

    private void LocalizeShortcuts()
    {
        ShortcutsHeader.Text = Loc.Get("settings.shortcuts");
        ShortcutToggleNotchLabel.Text = Loc.Get("settings.shortcuts.toggleNotch");
        ShortcutKeepAwakeLabel.Text = Loc.Get("settings.shortcuts.keepAwake");
        ShortcutMuteMicLabel.Text = Loc.Get("settings.shortcuts.muteMic");
        ShortcutTimerLabel.Text = Loc.Get("settings.shortcuts.timer");
        KeepAwakeDurationLabel.Text = Loc.Get("settings.keepAwakeDuration");
        ShortcutHint.Text = Loc.Get("settings.shortcuts.hint");
        int selected = 0;
        if (KeepAwakeDurationCombo.SelectedItem is ComboBoxItem current && current.Tag is int minutes)
            selected = minutes;
        _isLoadingSettings = true;
        try
        {
            PopulateKeepAwakeDurations(selected);
        }
        finally
        {
            _isLoadingSettings = false;
        }
    }

    private void ShortcutBox_LostFocus(object sender, RoutedEventArgs e)
    {
        if (_isLoadingSettings) return;
        if (sender is not TextBox box) return;
        string gesture = box.Text.Trim();
        box.Text = gesture;
        string? error = gesture.Length == 0
            ? null
            : GlobalShortcutsController.ValidateGesture(gesture) ?? _shortcutError?.Invoke(gesture);
        if (error != null)
        {
            ShortcutHint.Text = error;
            return;
        }
        ApplyPreview(ReadSettingsFromUi());
        ShortcutHint.Text = Loc.Get("settings.shortcuts.hint");
    }

    private void ShortcutSetting_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_isLoadingSettings) return;
        PushLivePreview();
    }
}
