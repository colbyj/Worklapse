using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Worklapse.Core.Diagnostics;
using Worklapse.Core.Tray;

namespace Worklapse.Capture.Windows;

/// <summary>
/// The Windows tray icon, through Shell_NotifyIcon (NOTIFYICON_VERSION_4), which also shows notifications (balloons,
/// which Windows 10 and 11 show as toasts in the notification centre). It has a thread of its own with a hidden window
/// and a message loop, so it works whether or not a UI toolkit runs in the process; the commands run on that thread.
/// The menu is a native popup menu. Its hidden window also hears that the session is ending, which a process with no other
/// window would otherwise not be told before Windows ends it.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed unsafe partial class Win32Tray : IAppTray
{
    private const string ClassName = "WorklapseTrayWindow";
    private const uint IconId = 1;

    // Messages: the icon's callback (NOTIFYICON_VERSION_4: the event in lParam's low word, the point in wParam), and
    // this class's own, posted to the tray thread.
    private const uint WmNull = 0x0000, WmApp = 0x8000;
    private const uint CallbackMessage = WmApp + 1, ApplyMessage = WmApp + 2, CloseMessage = WmApp + 3;
    private const int WmContextMenu = 0x007B, NinSelect = 0x0400, NinKeySelect = 0x0401, NinBalloonUserClick = 0x0405;
    private const uint WmQueryEndSession = 0x0011, WmEndSession = 0x0016;
    private const uint AsfwAny = unchecked((uint)-1);

    private const uint NimAdd = 0, NimModify = 1, NimDelete = 2, NimSetVersion = 4, NotifyIconVersion4 = 4;
    private const uint NifMessage = 0x01, NifIcon = 0x02, NifTip = 0x04, NifInfo = 0x10, NifShowTip = 0x80;
    private const uint NiifUser = 0x04, NiifLargeIcon = 0x20, NiifRespectQuietTime = 0x80;
    private const int SmCxIcon = 11, SmCxSmIcon = 49, SmMenuDropAlignment = 40;
    private const uint MfString = 0x0000, MfSeparator = 0x0800;
    private const uint TpmLeftAlign = 0x0000, TpmRightAlign = 0x0008, TpmBottomAlign = 0x0020, TpmRightButton = 0x0002,
        TpmNoNotify = 0x0080, TpmReturnCmd = 0x0100;
    private const int ErrorClassAlreadyExists = 1410;

    /// <summary>The window procedure's tray: there is one.</summary>
    private static Win32Tray? s_instance;

    private readonly TrayCommands _commands;
    private readonly Action? _sessionEnding;
    private readonly Thread _thread;
    private readonly Lock _gate = new();

    // Set from any thread under _gate; applied on the tray thread.
    private TrayBadge _badge = TrayBadge.None;
    private string _toolTip = "Worklapse";
    private string _pauseHeader = "Pause Recording";
    private readonly Queue<(string Title, string Text)> _notifications = new();

    // The tray thread's own.
    private uint _taskbarCreated;
    private IntPtr _window;
    private readonly Dictionary<TrayBadge, IntPtr> _icons = []; // made at _iconSize
    private int _iconSize;
    private IntPtr _balloonIcon;
    private (TrayBadge Badge, string ToolTip) _shown;
    private bool _added;

    /// <param name="sessionEnding">
    /// Runs on the tray thread when Windows is signing out or shutting down, and the session ends once it returns: it
    /// closes Worklapse down (without disposing the tray, whose thread it holds up).
    /// </param>
    public Win32Tray(TrayCommands commands, Action? sessionEnding = null)
    {
        _commands = commands;
        _sessionEnding = sessionEnding;
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _thread = new Thread(() => Run(ready)) { IsBackground = true, Name = "Tray" };
        _thread.SetApartmentState(ApartmentState.STA);
        _thread.Start();
        ready.Task.GetAwaiter().GetResult(); // the window's made, or why it couldn't be
    }

    public void Update(TrayBadge badge, string toolTip, string pauseHeader)
    {
        bool changed;
        lock (_gate)
        {
            changed = badge != _badge || toolTip != _toolTip;
            (_badge, _toolTip, _pauseHeader) = (badge, toolTip, pauseHeader); // the header is read when the menu opens
        }
        if (changed)
            PostMessage(_window, ApplyMessage, 0, 0);
    }

    public void Notify(string title, string text)
    {
        lock (_gate)
            _notifications.Enqueue((title, text));
        PostMessage(_window, ApplyMessage, 0, 0);
    }

    public string? TakeActivationToken() => null;

    public void Dispose()
    {
        if (Thread.CurrentThread == _thread)
        {
            Close();
            return;
        }
        if (PostMessage(_window, CloseMessage, 0, 0) && !_thread.Join(TimeSpan.FromSeconds(5)))
            Log.Error("The tray thread didn't end.");
    }

    /// <summary>The tray thread: makes the window, adds the icon, then runs the message loop until closed.</summary>
    private void Run(TaskCompletionSource ready)
    {
        try
        {
            CreateWindow();
        }
        catch (Exception ex)
        {
            ready.SetException(ex);
            return;
        }
        ready.SetResult();
        AddIcon();
        Msg message;
        while (GetMessage(&message, IntPtr.Zero, 0, 0) > 0)
        {
            TranslateMessage(&message);
            DispatchMessage(&message);
        }
    }

    private void CreateWindow()
    {
        _taskbarCreated = RegisterWindowMessage("TaskbarCreated");
        var instance = GetModuleHandle(IntPtr.Zero);
        fixed (char* name = ClassName)
        {
            var windowClass = new WndClassEx
            {
                Size = (uint)sizeof(WndClassEx),
                WndProc = (IntPtr)(delegate* unmanaged<IntPtr, uint, IntPtr, IntPtr, IntPtr>)&WindowProc,
                Instance = instance,
                ClassName = (IntPtr)name,
            };
            if (RegisterClassEx(&windowClass) == 0 && Marshal.GetLastPInvokeError() != ErrorClassAlreadyExists)
                throw new Win32Exception();
        }
        s_instance = this;
        // Hidden and top-level rather than message-only: only top-level windows hear TaskbarCreated.
        _window = CreateWindowEx(0, ClassName, "Worklapse", 0, 0, 0, 0, 0, IntPtr.Zero, IntPtr.Zero, instance, IntPtr.Zero);
        if (_window == IntPtr.Zero)
        {
            s_instance = null;
            throw new Win32Exception();
        }
    }

    /// <summary>On the tray thread: takes the icon away, then ends the message loop.</summary>
    private void Close()
    {
        EndMenu(); // a menu still open would go on running its own loop
        if (_added)
        {
            var data = NewData(0);
            Shell_NotifyIcon(NimDelete, &data);
            _added = false;
        }
        DestroyWindow(_window);
        s_instance = null;
        DestroyIcons();
        PostQuitMessage(0);
    }

    /// <summary>Adds the icon: at the start, and again when Explorer restarts (after a crash, or a change of DPI).</summary>
    private void AddIcon()
    {
        // The shell's small-icon size, as the icons are made for it.
        var size = GetSystemMetricsForDpi(SmCxSmIcon, GetDpiForSystem());
        if (size != _iconSize)
        {
            DestroyIcons();
            _iconSize = size;
        }
        lock (_gate)
            _shown = (_badge, _toolTip);
        var data = NewData(NifMessage | NifIcon | NifTip | NifShowTip);
        data.CallbackMessage = CallbackMessage;
        data.Icon = IconFor(_shown.Badge);
        Copy(_shown.ToolTip, data.Tip, 128);
        _added = Shell_NotifyIcon(NimAdd, &data);
        if (!_added)
        {
            // Explorer isn't up yet (Worklapse started with Windows): TaskbarCreated comes once it is.
            Log.Info("The tray icon couldn't be added yet.");
            return;
        }
        data.VersionOrTimeout = NotifyIconVersion4;
        Shell_NotifyIcon(NimSetVersion, &data);
    }

    /// <summary>On the tray thread: shows what <see cref="Update"/> and <see cref="Notify"/> left.</summary>
    private void Apply()
    {
        (TrayBadge Badge, string ToolTip) wanted;
        (string Title, string Text)[] notifications;
        lock (_gate)
        {
            wanted = (_badge, _toolTip);
            notifications = [.. _notifications];
            _notifications.Clear();
        }
        if (_added && wanted != _shown)
        {
            _shown = wanted;
            var data = NewData(NifIcon | NifTip | NifShowTip);
            data.Icon = IconFor(wanted.Badge);
            Copy(wanted.ToolTip, data.Tip, 128);
            Shell_NotifyIcon(NimModify, &data);
        }
        foreach (var (title, text) in notifications)
            ShowNotification(title, text);
    }

    private void ShowNotification(string title, string text)
    {
        if (!_added)
        {
            Log.Info($"No tray icon to show a notification with: {title}");
            return;
        }
        var data = NewData(NifInfo);
        Copy(title, data.InfoTitle, 64);
        Copy(text, data.Info, 256);
        data.InfoFlags = NiifUser | NiifLargeIcon | NiifRespectQuietTime;
        data.BalloonIcon = BalloonIcon();
        if (!Shell_NotifyIcon(NimModify, &data))
            Log.Error($"Windows didn't show a notification: {title}");
    }

    /// <summary>
    /// The menu, at a point in screen pixels. The window comes to the front first, or the menu wouldn't close when
    /// clicking elsewhere; the message after it lets the menu go away properly when it's closed (KB135788).
    /// </summary>
    private void ShowMenu(int x, int y)
    {
        string pauseHeader;
        lock (_gate)
            pauseHeader = _pauseHeader;
        var menu = CreatePopupMenu();
        if (menu == IntPtr.Zero)
            throw new Win32Exception();
        int chosen;
        try
        {
            foreach (var item in TrayMenu.Items(pauseHeader))
            {
                if (item.IsSeparator)
                    AppendMenu(menu, MfSeparator, 0, null);
                else
                    AppendMenu(menu, MfString, (nuint)item.Id, item.Label);
            }
            SetForegroundWindow(_window);
            // Above the point, as the task bar's own menus open; to its left where menus drop that way.
            var align = GetSystemMetrics(SmMenuDropAlignment) != 0 ? TpmRightAlign : TpmLeftAlign;
            chosen = TrackPopupMenuEx(menu, align | TpmBottomAlign | TpmRightButton | TpmNoNotify | TpmReturnCmd,
                x, y, _window, IntPtr.Zero);
            PostMessage(_window, WmNull, 0, 0);
        }
        finally
        {
            DestroyMenu(menu);
        }
        if (chosen != 0)
            Run(() => TrayMenu.Invoke(_commands, chosen));
    }

    private NotifyIconData NewData(uint flags) => new()
    {
        Size = (uint)sizeof(NotifyIconData),
        Window = _window,
        Id = IconId,
        Flags = flags,
    };

    private IntPtr IconFor(TrayBadge badge)
    {
        if (!_icons.TryGetValue(badge, out var icon))
            _icons[badge] = icon = CreateIcon(badge, _iconSize);
        return icon;
    }

    /// <summary>The app icon without a badge, at the large size notifications show.</summary>
    private IntPtr BalloonIcon()
    {
        if (_balloonIcon == IntPtr.Zero)
            _balloonIcon = CreateIcon(TrayBadge.None, GetSystemMetricsForDpi(SmCxIcon, GetDpiForSystem()));
        return _balloonIcon;
    }

    /// <summary>The badge's picture for a size (scaled by Windows if the .ico hasn't that size).</summary>
    private static IntPtr CreateIcon(TrayBadge badge, int size)
    {
        var picture = TrayIcons.ForSize(badge, size);
        fixed (byte* data = picture.Data.Span)
        {
            // Icon resources may hold a PNG (since Windows Vista).
            var icon = CreateIconFromResourceEx(data, (uint)picture.Data.Length, true, 0x00030000, size, size, 0);
            return icon != IntPtr.Zero ? icon : throw new Win32Exception();
        }
    }

    private void DestroyIcons()
    {
        foreach (var icon in _icons.Values)
            DestroyIcon(icon);
        _icons.Clear();
        if (_balloonIcon != IntPtr.Zero)
            DestroyIcon(_balloonIcon);
        _balloonIcon = IntPtr.Zero;
    }

    private static void Copy(string text, char* buffer, int capacity)
    {
        var length = Math.Min(text.Length, capacity - 1);
        text.AsSpan(0, length).CopyTo(new Span<char>(buffer, capacity));
        buffer[length] = '\0';
    }

    /// <summary>
    /// Runs a command on the tray thread; an exception from it is logged, as it can't unwind into Windows. The click that
    /// led to it lets this process bring a window to the front, until the next input; it passes that on to any process,
    /// since the window it opens may be in the window process, started or told by the command.
    /// </summary>
    private static void Run(Action command)
    {
        AllowSetForegroundWindow(AsfwAny);
        try
        {
            command();
        }
        catch (Exception ex)
        {
            Log.Error("A tray command failed.", ex);
        }
    }

    /// <param name="result">What the window procedure returns, when the message was handled.</param>
    private bool OnMessage(uint message, IntPtr wParam, IntPtr lParam, out IntPtr result)
    {
        result = IntPtr.Zero;
        if (message == _taskbarCreated)
        {
            AddIcon();
            return true;
        }
        switch (message)
        {
            case WmQueryEndSession:
                result = 1; // the session may end
                return true;
            case WmEndSession when wParam != 0 && _sessionEnding is { } ending:
                Run(ending);
                return true;
            case ApplyMessage:
                Apply();
                return true;
            case CloseMessage:
                Close();
                return true;
            case CallbackMessage:
                switch ((int)((long)lParam & 0xFFFF))
                {
                    case NinSelect or NinKeySelect or NinBalloonUserClick:
                        Run(_commands.Show);
                        break;
                    case WmContextMenu:
                        ShowMenu((short)((long)wParam & 0xFFFF), (short)(((long)wParam >> 16) & 0xFFFF));
                        break;
                }
                return true;
            default:
                return false;
        }
    }

    [UnmanagedCallersOnly]
    private static IntPtr WindowProc(IntPtr window, uint message, IntPtr wParam, IntPtr lParam)
    {
        try
        {
            if (s_instance is { } tray && tray._window == window && tray.OnMessage(message, wParam, lParam, out var result))
                return result;
        }
        catch (Exception ex)
        {
            // It can't unwind into Windows' code; the tray carries on.
            Log.Error("The tray icon failed to handle a message.", ex);
            return IntPtr.Zero;
        }
        return DefWindowProc(window, message, wParam, lParam);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WndClassEx
    {
        public uint Size;
        public uint Style;
        public IntPtr WndProc;
        public int ClassExtra;
        public int WindowExtra;
        public IntPtr Instance;
        public IntPtr Icon;
        public IntPtr Cursor;
        public IntPtr Background;
        public IntPtr MenuName;
        public IntPtr ClassName;
        public IntPtr SmallIcon;
    }

    /// <summary>MSG.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct Msg
    {
        public IntPtr Window;
        public uint Message;
        public IntPtr WParam;
        public IntPtr LParam;
        public uint Time;
        public int X;
        public int Y;
        public uint Private;
    }

    /// <summary>NOTIFYICONDATAW.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct NotifyIconData
    {
        public uint Size;
        public IntPtr Window;
        public uint Id;
        public uint Flags;
        public uint CallbackMessage;
        public IntPtr Icon;
        public fixed char Tip[128];
        public uint State;
        public uint StateMask;
        public fixed char Info[256];
        public uint VersionOrTimeout;
        public fixed char InfoTitle[64];
        public uint InfoFlags;
        public Guid Item;
        public IntPtr BalloonIcon;
    }

    [LibraryImport("user32.dll", EntryPoint = "RegisterClassExW", SetLastError = true)]
    private static partial ushort RegisterClassEx(WndClassEx* windowClass);

    [LibraryImport("user32.dll", EntryPoint = "CreateWindowExW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial IntPtr CreateWindowEx(uint exStyle, string className, string windowName, uint style,
        int x, int y, int width, int height, IntPtr parent, IntPtr menu, IntPtr instance, IntPtr param);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DestroyWindow(IntPtr window);

    [LibraryImport("user32.dll", EntryPoint = "DefWindowProcW")]
    private static partial IntPtr DefWindowProc(IntPtr window, uint message, IntPtr wParam, IntPtr lParam);

    [LibraryImport("user32.dll", EntryPoint = "RegisterWindowMessageW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial uint RegisterWindowMessage(string name);

    [LibraryImport("user32.dll", EntryPoint = "GetMessageW")]
    private static partial int GetMessage(Msg* message, IntPtr window, uint filterMin, uint filterMax);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool TranslateMessage(Msg* message);

    [LibraryImport("user32.dll", EntryPoint = "DispatchMessageW")]
    private static partial IntPtr DispatchMessage(Msg* message);

    [LibraryImport("user32.dll", EntryPoint = "PostMessageW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool PostMessage(IntPtr window, uint message, nint wParam, nint lParam);

    [LibraryImport("user32.dll")]
    private static partial void PostQuitMessage(int exitCode);

    [LibraryImport("kernel32.dll", EntryPoint = "GetModuleHandleW")]
    private static partial IntPtr GetModuleHandle(IntPtr moduleName);

    [LibraryImport("shell32.dll", EntryPoint = "Shell_NotifyIconW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool Shell_NotifyIcon(uint message, NotifyIconData* data);

    [LibraryImport("user32.dll", SetLastError = true)]
    private static partial IntPtr CreateIconFromResourceEx(byte* data, uint length, [MarshalAs(UnmanagedType.Bool)] bool isIcon,
        uint version, int width, int height, uint flags);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DestroyIcon(IntPtr icon);

    [LibraryImport("user32.dll", SetLastError = true)]
    private static partial IntPtr CreatePopupMenu();

    [LibraryImport("user32.dll", EntryPoint = "AppendMenuW", StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool AppendMenu(IntPtr menu, uint flags, nuint id, string? text);

    [LibraryImport("user32.dll")]
    private static partial int TrackPopupMenuEx(IntPtr menu, uint flags, int x, int y, IntPtr window, IntPtr parameters);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DestroyMenu(IntPtr menu);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool EndMenu();

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetForegroundWindow(IntPtr window);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool AllowSetForegroundWindow(uint processId);

    [LibraryImport("user32.dll")]
    private static partial int GetSystemMetrics(int index);

    [LibraryImport("user32.dll")]
    private static partial int GetSystemMetricsForDpi(int index, uint dpi);

    [LibraryImport("user32.dll")]
    private static partial uint GetDpiForSystem();
}
