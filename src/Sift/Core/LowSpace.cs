using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using Microsoft.Win32;

namespace Sift.Core;

public readonly record struct LowDrive(string Root, long Free, long Total)
{
    public string Name => Root.TrimEnd('\\');
}

/// <summary>
/// The optional low-space warning: a small helper (<c>Sift.exe --tray</c>) that sits in the notification area, checks
/// free space every few minutes and warns when a drive drops below the limit set in Settings. It is off until turned
/// on, and starts with Windows only while it is on.
/// </summary>
public static class LowSpace
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string RunValue = "Sift low-space warning";
    private static readonly string Session = Process.GetCurrentProcess().SessionId.ToString();
    internal static readonly string MutexName = $@"Local\larosa023.sift.tray.{Session}";
    internal static readonly string QuitEventName = $@"Local\larosa023.sift.tray.quit.{Session}";

    /// <summary>Fixed drives (bigger than 8 GB, so not small system partitions) with less free space than the limit.</summary>
    public static List<LowDrive> LowDrives(long limitBytes)
    {
        var list = new List<LowDrive>();
        foreach (var d in DriveInfo.GetDrives())
        {
            try
            {
                if (d.DriveType != DriveType.Fixed || !d.IsReady) continue;
                if (d.TotalSize < 8L << 30) continue;
                if (d.AvailableFreeSpace < limitBytes) list.Add(new LowDrive(d.RootDirectory.FullName, d.AvailableFreeSpace, d.TotalSize));
            }
            catch { /* drive went away */ }
        }
        return list.OrderBy(x => x.Free).ToList();
    }

    public static bool IsRunning()
    {
        if (!Mutex.TryOpenExisting(MutexName, out var m)) return false;
        m.Dispose();
        return true;
    }

    /// <summary>Starts the helper if it isn't running.</summary>
    public static void Start()
    {
        var exe = Environment.ProcessPath;
        if (exe is null || IsRunning()) return;
        try { Process.Start(new ProcessStartInfo(exe, "--tray") { UseShellExecute = false }); } catch { /* ignore */ }
    }

    /// <summary>Asks a running helper to close, and waits briefly for it.</summary>
    public static void Stop(int waitMs = 5000)
    {
        if (!EventWaitHandle.TryOpenExisting(QuitEventName, out var ev)) return;
        using (ev) ev.Set();
        var sw = Stopwatch.StartNew();
        while (IsRunning() && sw.ElapsedMilliseconds < waitMs) Thread.Sleep(100);
    }

    /// <summary>Brings Windows in line with the setting: starts with Windows and runs while on; neither while off.</summary>
    public static void Sync(AppSettings s)
    {
        if (s.LowSpaceWarning)
        {
            SetRunAtLogin(true);
            Start();
        }
        else
        {
            SetRunAtLogin(false);
            Stop(waitMs: 0);
        }
    }

    public static void SetRunAtLogin(bool on)
    {
        try
        {
            using var k = Registry.CurrentUser.CreateSubKey(RunKey, writable: true);
            if (on)
            {
                var exe = Environment.ProcessPath;
                if (exe is null) return;
                var cmd = $"\"{exe}\" --tray";
                if (!string.Equals(k.GetValue(RunValue) as string, cmd, StringComparison.OrdinalIgnoreCase)) k.SetValue(RunValue, cmd);
            }
            else if (k.GetValue(RunValue) is not null) k.DeleteValue(RunValue, throwOnMissingValue: false);
        }
        catch { /* policy may block it */ }
    }
}

/// <summary>The notification-area helper itself. Runs inside <c>Sift.exe --tray</c> with no main window.</summary>
public sealed class TrayHelper : IDisposable
{
    private const int WM_APP_TRAY = 0x8000 + 1;
    private const int WM_CONTEXTMENU = 0x007B;
    private const int NIN_SELECT = 0x0400, NIN_KEYSELECT = 0x0401, NIN_BALLOONUSERCLICK = 0x0405;
    private const int CmdOpen = 1, CmdCheck = 2, CmdOff = 3, CmdClose = 4;

    private readonly Mutex _mutex;
    private readonly EventWaitHandle _quit;
    private readonly RegisteredWaitHandle _quitWait;
    private readonly HwndSource _window;
    private readonly DispatcherTimer _timer;
    private readonly int _taskbarCreated;
    private IntPtr _icon;
    private bool _added;
    private LowDrive? _lastLow;
    private DateTime _lastOpen;
    private readonly Dictionary<string, (DateTime When, bool Recovered)> _warned = new(StringComparer.OrdinalIgnoreCase);

    private readonly bool _always;

