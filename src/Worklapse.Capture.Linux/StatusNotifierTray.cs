using System.Collections.Concurrent;
using System.Runtime.Versioning;
using Tmds.DBus.Protocol;
using Worklapse.Core.Diagnostics;
using Worklapse.Core.Tray;

namespace Worklapse.Capture.Linux;

/// <summary>
/// The tray icon on Linux: a StatusNotifierItem (what KDE Plasma's tray shows, and GNOME's with the AppIndicator
/// extension) with a com.canonical.dbusmenu menu (<see cref="DBusMenu"/>), on a session-bus connection of its own, and
/// notifications through <see cref="DesktopNotifications"/>. Registered with org.kde.StatusNotifierWatcher, and again
/// whenever that name gets a new owner (the watcher restarted, or started after Worklapse). The panel's calls arrive on
/// the connection's threads, and the commands run there.
/// </summary>
[SupportedOSPlatform("linux")]
public sealed class StatusNotifierTray : IAppTray
{
    public const string ItemPath = "/StatusNotifierItem";
    public const string ItemInterface = "org.kde.StatusNotifierItem";
    public const string WatcherService = "org.kde.StatusNotifierWatcher";
    public const string WatcherPath = "/StatusNotifierWatcher";

    /// <summary>The pixmap sizes sent to the panel, which picks the one for its own size.</summary>
    private static readonly int[] PixmapSizes = [16, 22, 24, 32, 48, 64];

    private static readonly ConcurrentDictionary<TrayBadge, (int Size, byte[] Argb)[]> s_pixmaps = new();
    private static int s_instances;

    private readonly TrayCommands _commands;
    private readonly DesktopNotifications? _notifications;
    private readonly string _id;
    private readonly string _title;
    private readonly DBusMenu _menu;
    private readonly Lock _gate = new();
    private TrayBadge _badge = TrayBadge.None;
    private string _toolTip;
    private string? _activationToken;
    private DBusConnection? _connection; // once connected and serving
    private bool _disposed;

    /// <param name="notifications">Where notifications go (taken over); null where there's no notification service.</param>
    public StatusNotifierTray(TrayCommands commands, DesktopNotifications? notifications)
        : this(commands, notifications, DBusAddress.Session, id: "worklapse", title: "Worklapse")
    {
    }

    /// <param name="busAddress">The session bus; null if there is none (then there's no icon).</param>
    /// <param name="id">The item's Id property: what the panel's settings remember it by.</param>
    internal StatusNotifierTray(TrayCommands commands, DesktopNotifications? notifications, string? busAddress, string id, string title)
    {
        _commands = commands;
        _notifications = notifications;
        _id = id;
        _title = title;
        _toolTip = title;
        // The name StatusNotifierItem's spec asks for; the instance count keeps a second tray in one process apart.
        ServiceName = $"org.kde.StatusNotifierItem-{Environment.ProcessId}-{Interlocked.Increment(ref s_instances)}";
        _menu = new DBusMenu("Pause Recording", id => Run(() => TrayMenu.Invoke(_commands, id)));
        if (_notifications is not null)
            _notifications.Clicked += OnNotificationClicked;
        if (busAddress is null)
        {
            Log.Info("There is no D-Bus session bus, so no tray icon.");
            Started = Task.CompletedTask;
        }
        else
        {
            Started = Task.Run(() => StartAsync(busAddress));
        }
    }

    /// <summary>The well-known name the item is served under, as registered with the watcher.</summary>
    internal string ServiceName { get; }

    /// <summary>Completes once the item is served and registration has been tried (failures are logged, not thrown).</summary>
    internal Task Started { get; }

    public void Update(TrayBadge badge, string toolTip, string pauseHeader)
    {
        bool newIcon, newToolTip;
        DBusConnection? connection;
        lock (_gate)
        {
            newIcon = badge != _badge;
            newToolTip = toolTip != _toolTip;
            (_badge, _toolTip) = (badge, toolTip);
            connection = _connection;
        }
        var newLabel = _menu.SetPauseHeader(pauseHeader);
        if (connection is null)
            return; // read from the properties once served
        if (newIcon)
            connection.EmitSignal(ItemPath, ItemInterface, "NewIcon");
        if (newToolTip)
            connection.EmitSignal(ItemPath, ItemInterface, "NewToolTip");
        if (newLabel)
            _menu.AnnounceLabel(connection);
    }

    public void Notify(string title, string text)
    {
        if (_notifications is null)
            return;
        _notifications.ShowAsync(title, text).ContinueWith(
            task => Log.Error("Couldn't show a desktop notification.", task.Exception!.GetBaseException()),
            TaskContinuationOptions.OnlyOnFaulted);
    }

    public string? TakeActivationToken()
    {
        lock (_gate)
        {
            var token = _activationToken;
            _activationToken = null;
            return token;
        }
    }

    private void KeepActivationToken(string? token)
    {
        if (string.IsNullOrEmpty(token))
            return;
        lock (_gate)
            _activationToken = token;
    }

