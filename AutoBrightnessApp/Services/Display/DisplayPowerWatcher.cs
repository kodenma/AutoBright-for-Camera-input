using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Interop;
using Microsoft.Win32;

namespace AutoBrightnessApp.Services.Display;

/// <summary>
/// Windows のディスプレイ電源状態、スリープ／復帰、およびロック画面（Windows Hello / セキュアデスクトップ）を監視するクラス
/// </summary>
public sealed class DisplayPowerWatcher : IDisposable
{
    private const int WM_POWERBROADCAST = 0x0218;
    private const int PBT_APMSUSPEND = 0x0004;
    private const int PBT_APMRESUMESUSPEND = 0x0007;
    private const int PBT_APMRESUMEAUTOMATIC = 0x0012;
    private const int PBT_POWERSETTINGCHANGE = 0x8013;

    private const int WM_WTSSESSION_CHANGE = 0x02B1;
    private const int WTS_CONSOLE_CONNECT = 0x1;
    private const int WTS_CONSOLE_DISCONNECT = 0x2;
    private const int WTS_REMOTE_CONNECT = 0x3;
    private const int WTS_REMOTE_DISCONNECT = 0x4;
    private const int WTS_SESSION_LOCK = 0x7;
    private const int WTS_SESSION_UNLOCK = 0x8;

    private const int NOTIFY_FOR_THIS_SESSION = 0;
    private const int DEVICE_NOTIFY_WINDOW_HANDLE = 0x00000000;

    private const int WTS_CURRENT_SESSION = -1;
    private const int WTS_INFO_CLASS_SESSION_INFO_EX = 25;
    private const int WTS_SESSIONSTATE_LOCK = 0;

    private const uint DESKTOP_READOBJECTS = 0x0001;
    private const int UOI_NAME = 2;

    // モダンスタンバイ / Windows 10・11 標準のディスプレイ電源状態 GUID (0=Off, 1=On, 2=Dimmed)
    private static readonly Guid GUID_CONSOLE_DISPLAY_STATE = new("6FE69556-704A-47A0-8F24-C28D936FDA47");
    // 従来のモニター電源状態 GUID (0=Off, 1=On)
    private static readonly Guid GUID_MONITOR_POWER_ON = new("02731015-4510-4526-99E6-E5A17EBD1AEA");

    private HwndSource? _hwndSource;
    private IntPtr _consoleDisplayNotifyHandle;
    private IntPtr _monitorPowerNotifyHandle;
    private bool _wtsRegistered;
    private bool _isDisposed;

    private volatile bool _isDisplayOn = true;
    private volatile bool _isSessionLocked;
    private volatile bool _isSystemSuspended;

    public bool IsDisplayOn => _isDisplayOn;
    public bool IsSessionLocked => _isSessionLocked;
    public bool IsSystemSuspended => _isSystemSuspended;

    public event Action<bool>? DisplayPowerChanged;
    public event Action<bool>? SessionLockChanged;
    public event Action<bool>? SystemSuspendChanged;

    public DisplayPowerWatcher()
    {
        _isSessionLocked = IsWorkstationLockedOrSecureDesktop();

        try
        {
            var parameters = new HwndSourceParameters("AutoBrightPowerAndSessionSink")
            {
                Width = 0,
                Height = 0,
                WindowStyle = 0
            };

            _hwndSource = new HwndSource(parameters);
            _hwndSource.AddHook(WndProc);

            Guid consoleGuid = GUID_CONSOLE_DISPLAY_STATE;
            Guid monitorGuid = GUID_MONITOR_POWER_ON;
            _consoleDisplayNotifyHandle = RegisterPowerSettingNotification(
                _hwndSource.Handle, ref consoleGuid, DEVICE_NOTIFY_WINDOW_HANDLE);
            _monitorPowerNotifyHandle = RegisterPowerSettingNotification(
                _hwndSource.Handle, ref monitorGuid, DEVICE_NOTIFY_WINDOW_HANDLE);

            _wtsRegistered = WTSRegisterSessionNotification(_hwndSource.Handle, NOTIFY_FOR_THIS_SESSION);
            DebugLogger.Log("POWER_WATCH", $"電源・セッション監視開始: InitialLocked={_isSessionLocked}, WTSRegistered={_wtsRegistered}");
        }
        catch (Exception ex)
        {
            DebugLogger.Log("POWER_WATCH_ERR", $"電源・セッション監視ウィンドウ初期化失敗: {ex.Message}");
        }

        try
        {
            SystemEvents.PowerModeChanged += OnSystemPowerModeChanged;
            SystemEvents.SessionSwitch += OnSystemSessionSwitch;
        }
        catch { }
    }

