using System.Runtime.InteropServices;
using System.Windows.Interop;

namespace UsbSerialTray.Services;

/// <summary>
/// Listens for USB-hub device-interface arrival/removal notifications via
/// RegisterDeviceNotification. No WMI, no polling: the system pushes events.
/// </summary>
public sealed class DeviceEventWatcher : IDisposable
{
    private const int WmDeviceChange = 0x0219;
    private const int DbtDeviceArrival = 0x8000;
    private const int DbtDeviceRemoveComplete = 0x8004;
    private const int DbtDevTypDeviceInterface = 0x00000005;
    private const int WsPopup = unchecked((int)0x80000000);

    // GUID_DEVINTERFACE_USB_HUB
    private static readonly Guid UsbHubInterface = new("f18a0e88-c30c-11d0-8815-00a0c906bed8");

    private HwndSource? _source;
    private IntPtr _notification;

    public event Action? Changed;

    public bool Running { get; private set; }

    public void Start()
    {
        if (Running) return;
        try
        {
            var parameters = new HwndSourceParameters("UsbSerialTrayDeviceWatcher")
            {
                Width = 0,
                Height = 0,
                PositionX = -10000,
                PositionY = -10000,
                WindowStyle = WsPopup,
            };
            _source = new HwndSource(parameters);
            _source.AddHook(WndProc);

            var filter = new DeviceBroadcastInterface
            {
                Size = Marshal.SizeOf<DeviceBroadcastInterface>(),
                DeviceType = DbtDevTypDeviceInterface,
                Reserved = 0,
                ClassGuid = UsbHubInterface,
            };
            var buffer = Marshal.AllocHGlobal(filter.Size);
            try
            {
                Marshal.StructureToPtr(filter, buffer, false);
                _notification = RegisterDeviceNotification(_source.Handle, buffer, 0);
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }

            Running = true;
            Log.Write(_notification != IntPtr.Zero
                ? "USB Hub 事件订阅已启用（RegisterDeviceNotification）"
                : "USB Hub 事件订阅失败，将退回低频探测");
        }
        catch (Exception ex)
        {
            Log.Write("USB 事件订阅异常，将退回低频探测：" + ex.Message);
            Running = false;
        }
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WmDeviceChange)
        {
            var reason = wParam.ToInt32();
            if (reason is DbtDeviceArrival or DbtDeviceRemoveComplete)
                Changed?.Invoke();
        }
        return IntPtr.Zero;
    }

    public void Dispose()
    {
        if (_notification != IntPtr.Zero)
        {
            UnregisterDeviceNotification(_notification);
            _notification = IntPtr.Zero;
        }
        if (_source is not null)
        {
            _source.RemoveHook(WndProc);
            _source.Dispose();
            _source = null;
        }
        Running = false;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DeviceBroadcastInterface
    {
        public int Size;
        public int DeviceType;
        public int Reserved;
        public Guid ClassGuid;
    }

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr RegisterDeviceNotification(IntPtr hRecipient, IntPtr notificationFilter, int flags);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnregisterDeviceNotification(IntPtr handle);
}