    public void Dispose()
    {
        DBusConnection? connection;
        lock (_gate)
        {
            _disposed = true;
            (connection, _connection) = (_connection, null);
        }
        // Closing the connection gives up the name, and the watcher drops the item.
        connection?.Dispose();
        if (_notifications is not null)
        {
            _notifications.Clicked -= OnNotificationClicked;
            _notifications.Dispose();
        }
    }

    private async Task StartAsync(string busAddress)
    {
        var connection = new DBusConnection(busAddress);
        try
        {
            await connection.ConnectAsync().ConfigureAwait(false);
            connection.AddMethodHandlers([new Item(this), _menu]);
            var reply = await connection.CallAsync("org.freedesktop.DBus", "/org/freedesktop/DBus", "org.freedesktop.DBus",
                "RequestName", "su",
                (ref MessageWriter w) =>
                {
                    w.WriteString(ServiceName);
                    w.WriteUInt32(4); // DBUS_NAME_FLAG_DO_NOT_QUEUE
                },
                static reply => reply.GetBodyReader().ReadUInt32()).ConfigureAwait(false);
            if (reply != 1) // DBUS_REQUEST_NAME_REPLY_PRIMARY_OWNER
                throw new InvalidOperationException($"The name {ServiceName} is taken.");

            // Subscribed before registering, so a watcher that starts in between isn't missed.
            var watcherRule = new MatchRule
            {
                Type = MessageType.Signal,
                Sender = "org.freedesktop.DBus",
                Path = "/org/freedesktop/DBus",
                Interface = "org.freedesktop.DBus",
                Member = "NameOwnerChanged",
                Arg0 = WatcherService,
            };
            await connection.AddMatchAsync(watcherRule,
                static (message, _) =>
                {
                    var reader = message.GetBodyReader();
                    reader.ReadString(); // the name
                    reader.ReadString(); // its old owner
                    return reader.ReadString();
                },
                (Notification<string> notification) =>
                {
                    if (notification.HasValue && notification.Value.Length > 0)
                        _ = RegisterAsync(connection, again: true);
                },
                synchronizationContext: null, ObserverFlags.None, state: null).ConfigureAwait(false);

            lock (_gate)
            {
                if (_disposed)
                {
                    connection.Dispose();
                    return;
                }
                _connection = connection;
            }
            await RegisterAsync(connection, again: false).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            connection.Dispose();
            lock (_gate)
            {
                if (_disposed)
                    return;
            }
            Log.Error("The tray icon couldn't be set up on the session bus.", ex);
        }
    }

    /// <param name="again">The watcher has a new owner: say so in the log.</param>
    private async Task RegisterAsync(DBusConnection connection, bool again)
    {
        try
        {
            await connection.CallAsync(WatcherService, WatcherPath, WatcherService, "RegisterStatusNotifierItem", "s",
                (ref MessageWriter w) => w.WriteString(ServiceName)).ConfigureAwait(false);
            if (again)
                Log.Info("The tray's StatusNotifierWatcher restarted; the tray icon was registered with it again.");
        }
        catch (DBusErrorReplyException ex) when (ex.ErrorName == "org.freedesktop.DBus.Error.ServiceUnknown")
        {
            Log.Info("No tray on the desktop yet (no StatusNotifierWatcher); the icon appears when one starts.");
        }
        catch (Exception ex) // called without being awaited when the watcher restarts: nothing may escape
        {
            lock (_gate)
            {
                if (_disposed)
                    return;
            }
            Log.Error("Couldn't register the tray icon with the StatusNotifierWatcher.", ex);
        }
    }

    private void OnNotificationClicked(object? sender, string? activationToken)
    {
        KeepActivationToken(activationToken);
        Run(_commands.Show);
    }

    /// <summary>Runs a command on the calling D-Bus thread; an exception from it is logged rather than lost there.</summary>
    private static void Run(Action command)
    {
        try
        {
            command();
        }
        catch (Exception ex)
        {
            Log.Error("A tray command failed.", ex);
        }
    }

    private static (int Size, byte[] Argb)[] Pixmaps(TrayBadge badge) => s_pixmaps.GetOrAdd(badge, static badge =>
        [.. PixmapSizes.Select(size => TrayIcons.ForSize(badge, size)).Select(p => (p.Size, TrayIcons.ToArgb(p)))]);

    /// <summary>a(iiay): width, height and ARGB bytes per picture.</summary>
    private static void WritePixmaps(ref MessageWriter w, (int Size, byte[] Argb)[] pixmaps)
    {
        var array = w.WriteArrayStart(DBusType.Struct);
        foreach (var (size, argb) in pixmaps)
        {
            w.WriteStructureStart();
            w.WriteInt32(size);
            w.WriteInt32(size);
            w.WriteArray(argb);
        }
        w.WriteArrayEnd(array);
    }