    private TrayHelper(Mutex mutex, bool always)
    {
        _mutex = mutex;
        _always = always;
        _quit = new EventWaitHandle(false, EventResetMode.AutoReset, LowSpace.QuitEventName);
        _quitWait = ThreadPool.RegisterWaitForSingleObject(_quit, (_, _) => Exit(), null, Timeout.Infinite, executeOnlyOnce: true);

        // A hidden top-level window (not message-only, so it hears TaskbarCreated when Explorer restarts).
        _window = new HwndSource(new HwndSourceParameters("Sift low-space warning") { Width = 0, Height = 0, WindowStyle = 0 });
        _window.AddHook(WndProc);
        _taskbarCreated = RegisterWindowMessage("TaskbarCreated");

        int got = Environment.ProcessPath is { } exe ? ExtractIconEx(exe, 0, IntPtr.Zero, out _icon, 1) : 0;
        if (got == 0 || _icon == IntPtr.Zero) _icon = LoadIcon(IntPtr.Zero, (IntPtr)32512);
        AddIcon();

        _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(30) };
        _timer.Tick += (_, _) =>
        {
            _timer.Interval = TimeSpan.FromMinutes(10);
            Check(userAsked: false);
        };
        _timer.Start();
        Trim();
    }

    /// <summary>Starts the helper, or returns null when one is already running in this session.</summary>
    /// <param name="always">Keep running even while the setting is off (used by the build's tests).</param>
    public static TrayHelper? TryStart(bool always = false)
    {
        var m = new Mutex(false, LowSpace.MutexName);
        try
        {
            if (!m.WaitOne(0)) { m.Dispose(); return null; }
        }
        catch (AbandonedMutexException) { /* previous helper crashed: ours now */ }
        return new TrayHelper(m, always);
    }

    private void Check(bool userAsked)
    {
        if (_disposed) return;
        var s = AppSettings.Load();
        if (!s.LowSpaceWarning && !userAsked && !_always) { Exit(); return; } // turned off in Settings
        long limit = (long)Math.Max(1, s.LowSpaceLimitGB) << 30;
        var low = LowSpace.LowDrives(limit);
        _lastLow = low.Count > 0 ? low[0] : null;

        // Drives that have recovered may warn again when they next run low.
        foreach (var key in _warned.Keys.ToList())
        {
            var still = low.Any(d => string.Equals(d.Root, key, StringComparison.OrdinalIgnoreCase));
            if (!still && FreeOf(key) is long free && free > limit + limit / 10) _warned[key] = (_warned[key].When, true);
        }

        SetTip(low.Count == 0
            ? $"Sift: every drive has more than {s.LowSpaceLimitGB} GB free"
            : "Sift: low on space on " + string.Join(", ", low.Select(d => $"{d.Name} ({Format.Bytes(d.Free)} free)")));

        foreach (var d in low)
        {
            bool due = !_warned.TryGetValue(d.Root, out var w) || w.Recovered || DateTime.UtcNow - w.When > TimeSpan.FromHours(24);
            if (!due && !userAsked) continue;
            _warned[d.Root] = (DateTime.UtcNow, false);
            Balloon($"{d.Name} is low on space",
                    $"{Format.Bytes(d.Free)} free of {Format.Bytes(d.Total)}. Click to see what changed on {d.Name} in Sift.");
            _lastLow = d;
            break; // one at a time; the next check covers the rest
        }
        if (userAsked && low.Count == 0)
            Balloon("Drives look fine", $"Every drive has more than {s.LowSpaceLimitGB} GB free.", warning: false);
        Trim();
    }

    private static long? FreeOf(string root)
    {
        try { var d = new DriveInfo(root); return d.IsReady ? d.AvailableFreeSpace : null; } catch { return null; }
    }

    private void OpenSift()
    {
        var exe = Environment.ProcessPath;
        if (exe is null) return;
        var args = _lastLow is { } d ? $"--changes {d.Name}" : "";
        try { Process.Start(new ProcessStartInfo(exe, args) { UseShellExecute = false }); } catch { /* ignore */ }
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == _taskbarCreated && _taskbarCreated != 0)
        {
            _added = false;
            AddIcon();
        }
        else if (msg == WM_APP_TRAY)
        {
            int ev = (int)((long)lParam & 0xFFFF);
            switch (ev)
            {
                case NIN_BALLOONUSERCLICK:
                case NIN_SELECT:
                case NIN_KEYSELECT:
                    if (DateTime.UtcNow - _lastOpen > TimeSpan.FromSeconds(2)) OpenSift();
                    _lastOpen = DateTime.UtcNow;
                    handled = true;
                    break;
                case WM_CONTEXTMENU:
                    ShowMenu((short)((long)wParam & 0xFFFF), (short)(((long)wParam >> 16) & 0xFFFF));
                    handled = true;
                    break;
            }
        }
        return IntPtr.Zero;
    }

    private void ShowMenu(int x, int y)
    {
        var menu = CreatePopupMenu();
        try
        {
            AppendMenu(menu, 0, CmdOpen, "Open Sift");
            AppendMenu(menu, 0, CmdCheck, "Check drives now");
            AppendMenu(menu, 0x800 /*MF_SEPARATOR*/, 0, null);
            AppendMenu(menu, 0, CmdOff, "Turn off low-space warnings");
            AppendMenu(menu, 0, CmdClose, "Close until next sign-in");
            if (x == 0 && y == 0 && GetCursorPos(out var pt)) { x = pt.X; y = pt.Y; }
            SetForegroundWindow(_window.Handle);
            int cmd = TrackPopupMenuEx(menu, 0x0100 /*TPM_RETURNCMD*/ | 0x0002 /*TPM_RIGHTBUTTON*/, x, y, _window.Handle, IntPtr.Zero);
            PostMessage(_window.Handle, 0, IntPtr.Zero, IntPtr.Zero);
            switch (cmd)
            {
                case CmdOpen: OpenSift(); break;
                case CmdCheck: Check(userAsked: true); break;
                case CmdOff:
                    // If Sift's window is open it owns the settings, so tell it; otherwise change the file.
                    if (SingleInstance.Send(new SingleInstance.Request("lowspace-off"), 2000) is null)
                    {
                        var s = AppSettings.Load();
                        s.LowSpaceWarning = false;
                        s.Save();
                    }
                    LowSpace.SetRunAtLogin(false);
                    Exit();
                    break;
                case CmdClose: Exit(); break;
            }
        }
        finally { DestroyMenu(menu); }
    }

    /// <summary>Closes the helper. Deferred so it never tears the window down from inside its own message.</summary>
    private void Exit()
    {
        Application.Current?.Dispatcher.BeginInvoke(() =>
        {
            Dispose();
            Application.Current?.Shutdown(0);
        });
    }

    // ------------------------------------------------------------------ notification icon
    private NOTIFYICONDATAW Data(int flags) => new()
    {
        cbSize = Marshal.SizeOf<NOTIFYICONDATAW>(),
        hWnd = _window.Handle,
        uID = 1,
        uFlags = flags,
        uCallbackMessage = WM_APP_TRAY,
        hIcon = _icon,
        szTip = "Sift low-space warning",
        szInfo = "",
        szInfoTitle = "",
    };

    private void AddIcon()
    {
        if (_added) return;
        var d = Data(0x1 | 0x2 | 0x4 | 0x80); // MESSAGE | ICON | TIP | SHOWTIP
        if (!Shell_NotifyIcon(0 /*NIM_ADD*/, ref d)) return;
        d.uVersion = 4; // NOTIFYICON_VERSION_4
        Shell_NotifyIcon(4 /*NIM_SETVERSION*/, ref d);
        _added = true;
    }

    private void SetTip(string tip)
    {
        if (!_added) AddIcon();
        var d = Data(0x4 | 0x80);
        d.szTip = tip.Length > 127 ? tip[..127] : tip;
        Shell_NotifyIcon(1 /*NIM_MODIFY*/, ref d);
    }

    private void Balloon(string title, string text, bool warning = true)
    {
        if (!_added) AddIcon();
        var d = Data(0x10); // INFO
        d.szInfoTitle = title.Length > 63 ? title[..63] : title;
        d.szInfo = text.Length > 255 ? text[..255] : text;
        d.dwInfoFlags = (warning ? 0x2 /*NIIF_WARNING*/ : 0x1 /*NIIF_INFO*/) | 0x80 /*NIIF_RESPECT_QUIET_TIME*/;
        Shell_NotifyIcon(1, ref d);
    }

    /// <summary>The helper mostly sleeps, so give back the memory WPF used while starting.</summary>
    private static void Trim()
    {
        try { SetProcessWorkingSetSize(Process.GetCurrentProcess().Handle, -1, -1); } catch { }
    }

    private bool _disposed;
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _timer.Stop();
        if (_added)
        {
            var d = Data(0);
            Shell_NotifyIcon(2 /*NIM_DELETE*/, ref d);
            _added = false;
        }
        _quitWait.Unregister(null);
        _quit.Dispose();
        _window.RemoveHook(WndProc);
        _window.Dispose();
        try { _mutex.ReleaseMutex(); } catch { }
        _mutex.Dispose();
    }

    // ------------------------------------------------------------------ Win32
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NOTIFYICONDATAW
    {
        public int cbSize;
        public IntPtr hWnd;
        public int uID;
        public int uFlags;
        public int uCallbackMessage;
        public IntPtr hIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string szTip;
        public int dwState;
        public int dwStateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string szInfo;
        public int uVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string szInfoTitle;
        public int dwInfoFlags;
        public Guid guidItem;
        public IntPtr hBalloonIcon;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X, Y; }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern bool Shell_NotifyIcon(int message, ref NOTIFYICONDATAW data);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int ExtractIconEx(string file, int index, IntPtr large, out IntPtr small, int count);
    [DllImport("user32.dll")]
    private static extern IntPtr LoadIcon(IntPtr instance, IntPtr name);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int RegisterWindowMessage(string name);
    [DllImport("user32.dll")]
    private static extern IntPtr CreatePopupMenu();
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool AppendMenu(IntPtr menu, int flags, int id, string? text);
    [DllImport("user32.dll")]
    private static extern int TrackPopupMenuEx(IntPtr menu, int flags, int x, int y, IntPtr hwnd, IntPtr tpm);
    [DllImport("user32.dll")]
    private static extern bool DestroyMenu(IntPtr menu);
    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hwnd);
    [DllImport("user32.dll")]
    private static extern bool PostMessage(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out POINT pt);
    [DllImport("kernel32.dll")]
    private static extern bool SetProcessWorkingSetSize(IntPtr process, nint min, nint max);
}
