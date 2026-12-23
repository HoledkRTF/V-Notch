using System.Runtime.InteropServices;
using System.Windows.Threading;

namespace VNotch.Services;

internal sealed class KeepAwakeService : IDisposable
{
    private const int PowerRequestDisplayRequired = 0;
    private const int PowerRequestSystemRequired = 1;
    private const int ReasonContextVersion = 0;
    private const uint ReasonSimpleString = 0x1;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ReasonContext
    {
        public uint Version;
        public uint Flags;
        [MarshalAs(UnmanagedType.LPWStr)]
        public string SimpleReasonString;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr PowerCreateRequest(ref ReasonContext context);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool PowerSetRequest(IntPtr powerRequest, int requestType);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool PowerClearRequest(IntPtr powerRequest, int requestType);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);

    private readonly Func<bool> _acquirePowerRequest;
    private readonly Action _releasePowerRequest;
    private readonly Func<DateTimeOffset> _utcNow;
    private readonly DispatcherTimer? _expiryTimer;
    private IntPtr _requestHandle;
    private bool _disposed;

    public bool IsActive { get; private set; }
    public DateTimeOffset? ExpiresAtUtc { get; private set; }
    public int SelectedDurationMinutes { get; private set; }

    public event EventHandler? StateChanged;

    public KeepAwakeService()
    {
        _acquirePowerRequest = AcquireWin32;
        _releasePowerRequest = ReleaseWin32;
        _utcNow = () => DateTimeOffset.UtcNow;
        _expiryTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(15) };
        _expiryTimer.Tick += (_, _) => CheckExpiry();
    }

    internal KeepAwakeService(
        Func<bool> acquirePowerRequest,
        Action releasePowerRequest,
        Func<DateTimeOffset> utcNow)
    {
        _acquirePowerRequest = acquirePowerRequest;
        _releasePowerRequest = releasePowerRequest;
        _utcNow = utcNow;
    }

    public TimeSpan? Remaining
    {
        get
        {
            if (!IsActive || ExpiresAtUtc is not DateTimeOffset expires)
            {
                return null;
            }

            var remaining = expires - _utcNow();
            return remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero;
        }
    }

    public bool Enable(int durationMinutes = 0)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        int clamped = Math.Max(0, durationMinutes);
        if (!IsActive && !_acquirePowerRequest())
        {
            RuntimeLog.Warn("KEEP-AWAKE", "Could not acquire Windows power request.");
            return false;
        }

        IsActive = true;
        SelectedDurationMinutes = clamped;
        ExpiresAtUtc = clamped > 0 ? _utcNow().AddMinutes(clamped) : null;
        if (_expiryTimer != null)
        {
            if (ExpiresAtUtc.HasValue)
            {
                _expiryTimer.Start();
            }
            else
            {
                _expiryTimer.Stop();
            }
        }

        RuntimeLog.Log("KEEP-AWAKE", clamped > 0 ? $"Enabled for {clamped} min" : "Enabled until turned off");
        StateChanged?.Invoke(this, EventArgs.Empty);
        return true;
    }

    public void Disable()
    {
        if (!IsActive)
        {
            return;
        }

        IsActive = false;
        SelectedDurationMinutes = 0;
        ExpiresAtUtc = null;
        _expiryTimer?.Stop();
        _releasePowerRequest();
        RuntimeLog.Log("KEEP-AWAKE", "Disabled");
        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    public bool Toggle(int durationMinutes = 0)
    {
        if (IsActive)
        {
            Disable();
            return false;
        }

        return Enable(durationMinutes);
    }

    internal void CheckExpiry()
    {
        if (IsActive && ExpiresAtUtc is DateTimeOffset expires && _utcNow() >= expires)
        {
            Disable();
        }
    }

    private bool AcquireWin32()
    {
        if (_requestHandle != IntPtr.Zero)
        {
            return true;
        }

        var context = new ReasonContext
        {
            Version = ReasonContextVersion,
            Flags = ReasonSimpleString,
            SimpleReasonString = "V-Notch Keep Screen Awake"
        };
        var handle = PowerCreateRequest(ref context);
        if (handle == IntPtr.Zero || handle == new IntPtr(-1))
        {
            return false;
        }

        if (!PowerSetRequest(handle, PowerRequestSystemRequired)
            || !PowerSetRequest(handle, PowerRequestDisplayRequired))
        {
            PowerClearRequest(handle, PowerRequestDisplayRequired);
            PowerClearRequest(handle, PowerRequestSystemRequired);
            CloseHandle(handle);
            return false;
        }

        _requestHandle = handle;
        return true;
    }

    private void ReleaseWin32()
    {
        var handle = _requestHandle;
        if (handle == IntPtr.Zero)
        {
            return;
        }

        _requestHandle = IntPtr.Zero;
        PowerClearRequest(handle, PowerRequestDisplayRequired);
        PowerClearRequest(handle, PowerRequestSystemRequired);
        CloseHandle(handle);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _expiryTimer?.Stop();
        if (IsActive)
        {
            IsActive = false;
            ExpiresAtUtc = null;
            SelectedDurationMinutes = 0;
        }

        _releasePowerRequest();
    }
}