    /// <summary>The org.kde.StatusNotifierItem object.</summary>
    private sealed class Item(StatusNotifierTray tray) : ExportedObject(ItemPath, ItemInterface, IntrospectionXml)
    {
        private const string IntrospectionXml = """
            <interface name="org.kde.StatusNotifierItem">
              <method name="ContextMenu"><arg type="i" name="x" direction="in"/><arg type="i" name="y" direction="in"/></method>
              <method name="Activate"><arg type="i" name="x" direction="in"/><arg type="i" name="y" direction="in"/></method>
              <method name="SecondaryActivate"><arg type="i" name="x" direction="in"/><arg type="i" name="y" direction="in"/></method>
              <method name="Scroll"><arg type="i" name="delta" direction="in"/><arg type="s" name="orientation" direction="in"/></method>
              <method name="ProvideXdgActivationToken"><arg type="s" name="token" direction="in"/></method>
              <signal name="NewTitle"/>
              <signal name="NewIcon"/>
              <signal name="NewAttentionIcon"/>
              <signal name="NewOverlayIcon"/>
              <signal name="NewToolTip"/>
              <signal name="NewStatus"><arg type="s" name="status"/></signal>
              <property name="Category" type="s" access="read"/>
              <property name="Id" type="s" access="read"/>
              <property name="Title" type="s" access="read"/>
              <property name="Status" type="s" access="read"/>
              <property name="WindowId" type="i" access="read"/>
              <property name="IconThemePath" type="s" access="read"/>
              <property name="IconName" type="s" access="read"/>
              <property name="IconPixmap" type="a(iiay)" access="read"/>
              <property name="OverlayIconName" type="s" access="read"/>
              <property name="OverlayIconPixmap" type="a(iiay)" access="read"/>
              <property name="AttentionIconName" type="s" access="read"/>
              <property name="AttentionIconPixmap" type="a(iiay)" access="read"/>
              <property name="AttentionMovieName" type="s" access="read"/>
              <property name="ToolTip" type="(sa(iiay)ss)" access="read"/>
              <property name="ItemIsMenu" type="b" access="read"/>
              <property name="Menu" type="o" access="read"/>
            </interface>
            """;

        private static readonly string[] Properties =
        [
            "Category", "Id", "Title", "Status", "WindowId", "IconThemePath", "IconName", "IconPixmap", "OverlayIconName",
            "OverlayIconPixmap", "AttentionIconName", "AttentionIconPixmap", "AttentionMovieName", "ToolTip", "ItemIsMenu", "Menu",
        ];

        protected override IReadOnlyList<string> PropertyNames => Properties;

        protected override void WriteProperty(ref MessageWriter w, string name)
        {
            TrayBadge badge;
            string toolTip;
            lock (tray._gate)
                (badge, toolTip) = (tray._badge, tray._toolTip);
            switch (name)
            {
                case "Category":
                    w.WriteVariantString("ApplicationStatus");
                    break;
                case "Id":
                    w.WriteVariantString(tray._id);
                    break;
                case "Title":
                    w.WriteVariantString(tray._title);
                    break;
                case "Status":
                    w.WriteVariantString("Active");
                    break;
                case "WindowId":
                    w.WriteVariantInt32(0);
                    break;
                case "IconPixmap":
                    w.WriteSignature("a(iiay)");
                    WritePixmaps(ref w, Pixmaps(badge));
                    break;
                case "OverlayIconPixmap" or "AttentionIconPixmap":
                    w.WriteSignature("a(iiay)");
                    WritePixmaps(ref w, []);
                    break;
                case "ToolTip":
                    // Icon name, icon, title, text: the panel shows the title.
                    w.WriteSignature("(sa(iiay)ss)");
                    w.WriteStructureStart();
                    w.WriteString("");
                    WritePixmaps(ref w, []);
                    w.WriteString(toolTip);
                    w.WriteString("");
                    break;
                case "ItemIsMenu":
                    w.WriteVariantBool(false); // a click activates; the menu is on the other button
                    break;
                case "Menu":
                    w.WriteVariantObjectPath(DBusMenu.ObjectPath);
                    break;
                default: // the names of icons and movies: none, the pixmaps are the icon
                    w.WriteVariantString("");
                    break;
            }
        }

        protected override bool HandleCall(MethodContext context)
        {
            var request = context.Request;
            if (request.InterfaceAsString != ItemInterface)
                return false;
            switch (request.MemberAsString)
            {
                case "Activate":
                    Reply(context);
                    Run(tray._commands.Show);
                    return true;
                // Plasma sends it before Activate (Wayland's focus rules): the window Show opens may take the focus with it.
                case "ProvideXdgActivationToken":
                    tray.KeepActivationToken(request.GetBodyReader().ReadString());
                    Reply(context);
                    return true;
                // The menu is the dbusmenu; a middle click and scrolling do nothing.
                case "ContextMenu" or "SecondaryActivate" or "Scroll":
                    Reply(context);
                    return true;
                default:
                    return false;
            }
        }
    }
}