    /// <summary>
    /// 現在のセッションがロック画面中、または UAC / Winlogon 等のセキュアデスクトップ上にあるかを同期判定する。
    /// 通知の遅延や Modern Standby 復帰直後の競合（画面オン通知がアンロックより先に来る等）を防ぐ。
    /// </summary>
    public static bool IsWorkstationLockedOrSecureDesktop()
    {
        // 1. WTSINFOEX で現在のセッションロック状態を直接確認（Windows 8/10/11: 0=LOCK, 1=UNLOCK）
        try
        {
            if (TryQueryWtsSessionLocked(out bool wtsLocked) && wtsLocked)
            {
                return true;
            }
        }
        catch { }

        // 2. アクティブな入力デスクトップを確認（ロック画面・UAC・Ctrl+Alt+Del 中は Winlogon となりアクセス拒否または "Default" 以外）
        IntPtr hDesktop = OpenInputDesktop(0, false, DESKTOP_READOBJECTS);
        if (hDesktop == IntPtr.Zero)
        {
            // セキュアデスクトップ（ロック画面・UAC等）は通常プロセスからアクセス拒否（ERROR_ACCESS_DENIED=5）になる
            int err = Marshal.GetLastWin32Error();
            if (err == 5 /* ERROR_ACCESS_DENIED */)
            {
                return true;
            }
            return false;
        }

        try
        {
            byte[] nameBuf = new byte[256];
            if (GetUserObjectInformation(hDesktop, UOI_NAME, nameBuf, nameBuf.Length, out int bytesNeeded) && bytesNeeded >= 2)
            {
                string desktopName = Encoding.Unicode.GetString(nameBuf, 0, Math.Min(nameBuf.Length, bytesNeeded - 2)).TrimEnd('\0');
                if (!string.Equals(desktopName, "Default", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }
        finally
        {
            CloseDesktop(hDesktop);
        }

        return false;
    }

    private static bool TryQueryWtsSessionLocked(out bool isLocked)
    {
        isLocked = false;
        if (!WTSQuerySessionInformation(
            IntPtr.Zero,
            WTS_CURRENT_SESSION,
            WTS_INFO_CLASS_SESSION_INFO_EX,
            out IntPtr pBuffer,
            out uint bytesReturned) || pBuffer == IntPtr.Zero)
        {
            return false;
        }

        try
        {
            // WTSINFOEX は 64bit 環境で Level(4B) + Padding(4B) + SessionId(4B) + SessionState(4B) + SessionFlags(4B)
            // 32bit 環境では Level(4B) + SessionId(4B) + SessionState(4B) + SessionFlags(4B)
            int flagsOffset = IntPtr.Size == 8 ? 16 : 12;
            if (bytesReturned < flagsOffset + 4) return false;

            uint level = (uint)Marshal.ReadInt32(pBuffer, 0);
            if (level != 1) return false;

            int sessionFlags = Marshal.ReadInt32(pBuffer, flagsOffset);
            // Windows 8 以降: WTS_SESSIONSTATE_LOCK = 0, WTS_SESSIONSTATE_UNLOCK = 1, UNKNOWN = -1
            if (sessionFlags == WTS_SESSIONSTATE_LOCK)
            {
                isLocked = true;
                return true;
            }
            if (sessionFlags == 1)
            {
                isLocked = false;
                return true;
            }
        }
        finally
        {
            WTSFreeMemory(pBuffer);
        }

        return false;
    }

    private void OnSystemPowerModeChanged(object sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode == PowerModes.Suspend)
        {
            UpdateSuspendState(true);
            UpdateDisplayState(false);
        }
        else if (e.Mode == PowerModes.Resume)
        {
            UpdateSuspendState(false);
            // スリープ復帰直後はロック画面の可能性が高いため同期確認を反映
            UpdateSessionLockState(IsWorkstationLockedOrSecureDesktop());
        }
    }

    private void OnSystemSessionSwitch(object sender, SessionSwitchEventArgs e)
    {
        switch (e.Reason)
        {
            case SessionSwitchReason.SessionLock:
            case SessionSwitchReason.ConsoleDisconnect:
            case SessionSwitchReason.RemoteDisconnect:
                UpdateSessionLockState(true);
                break;

            case SessionSwitchReason.SessionUnlock:
            case SessionSwitchReason.ConsoleConnect:
            case SessionSwitchReason.RemoteConnect:
                UpdateSessionLockState(false);
                break;
        }
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WM_WTSSESSION_CHANGE)
        {
            int reason = wParam.ToInt32();
            switch (reason)
            {
                case WTS_SESSION_LOCK:
                case WTS_CONSOLE_DISCONNECT:
                case WTS_REMOTE_DISCONNECT:
                    UpdateSessionLockState(true);
                    break;

                case WTS_SESSION_UNLOCK:
                case WTS_CONSOLE_CONNECT:
                case WTS_REMOTE_CONNECT:
                    UpdateSessionLockState(false);
                    break;
            }
            return IntPtr.Zero;
        }

        if (msg == WM_POWERBROADCAST)
        {
            int powerEvent = wParam.ToInt32();
            if (powerEvent == PBT_APMSUSPEND)
            {
                UpdateSuspendState(true);
                UpdateDisplayState(false);
                return IntPtr.Zero;
            }
            if (powerEvent == PBT_APMRESUMEAUTOMATIC || powerEvent == PBT_APMRESUMESUSPEND)
            {
                UpdateSuspendState(false);
                UpdateSessionLockState(IsWorkstationLockedOrSecureDesktop());
                return IntPtr.Zero;
            }

            if (powerEvent == PBT_POWERSETTINGCHANGE && lParam != IntPtr.Zero)
            {
                try
                {
                    var setting = Marshal.PtrToStructure<POWERBROADCAST_SETTING>(lParam);
                    if (setting.PowerSetting == GUID_CONSOLE_DISPLAY_STATE ||
                        setting.PowerSetting == GUID_MONITOR_POWER_ON)
                    {
                        int dataOffset = Marshal.OffsetOf<POWERBROADCAST_SETTING>(nameof(POWERBROADCAST_SETTING.Data)).ToInt32();
                        int state = setting.DataLength >= 4
                            ? Marshal.ReadInt32(lParam, dataOffset)
                            : setting.Data;
                        bool isOn = state != 0;
                        if (isOn)
                        {
                            // 画面オン直前にロック状態を最新化（ロック画面でのカメラ起動を防止）
                            UpdateSessionLockState(IsWorkstationLockedOrSecureDesktop());
                        }
                        UpdateDisplayState(isOn);
                    }
                }
                catch { }
            }
        }

        return IntPtr.Zero;
    }

    private void UpdateDisplayState(bool isOn)
    {
        if (_isDisplayOn == isOn) return;
        _isDisplayOn = isOn;
        DisplayPowerChanged?.Invoke(isOn);
    }

    private void UpdateSessionLockState(bool isLocked)
    {
        if (_isSessionLocked == isLocked) return;
        _isSessionLocked = isLocked;
        SessionLockChanged?.Invoke(isLocked);
    }

    private void UpdateSuspendState(bool isSuspended)
    {
        if (_isSystemSuspended == isSuspended) return;
        _isSystemSuspended = isSuspended;
        SystemSuspendChanged?.Invoke(isSuspended);
    }

    public void Dispose()
    {
        if (_isDisposed) return;
        _isDisposed = true;

        try { SystemEvents.PowerModeChanged -= OnSystemPowerModeChanged; } catch { }
        try { SystemEvents.SessionSwitch -= OnSystemSessionSwitch; } catch { }

        if (_consoleDisplayNotifyHandle != IntPtr.Zero)
        {
            try { UnregisterPowerSettingNotification(_consoleDisplayNotifyHandle); } catch { }
            _consoleDisplayNotifyHandle = IntPtr.Zero;
        }

        if (_monitorPowerNotifyHandle != IntPtr.Zero)
        {
            try { UnregisterPowerSettingNotification(_monitorPowerNotifyHandle); } catch { }
            _monitorPowerNotifyHandle = IntPtr.Zero;
        }

        if (_hwndSource != null)
        {
            if (_wtsRegistered)
            {
                try { WTSUnRegisterSessionNotification(_hwndSource.Handle); } catch { }
                _wtsRegistered = false;
            }
            try
            {
                _hwndSource.RemoveHook(WndProc);
                _hwndSource.Dispose();
            }
            catch { }
            _hwndSource = null;
        }
    }

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct POWERBROADCAST_SETTING
    {
        public Guid PowerSetting;
        public uint DataLength;
        public byte Data;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr RegisterPowerSettingNotification(
        IntPtr hRecipient, ref Guid PowerSettingGuid, int Flags);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnregisterPowerSettingNotification(IntPtr Handle);

    [DllImport("wtsapi32.dll", SetLastError = true)]
    private static extern bool WTSRegisterSessionNotification(IntPtr hWnd, int dwFlags);

    [DllImport("wtsapi32.dll", SetLastError = true)]
    private static extern bool WTSUnRegisterSessionNotification(IntPtr hWnd);

    [DllImport("wtsapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool WTSQuerySessionInformation(
        IntPtr hServer,
        int sessionId,
        int wtsInfoClass,
        out IntPtr ppBuffer,
        out uint pBytesReturned);

    [DllImport("wtsapi32.dll")]
    private static extern void WTSFreeMemory(IntPtr pMemory);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr OpenInputDesktop(uint dwFlags, bool fInherit, uint dwDesiredAccess);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool CloseDesktop(IntPtr hDesktop);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool GetUserObjectInformation(
        IntPtr hObj,
        int nIndex,
        byte[] pvInfo,
        int nLength,
        out int lpnLengthNeeded);
}
