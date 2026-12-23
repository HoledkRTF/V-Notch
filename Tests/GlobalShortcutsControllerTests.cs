using System.Windows;
using System.Windows.Interop;
using VNotch.Controllers;
using VNotch.Models;
using VNotch.Services;
using Xunit;

namespace VNotch.Tests;

[Collection("Localization")]
public sealed class GlobalShortcutsControllerTests
{
    [Fact]
    public void ValidateGestureKeepsSpotlightReservedAndAcceptsCoreShortcut()
    {
        Loc.SetLanguage("en");
        Assert.NotNull(GlobalShortcutsController.ValidateGesture("Alt+Space"));
        Assert.NotNull(GlobalShortcutsController.ValidateGesture("NotAValid+Key"));
        Assert.Null(GlobalShortcutsController.ValidateGesture("Ctrl+Alt+Shift+N"));
    }

    [Fact]
    public void HotkeyDispatchesEachActionOnceAndStopsAfterDisposal() => SharedStaTestRunner.RunAsync(async _ =>
    {
        Loc.SetLanguage("en");
        var window = new Window { ShowInTaskbar = false };
        var hwnd = new WindowInteropHelper(window).EnsureHandle();
        int notch = 0, awake = 0, mic = 0, timer = 0;
        var controller = new GlobalShortcutsController(window,
            () => notch++, () => awake++, () => mic++, () => timer++);
        try
        {
            controller.Apply(new NotchSettings
            {
                ToggleNotchHotkey = "Ctrl+Alt+Shift+N",
                KeepAwakeHotkey = "Ctrl+Alt+Shift+K",
                MuteMicHotkey = "Ctrl+Alt+Shift+M",
                TimerHotkey = "Ctrl+Alt+Shift+T"
            });
            var handler = typeof(GlobalShortcutsController).GetMethod("WndProc",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
            foreach (int id in new[] { 0x5651, 0x5652, 0x5653, 0x5654 })
            {
                object[] args = [hwnd, Win32Interop.WM_HOTKEY, (IntPtr)id, IntPtr.Zero, false];
                handler.Invoke(controller, args);
                Assert.True((bool)args[4]);
            }
            await window.Dispatcher.InvokeAsync(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
            Assert.Equal((1, 1, 1, 1), (notch, awake, mic, timer));
            controller.Dispose();
            object[] afterDispose = [hwnd, Win32Interop.WM_HOTKEY, (IntPtr)0x5651, IntPtr.Zero, false];
            handler.Invoke(controller, afterDispose);
            await window.Dispatcher.InvokeAsync(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
            Assert.Equal((1, 1, 1, 1), (notch, awake, mic, timer));
        }
        finally
        {
            controller.Dispose();
            window.Close();
        }
    });
}
