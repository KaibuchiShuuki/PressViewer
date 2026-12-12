using System.Runtime.InteropServices;

namespace PressViewer.Service;

/// <summary>
/// 监听系统挂起/恢复与显示器开关。
///
/// 服务跑在 Session 0（LocalSystem），<see cref="Microsoft.Win32.SystemEvents.PowerModeChanged"/>
/// 只覆盖交互式会话的电源广播，实测服务里从来没收到过 Suspend / Resume
/// （session 事件表里只有 ServiceStarted / ServiceStopped）。所以这里直接向 powrprof
/// 注册系统级回调：睡眠/休眠走 PBT_APMSUSPEND，合盖、息屏走显示器电源状态。
/// </summary>
internal static class PowerMonitor
{
    private const uint DEVICE_NOTIFY_CALLBACK = 2;

    private const uint PBT_APMSUSPEND = 0x0004;
    private const uint PBT_APMRESUMECRITICAL = 0x0006;
    private const uint PBT_APMRESUMESUSPEND = 0x0007;
    private const uint PBT_APMRESUMEAUTOMATIC = 0x0012;
    private const uint PBT_POWERSETTINGCHANGE = 0x8017;

    /// <summary>GUID_CONSOLE_DISPLAY_STATE：合盖、息屏、锁屏都会切换它。</summary>
    private static readonly Guid ConsoleDisplayState = new("6FE69556-704A-47A0-8F24-C28D936FDA47");

    /// <summary>系统即将挂起（睡眠 / 休眠 / 合盖）。</summary>
    public static event Action? Suspended;

    /// <summary>系统从挂起恢复。</summary>
    public static event Action? Resumed;

    /// <summary>显示器亮灭：参数 true 表示已点亮。</summary>
    public static event Action<bool>? DisplayStateChanged;

    private static readonly List<IntPtr> Handles = new();
    private static readonly object Gate = new();
    private static bool _initialized;

    [StructLayout(LayoutKind.Sequential)]
    private struct DeviceNotifySubscribeParameters
    {
        public IntPtr Callback;
        public IntPtr Context;
    }

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate uint DeviceNotifyCallback(IntPtr context, uint type, IntPtr setting);

    // 委托必须由托管侧持有，否则被 GC 回收后系统回调会踩空。
    private static readonly DeviceNotifyCallback SuspendResumeCallback = OnSuspendResume;
    private static readonly DeviceNotifyCallback SettingCallback = OnSettingChange;

    [DllImport("powrprof.dll", SetLastError = true)]
    private static extern uint PowerRegisterSuspendResumeNotification(
        uint flags,
        IntPtr recipient,
        out IntPtr registrationHandle
    );

    [DllImport("powrprof.dll", SetLastError = true)]
    private static extern uint PowerSettingRegisterNotification(
        ref Guid settingGuid,
        uint flags,
        IntPtr recipient,
        out IntPtr registrationHandle
    );

    [DllImport("powrprof.dll", SetLastError = true)]
    private static extern uint PowerSettingUnregisterNotification(IntPtr registrationHandle);

    [DllImport("powrprof.dll", SetLastError = true)]
    private static extern uint PowerUnregisterSuspendResumeNotification(IntPtr registrationHandle);

    /// <summary>注册回调；重复调用只生效一次。失败时返回 false，由调用方决定是否降级。</summary>
    public static bool Initialize()
    {
        lock (Gate)
        {
            if (_initialized)
                return Handles.Count > 0;
            _initialized = true;

            var subscribe = new DeviceNotifySubscribeParameters
            {
                Callback = Marshal.GetFunctionPointerForDelegate(SuspendResumeCallback),
                Context = IntPtr.Zero,
            };
            var subscribePtr = Marshal.AllocHGlobal(Marshal.SizeOf<DeviceNotifySubscribeParameters>());
            Marshal.StructureToPtr(subscribe, subscribePtr, false);
            try
            {
                if (
                    PowerRegisterSuspendResumeNotification(
                        DEVICE_NOTIFY_CALLBACK,
                        subscribePtr,
                        out var suspendHandle
                    ) == 0
                )
                    Handles.Add(suspendHandle);
            }
            catch
            {
                // 老系统上没有这个导出，退回显示器监听
            }

            var display = new DeviceNotifySubscribeParameters
            {
                Callback = Marshal.GetFunctionPointerForDelegate(SettingCallback),
                Context = IntPtr.Zero,
            };
            var displayPtr = Marshal.AllocHGlobal(Marshal.SizeOf<DeviceNotifySubscribeParameters>());
            Marshal.StructureToPtr(display, displayPtr, false);
            try
            {
                var guid = ConsoleDisplayState;
                if (
                    PowerSettingRegisterNotification(
                        ref guid,
                        DEVICE_NOTIFY_CALLBACK,
                        displayPtr,
                        out var displayHandle
                    ) == 0
                )
                    Handles.Add(displayHandle);
            }
            catch
            {
                // 显示器通知注册失败只会少一层保护
            }

            // 回调注册后系统会持有 recipient 指针，这里不能释放。
            return Handles.Count > 0;
        }
    }

    public static void Shutdown()
    {
        lock (Gate)
        {
            foreach (var handle in Handles)
            {
                try
                {
                    PowerSettingUnregisterNotification(handle);
                    PowerUnregisterSuspendResumeNotification(handle);
                }
                catch
                {
                    // 注销失败不影响进程退出
                }
            }

            Handles.Clear();
            _initialized = false;
        }
    }

    private static uint OnSuspendResume(IntPtr context, uint type, IntPtr setting)
    {
        try
        {
            if (type == PBT_APMSUSPEND)
            {
                Suspended?.Invoke();
            }
            else if (
                type == PBT_APMRESUMEAUTOMATIC
                || type == PBT_APMRESUMESUSPEND
                || type == PBT_APMRESUMECRITICAL
            )
            {
                Resumed?.Invoke();
            }
        }
        catch
        {
            // 系统电源线程里绝不能抛
        }

        return 0;
    }

    private static uint OnSettingChange(IntPtr context, uint type, IntPtr setting)
    {
        try
        {
            if (type != PBT_POWERSETTINGCHANGE || setting == IntPtr.Zero)
                return 0;

            // POWERBROADCAST_SETTING：GUID(16) + DataLength(4) + Data
            var guid = Marshal.PtrToStructure<Guid>(setting);
            if (guid != ConsoleDisplayState)
                return 0;

            var length = Marshal.ReadInt32(setting, 16);
            if (length < 4)
                return 0;

            var state = Marshal.ReadInt32(setting, 20);
            // 0 = 关闭，1 = 打开，2 = 变暗（合盖后往往先变暗）
            DisplayStateChanged?.Invoke(state == 1);
        }
        catch
        {
            // 同上，回调里不抛异常
        }

        return 0;
    }
}
