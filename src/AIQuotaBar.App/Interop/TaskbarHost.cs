using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;

namespace AIQuotaBar.App.Interop;

/// <summary>
/// 把胶囊窗口吸附到任务栏托盘左侧。
/// <para>
/// 窗口是「任务栏拥有 + 顶级置顶」的 WS_POPUP，天然浮在任务栏之上，因此必须处理 z 序冲突：
/// 任务栏上任何右键菜单、托盘菜单、溢出面板、悬停预览同样是置顶窗口，一旦胶囊被反复抬到置顶队列首位，
/// 这些菜单就会被压在胶囊下面。这里的策略是「不抢」而不是「压过」：
/// </para>
/// <list type="bullet">
/// <item>只在位置/可见性真正变化时才调用 SetWindowPos，绝不每秒重复抬升 z 序；</item>
/// <item>监测到与胶囊重叠的置顶菜单时，把胶囊插到该菜单下方（让位），菜单关闭后自动回到置顶；</item>
/// <item>每秒实地校验 z 序：被外壳重排挤到任务栏之下时立即重新置顶，绝不会「消失」在任务栏背后。</item>
/// </list>
/// </summary>
public sealed class TaskbarHost
{
    // 必须浮在胶囊之上、且胶囊一旦盖住就会影响任务栏操作的弹出层窗口类名
    private static readonly HashSet<string> PopupClassNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "#32768",                             // 经典 Win32 菜单（TrackPopupMenu：钉钉、Explorer 跳转列表等）
        "Xaml_WindowedPopupClass",            // WinUI / XAML 弹出层
        "TopLevelWindowForOverflowXamlIsland",// Win11 任务栏溢出面板
        "NotifyIconOverflowWindow",           // Win10 任务栏溢出面板
    };

    // 允许盖住胶囊的窗口类名：任务栏按钮的悬停缩略图预览只是提示性浮层，
    // 不能因为它出现就让胶囊让位（预览窗口靠“属于任务栏”浮在任务栏之上，本身并非置顶窗口，
    // 一旦胶囊让到它下面就会沉到任务栏背后，表现为胶囊被隐藏）
    private static readonly HashSet<string> IgnoredPopupClassNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "TaskListThumbnailWnd",
    };

    /// <summary>菜单在 MENUSTART 之后才完成定位，稍后补一次探测以拿到真实矩形。</summary>
    private static readonly TimeSpan PopupProbeDelay = TimeSpan.FromMilliseconds(120);

    private readonly Window _window;
    private readonly DispatcherTimer _alignTimer;
    private readonly DispatcherTimer _popupProbeTimer;
    private readonly NativeMethods.WinEventDelegate _winEventCallback;
    private IntPtr _windowHandle;
    private IntPtr _taskbarHandle;
    private IntPtr _winEventHook;
    private (int Width, int Height, int Radius) _regionSize;
    private PixelRect? _appliedRect;
    private IntPtr _yieldedToPopup;

    public TaskbarHost(Window window)
    {
        _window = window;
        _alignTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _alignTimer.Tick += (_, _) => Reposition();

        _popupProbeTimer = new DispatcherTimer { Interval = PopupProbeDelay };
        _popupProbeTimer.Tick += (_, _) =>
        {
            _popupProbeTimer.Stop();
            Reposition();
        };

        _winEventCallback = OnWinEvent;
    }

    public void Attach()
    {
        _windowHandle = new WindowInteropHelper(_window).EnsureHandle();
        var style = NativeMethods.GetWindowLongPtr(_windowHandle, NativeMethods.GWL_EXSTYLE).ToInt64();
        NativeMethods.SetWindowLongPtr(_windowHandle, NativeMethods.GWL_EXSTYLE,
            new IntPtr(style | NativeMethods.WS_EX_TOOLWINDOW | NativeMethods.WS_EX_NOACTIVATE));

        // 挂钩 Win32 消息，针对非激活悬浮窗确保鼠标点击正常分发（返回 MA_NOACTIVATE）
        var source = HwndSource.FromHwnd(_windowHandle);
        source?.AddHook(WndProc);

        if (_winEventHook == IntPtr.Zero)
        {
            _winEventHook = NativeMethods.SetWinEventHook(
                NativeMethods.EVENT_SYSTEM_MENUSTART, NativeMethods.EVENT_SYSTEM_MENUEND,
                IntPtr.Zero, _winEventCallback, 0, 0, NativeMethods.WINEVENT_OUTOFCONTEXT);
        }

        Reposition();
        _alignTimer.Start();
    }

    public void Detach()
    {
        _alignTimer.Stop();
        _popupProbeTimer.Stop();
        if (_winEventHook != IntPtr.Zero)
        {
            NativeMethods.UnhookWinEvent(_winEventHook);
            _winEventHook = IntPtr.Zero;
        }
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        const int WM_MOUSEACTIVATE = 0x0021;
        const int MA_NOACTIVATE = 3;

        if (msg == WM_MOUSEACTIVATE)
        {
            handled = true;
            return (IntPtr)MA_NOACTIVATE;
        }

        return IntPtr.Zero;
    }

    private void OnWinEvent(IntPtr hook, int eventType, IntPtr window, int idObject, int idChild, uint threadId, uint time)
    {
        // 事件回调运行在本进程 UI 线程的消息循环上，可直接操作窗口与计时器
        if (eventType == NativeMethods.EVENT_SYSTEM_MENUSTART)
        {
            if (window == IntPtr.Zero || BelongsToThisProcess(window)) return;
            _popupProbeTimer.Stop();
            _popupProbeTimer.Start();
            return;
        }

        if (eventType == NativeMethods.EVENT_SYSTEM_MENUEND)
        {
            // 菜单关闭后立刻恢复置顶，避免最长 1 秒的空档
            _popupProbeTimer.Stop();
            Reposition();
        }
    }

    public void Reposition()
    {
        if (!NativeMethods.IsWindow(_windowHandle)) return;
        var taskbar = NativeMethods.FindWindow("Shell_TrayWnd", null);
        if (taskbar == IntPtr.Zero || !NativeMethods.GetWindowRect(taskbar, out var bar))
        {
            HideCapsule();
            _taskbarHandle = IntPtr.Zero;
            return;
        }

        if (_taskbarHandle != taskbar)
        {
            _taskbarHandle = taskbar;
            // 将 taskbar 设为 _windowHandle 的 Owner（GWLP_HWNDPARENT），而非 Child（WS_CHILD）
            // 优势：
            // 1. 窗口仍为顶级 WS_POPUP，不进入 Win11 XAML 隔离层，鼠标点击、悬浮、滚轮 100% 原生响应！
            // 2. Win+D 显示桌面时，属于 Taskbar 的 Owned 窗口绝不会被误最小化！
            NativeMethods.SetWindowLongPtr(_windowHandle, NativeMethods.GWLP_HWNDPARENT, taskbar);
            _appliedRect = null;
        }

        var dpi = NativeMethods.GetDpiForWindow(taskbar);
        var scale = dpi > 0 ? dpi / 96.0 : 1.0;
        PixelRect? tray = null;
        var trayHandle = NativeMethods.FindWindowEx(taskbar, IntPtr.Zero, "TrayNotifyWnd", null);
        if (NativeMethods.GetWindowRect(trayHandle, out var trayRect) && trayRect.Width > 0 && trayRect.Height > 0)
            tray = ToPixels(trayRect);

        var target = TaskbarLayout.Place(ToPixels(bar), tray, _window.Width, _window.Height, scale);
        var monitor = ReadMonitor(taskbar);
        if (monitor.rcMonitor.Width <= 0 || monitor.rcMonitor.Height <= 0) return;

        // 如果任务栏隐藏、自动收起或不可见，同步隐藏胶囊
        if (!NativeMethods.IsWindowVisible(taskbar) ||
            Math.Min(bar.Bottom, monitor.rcMonitor.Bottom) - Math.Max(bar.Top, monitor.rcMonitor.Top) <= 2 ||
            Math.Min(bar.Right, monitor.rcMonitor.Right) - Math.Max(bar.Left, monitor.rcMonitor.Left) <= 2)
        {
            HideCapsule();
            return;
        }

        // 检查前台窗口是否处于全屏状态（例如全屏观看视频、全屏游戏），若是则自动避让隐藏
        if (IsForegroundFullScreen(monitor.rcMonitor, taskbar))
        {
            HideCapsule();
            return;
        }

        ApplyRegion(target.Width, target.Height, (int)Math.Round(7 * scale));

        // 与胶囊重叠的菜单/浮层优先：胶囊让位，绝不把菜单压住
        var popup = FindOverlappingPopup(target);
        if (popup != IntPtr.Zero)
        {
            YieldToPopup(target, popup);
            return;
        }

        ShowOnTop(target);

        // 自愈校验：位置/可见性/EX_TOPMOST 三个缓存都可能「看起来正常」，
        // 但外壳（开启任务栏悬停预览、切换虚拟桌面、重启 explorer）重排 z 序时，
        // 胶囊会被挤到任务栏窗下面——此时窗口仍可见、仍带 TOOLWINDOW，
        // 只有实地比对 z 序才能发现，否则它会一直「消失」到下次位置变化。
        var aboveTaskbar = IsAboveInZOrder(_windowHandle, taskbar);
        var covered = aboveTaskbar && IsCoveredByOtherWindow(target, taskbar);
        Diag($"tick rect={target.Left},{target.Top} aboveTaskbar={aboveTaskbar} covered={covered}");
        if (!aboveTaskbar || covered)
            ShowOnTop(target, force: true);
    }

    /// <summary>
    /// 判断 <paramref name="window"/> 在 z 序上是否高于 <paramref name="reference"/>。
    /// 从 window 沿 GW_HWNDPREV 向上走：先遇到 reference 说明 reference 在上方；
    /// 一路走到链顶（null）都没遇到，说明 reference 在下面，即 window 更高。
    /// </summary>
    private static bool IsAboveInZOrder(IntPtr window, IntPtr reference)
    {
        var current = window;
        for (var guard = 0; guard < 4096; guard++)
        {
            current = NativeMethods.GetWindow(current, NativeMethods.GW_HWNDPREV);
            if (current == IntPtr.Zero) return true;
            if (current == reference) return false;
        }

        return true;
    }

    /// <summary>是否有别的窗口压在胶囊上方（桌面类窗口在 z 序最底，不会被误判）。</summary>
    private bool IsCoveredByOtherWindow(PixelRect capsule, IntPtr taskbar)
    {
        var blocker = IntPtr.Zero;

        NativeMethods.EnumWindows((hwnd, _) =>
        {
            if (hwnd == _windowHandle || hwnd == taskbar) return true;
            if (BelongsToThisProcess(hwnd)) return true;
            if (!NativeMethods.IsWindowVisible(hwnd)) return true;
            if (!NativeMethods.GetWindowRect(hwnd, out var raw)) return true;

            var rect = ToPixels(raw);
            if (rect.Right <= capsule.Left || rect.Left >= capsule.Right ||
                rect.Bottom <= capsule.Top || rect.Top >= capsule.Bottom) return true;

            // EnumWindows 自上而下枚举，第一个命中的就是压在最上面的窗口
            blocker = hwnd;
            return false;
        }, IntPtr.Zero);

        return blocker != IntPtr.Zero && !IsAboveInZOrder(_windowHandle, blocker);
    }

    /// <summary>菜单/浮层优先：置顶菜单插到它下面；非置顶浮层则改为把胶囊抬到它之上，绝不隐藏自己。</summary>
    private void YieldToPopup(PixelRect target, IntPtr popup)
    {
        Diag($"yield popup=0x{popup:X} cls={ReadClassName(popup)} topmost={IsTopMostWindow(popup)}");
        if (IsTopMostWindow(popup))
        {
            SitBelowPopup(target, popup);
            return;
        }

        // 非置顶的弹出层（典型是靠“属于任务栏”才浮在任务栏之上的面板）：
        // 把胶囊插到它下面会连胶囊一起沉到任务栏背后，表现为胶囊被隐藏。
        // 这里改为强制抬到最上层，保持自己可见。
        ShowOnTop(target, force: true);
    }

    /// <summary>把胶囊放到最上层（只在需要时调用，避免每秒抢一次 z 序）。</summary>
    private void ShowOnTop(PixelRect target, bool force = false)
    {
        if (!force &&
            _yieldedToPopup == IntPtr.Zero &&
            _appliedRect == target &&
            NativeMethods.IsWindowVisible(_windowHandle) &&
            IsTopMost())
        {
            // 位置、可见性、置顶状态都没变：直接返回。
            // 之前这里每秒都调 SetWindowPos(HWND_TOPMOST)，会把胶囊重新抬到置顶队列顶端，
            // 于是刚刚弹出的任务栏右键菜单（同样是置顶窗口）被压在胶囊下面。
            return;
        }

        NativeMethods.SetWindowPos(_windowHandle, NativeMethods.HWND_TOPMOST,
            target.Left, target.Top, target.Width, target.Height,
            NativeMethods.SWP_NOACTIVATE | NativeMethods.SWP_SHOWWINDOW);

        _appliedRect = target;
        _yieldedToPopup = IntPtr.Zero;
    }

    /// <summary>以菜单窗口为插入点，把胶囊插到它下方：菜单完整可见，胶囊也尽量保持可见。</summary>
    private void SitBelowPopup(PixelRect target, IntPtr popup)
    {
        if (_yieldedToPopup == popup &&
            _appliedRect == target &&
            NativeMethods.IsWindowVisible(_windowHandle))
        {
            return;
        }

        NativeMethods.SetWindowPos(_windowHandle, popup,
            target.Left, target.Top, target.Width, target.Height,
            NativeMethods.SWP_NOACTIVATE | NativeMethods.SWP_NOOWNERZORDER | NativeMethods.SWP_SHOWWINDOW);

        _appliedRect = target;
        _yieldedToPopup = popup;

        // 让位后如果胶囊已经掉到任务栏下面（说明这个「菜单」本身就在任务栏之下，让位没有意义），
        // 立刻抬回来，避免胶囊连带被任务栏挡住而消失
        if (_taskbarHandle != IntPtr.Zero && !IsAboveInZOrder(_windowHandle, _taskbarHandle))
            ShowOnTop(target, force: true);
    }

    private void HideCapsule()
    {
        Diag("hide");
        NativeMethods.ShowWindow(_windowHandle, 0);
        _appliedRect = null;
        _yieldedToPopup = IntPtr.Zero;
    }

    // 临时诊断：设置 AIQUOTABAR_DIAG=1 时把每次 z 序决策写入 %TEMP%\aiquota-diag.log
    private static readonly bool DiagEnabled = Environment.GetEnvironmentVariable("AIQUOTABAR_DIAG") == "1";

    private static void Diag(string message)
    {
        if (!DiagEnabled) return;
        try
        {
            System.IO.File.AppendAllText(
                System.IO.Path.Combine(System.IO.Path.GetTempPath(), "aiquota-diag.log"),
                $"{DateTime.Now:HH:mm:ss.fff} {message}{Environment.NewLine}");
        }
        catch
        {
            // 诊断失败不影响主体功能
        }
    }

    /// <summary>查找与胶囊区域相交、且必须显示在胶囊之上的菜单/浮层窗口。</summary>
    private IntPtr FindOverlappingPopup(PixelRect capsule)
    {
        var result = IntPtr.Zero;

        NativeMethods.EnumWindows((hwnd, _) =>
        {
            if (hwnd == _windowHandle || hwnd == _taskbarHandle) return true;
            if (!NativeMethods.IsWindowVisible(hwnd)) return true;
            if (!NativeMethods.GetWindowRect(hwnd, out var raw)) return true;

            var rect = ToPixels(raw);
            if (rect.Right <= capsule.Left || rect.Left >= capsule.Right ||
                rect.Bottom <= capsule.Top || rect.Top >= capsule.Bottom) return true;

            if (!IsPopupLayer(hwnd, rect)) return true;

            result = hwnd;
            return false;
        }, IntPtr.Zero);

        return result;
    }

    private static bool IsPopupLayer(IntPtr hwnd, PixelRect rect)
    {
        // 本进程自己的浮窗（悬停提示、详情面板、右键菜单）不参与让位判断
        if (BelongsToThisProcess(hwnd)) return false;

        var className = ReadClassName(hwnd);
        // 任务栏悬停预览等提示性浮层：可以被胶囊盖住，绝不让位
        if (IgnoredPopupClassNames.Contains(className)) return false;

        var monitor = new NativeMethods.MONITORINFO { cbSize = Marshal.SizeOf<NativeMethods.MONITORINFO>() };
        NativeMethods.GetMonitorInfo(NativeMethods.MonitorFromWindow(hwnd, 2), ref monitor);
        var work = monitor.rcWork;
        if (work.Width <= 0 || work.Height <= 0) return false;

        // 全屏级窗口（UWP 宿主、最大化窗口、游戏等）不是菜单，绝不能让位，
        // 否则胶囊会沉到这类窗口下面并连带被任务栏挡住
        if (rect.Width > work.Width * 2 / 3 || rect.Height > work.Height * 3 / 4) return false;

        var exStyle = NativeMethods.GetWindowLongPtr(hwnd, NativeMethods.GWL_EXSTYLE).ToInt64();
        var style = NativeMethods.GetWindowLongPtr(hwnd, NativeMethods.GWL_STYLE).ToInt64();

        // 已知的菜单/浮层窗口类：本身就是用户正在操作的弹出层，无条件让位
        if (PopupClassNames.Contains(className)) return true;

        // 兜底：自绘菜单（Electron / WebView / WinUI 自定义弹层）通常是不抢焦点的置顶工具窗弹出层
        if ((exStyle & NativeMethods.WS_EX_TOPMOST) == 0) return false;
        return (style & NativeMethods.WS_POPUP) != 0 && (exStyle & NativeMethods.WS_EX_TOOLWINDOW) != 0;
    }

    private bool IsTopMost() => IsTopMostWindow(_windowHandle);

    private static bool IsTopMostWindow(IntPtr hwnd)
    {
        var exStyle = NativeMethods.GetWindowLongPtr(hwnd, NativeMethods.GWL_EXSTYLE).ToInt64();
        return (exStyle & NativeMethods.WS_EX_TOPMOST) != 0;
    }

    private static bool BelongsToThisProcess(IntPtr hwnd)
    {
        NativeMethods.GetWindowThreadProcessId(hwnd, out var pid);
        return pid == (uint)Environment.ProcessId;
    }

    private static string ReadClassName(IntPtr hwnd)
    {
        var buffer = new System.Text.StringBuilder(256);
        NativeMethods.GetClassName(hwnd, buffer, buffer.Capacity);
        return buffer.ToString();
    }

    private bool IsForegroundFullScreen(NativeMethods.RECT monitorRect, IntPtr taskbar)
    {
        var fg = NativeMethods.GetForegroundWindow();
        if (fg == IntPtr.Zero || fg == _windowHandle || fg == taskbar) return false;

        var shellWindow = NativeMethods.GetShellWindow();
        if (fg == shellWindow) return false;

        var cls = ReadClassName(fg);
        if (cls == "Progman" || cls == "WorkerW" || cls == "Shell_TrayWnd") return false;

        if (NativeMethods.GetWindowRect(fg, out var fgRect))
        {
            if (fgRect.Left <= monitorRect.Left && fgRect.Top <= monitorRect.Top &&
                fgRect.Right >= monitorRect.Right && fgRect.Bottom >= monitorRect.Bottom)
            {
                return true;
            }
        }

        return false;
    }

    public void PositionFlyout(Window flyout)
    {
        if (!NativeMethods.GetWindowRect(_windowHandle, out var anchor)) return;
        var handle = new WindowInteropHelper(flyout).EnsureHandle();
        var dpi = NativeMethods.GetDpiForWindow(_taskbarHandle);
        var scale = dpi > 0 ? dpi / 96.0 : 1.0;
        var monitor = ReadMonitor(_windowHandle);
        if (monitor.rcWork.Width <= 0 || monitor.rcWork.Height <= 0) return;
        var rect = TaskbarLayout.PlacePopup(ToPixels(anchor), ToPixels(monitor.rcWork),
            (int)Math.Round(flyout.Width * scale), (int)Math.Round(flyout.Height * scale), (int)Math.Round(8 * scale));
        NativeMethods.SetWindowPos(handle, NativeMethods.HWND_TOPMOST, rect.Left, rect.Top, rect.Width, rect.Height,
            NativeMethods.SWP_NOACTIVATE);
    }

    private void ApplyRegion(int width, int height, int radius)
    {
        if (_regionSize == (width, height, radius)) return;
        var region = NativeMethods.CreateRoundRectRgn(0, 0, width + 1, height + 1, radius * 2, radius * 2);
        if (region == IntPtr.Zero) return;
        if (NativeMethods.SetWindowRgn(_windowHandle, region, true) == 0)
            NativeMethods.DeleteObject(region);
        else
            _regionSize = (width, height, radius);
    }

    private static NativeMethods.MONITORINFO ReadMonitor(IntPtr window)
    {
        var info = new NativeMethods.MONITORINFO { cbSize = Marshal.SizeOf<NativeMethods.MONITORINFO>() };
        NativeMethods.GetMonitorInfo(NativeMethods.MonitorFromWindow(window, 2), ref info);
        return info;
    }

    private static PixelRect ToPixels(NativeMethods.RECT rect) => new(rect.Left, rect.Top, rect.Right, rect.Bottom);
}
