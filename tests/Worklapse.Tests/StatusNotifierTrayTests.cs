using System.Diagnostics;
using System.Runtime.Versioning;
using System.Threading.Channels;
using Tmds.DBus.Protocol;
using Worklapse.Capture.Linux;
using Worklapse.Core.Tray;

namespace Worklapse.Tests;

/// <summary>
/// The Linux tray icon without a desktop: the StatusNotifierItem and its dbusmenu served on a bus of the test's own,
/// with a stand-in for the panel's StatusNotifierWatcher, read back as a panel reads them. Skipped elsewhere.
/// </summary>
[SupportedOSPlatform("linux")]
public class StatusNotifierTrayTests
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task TheItemIsRegisteredAndServesItsPropertiesAndMenu()
    {
        using var bus = PrivateBus.Start();
        await using var watcher = await FakeWatcher.StartAsync(bus);
        var commands = new CommandLog();
        using var tray = new StatusNotifierTray(commands.Commands, null, bus.Address, "worklapse-test", "Worklapse test");
        tray.Update(TrayBadge.Paused, "Worklapse — Paused", "Resume Recording");
        Assert.Equal(tray.ServiceName, await watcher.NextRegistrationAsync());
        Assert.StartsWith($"org.kde.StatusNotifierItem-{Environment.ProcessId}-", tray.ServiceName);

        using var client = await bus.ConnectAsync();
        var item = new Remote(client, tray.ServiceName);
        Assert.Equal("worklapse-test", (await item.GetAsync("Id")).GetString());
        Assert.Equal("Worklapse test", (await item.GetAsync("Title")).GetString());
        Assert.Equal("ApplicationStatus", (await item.GetAsync("Category")).GetString());
        Assert.Equal("Active", (await item.GetAsync("Status")).GetString());
        Assert.False((await item.GetAsync("ItemIsMenu")).GetBool());
        Assert.Equal("/MenuBar", (await item.GetAsync("Menu")).GetObjectPathAsString());
        var toolTip = await item.GetAsync("ToolTip");
        Assert.Equal("Worklapse — Paused", toolTip.GetItem(2).GetString());

        // The pictures for the paused badge, at the sizes panels use.
        var pixmaps = await item.GetAsync("IconPixmap");
        int[] sizes = [16, 22, 24, 32, 48, 64];
        Assert.Equal(sizes.Length, pixmaps.Count);
        for (var i = 0; i < sizes.Length; i++)
        {
            var pixmap = pixmaps.GetItem(i);
            Assert.Equal(sizes[i], pixmap.GetItem(0).GetInt32());
            Assert.Equal(sizes[i], pixmap.GetItem(1).GetInt32());
            Assert.Equal(TrayIcons.ToArgb(TrayIcons.ForSize(TrayBadge.Paused, sizes[i])), pixmap.GetItem(2).GetArray<byte>());
        }

        var all = await item.GetAllAsync(StatusNotifierTray.ItemInterface);
        Assert.Equal(16, all.Count);

        // The menu: the root, then its five items.
        var (_, root) = await item.GetLayoutAsync(0, -1, []);
        Assert.Equal(0, root.Id);
        Assert.Equal("submenu", root.Properties["children-display"].GetString());
        Assert.Equal(["Show Worklapse", "Resume Recording", "Settings…", null, "Quit Worklapse"],
            root.Children.Select(c => c.Properties.TryGetValue("label", out var label) ? label.GetString() : null));
        Assert.Equal("separator", root.Children[3].Properties["type"].GetString());
        Assert.Equal([1, 2, 3, 4, 5], root.Children.Select(c => c.Id));
        Assert.All(root.Children, c => Assert.Empty(c.Children));

        // Only the properties asked for; no children beyond the depth asked for.
        (_, root) = await item.GetLayoutAsync(0, 1, ["type"]);
        Assert.Empty(root.Properties);
        Assert.Equal([0, 0, 0, 1, 0], root.Children.Select(c => c.Properties.Count));
        (_, root) = await item.GetLayoutAsync(0, 0, []);
        Assert.Empty(root.Children);
        (_, var one) = await item.GetLayoutAsync(3, -1, []);
        Assert.Equal("Settings…", one.Properties["label"].GetString());
        await Assert.ThrowsAsync<DBusErrorReplyException>(() => item.GetLayoutAsync(42, -1, []));

        var group = await item.GetGroupPropertiesAsync([1, 4, 42], ["label"]);
        Assert.Equal([1, 4], group.Select(g => g.Id));
        Assert.Equal("Show Worklapse", group[0].Properties["label"].GetString());
        Assert.Empty(group[1].Properties);
        Assert.Equal(6, (await item.GetGroupPropertiesAsync([], [])).Count);

        Assert.Equal(3u, (await item.GetAsync("Version", DBusMenu.ObjectPath, DBusMenu.MenuInterface)).GetUInt32());
    }

    [Fact]
    public async Task ClicksRunTheCommands()
    {
        using var bus = PrivateBus.Start();
        await using var watcher = await FakeWatcher.StartAsync(bus);
        var commands = new CommandLog();
        using var tray = new StatusNotifierTray(commands.Commands, null, bus.Address, "worklapse-test", "Worklapse test");
        await watcher.NextRegistrationAsync();
        using var client = await bus.ConnectAsync();
        var item = new Remote(client, tray.ServiceName);

        await item.CallAsync(StatusNotifierTray.ItemPath, StatusNotifierTray.ItemInterface, "Activate", "ii", (ref MessageWriter w) =>
        {
            w.WriteInt32(10);
            w.WriteInt32(20);
        });
        Assert.Equal("show", await commands.NextAsync());

        foreach (var (id, command) in new[] { (2, "pause"), (3, "settings"), (5, "quit"), (1, "show") })
        {
            await item.CallAsync(DBusMenu.ObjectPath, DBusMenu.MenuInterface, "Event", "isvu", (ref MessageWriter w) =>
            {
                w.WriteInt32(id);
                w.WriteString("clicked");
                w.WriteVariantInt32(0);
                w.WriteUInt32(0);
            });
            Assert.Equal(command, await commands.NextAsync());
        }

        // Hovering, and the separator, run nothing; nor does a middle click.
        await item.CallAsync(DBusMenu.ObjectPath, DBusMenu.MenuInterface, "EventGroup", "a(isvu)", (ref MessageWriter w) =>
        {
            var events = w.WriteArrayStart(DBusType.Struct);
            foreach (var (id, eventId) in new[] { (1, "hovered"), (4, "clicked"), (3, "clicked") })
            {
                w.WriteStructureStart();
                w.WriteInt32(id);
                w.WriteString(eventId);
                w.WriteVariantInt32(0);
                w.WriteUInt32(0);
            }
            w.WriteArrayEnd(events);
        });
        await item.CallAsync(StatusNotifierTray.ItemPath, StatusNotifierTray.ItemInterface, "SecondaryActivate", "ii", (ref MessageWriter w) =>
        {
            w.WriteInt32(0);
            w.WriteInt32(0);
        });
        Assert.Equal("settings", await commands.NextAsync());
        Assert.False(commands.HasMore);
    }

    [Fact]
    public async Task ChangesAreAnnouncedToThePanel()
    {
        using var bus = PrivateBus.Start();
        await using var watcher = await FakeWatcher.StartAsync(bus);
        using var tray = new StatusNotifierTray(new CommandLog().Commands, null, bus.Address, "worklapse-test", "Worklapse test");
        tray.Update(TrayBadge.None, "Worklapse — Starting", "Pause Recording");
        await watcher.NextRegistrationAsync();
        using var client = await bus.ConnectAsync();
        var item = new Remote(client, tray.ServiceName);

        var signals = Channel.CreateUnbounded<string>();
        foreach (var name in new[] { "NewIcon", "NewToolTip" })
        {
            await client.WatchSignalAsync(tray.ServiceName, StatusNotifierTray.ItemPath, StatusNotifierTray.ItemInterface, name,
                (Notification n) =>
                {
                    if (n.Type == NotificationType.Value)
                        signals.Writer.TryWrite(name);
                }, synchronizationContext: null, ObserverFlags.None, state: null);
        }
        await client.WatchSignalAsync(tray.ServiceName, DBusMenu.ObjectPath, DBusMenu.MenuInterface, "ItemsPropertiesUpdated",
            static (message, _) =>
            {
                var reader = message.GetBodyReader();
                var updated = reader.ReadArrayStart(DBusType.Struct);
                var changes = new List<string>();
                while (reader.HasNext(updated))
                {
                    reader.AlignStruct();
                    var id = reader.ReadInt32();
                    changes.Add($"{id}: {reader.ReadDictionaryOfStringToVariantValue()["label"].GetString()}");
                }
                return string.Join(", ", changes);
            },
            (Notification<string> n) =>
            {
                if (n.HasValue)
                    signals.Writer.TryWrite(n.Value);
            }, synchronizationContext: null, ObserverFlags.None, state: null);

        var before = (await item.GetAsync("IconPixmap")).GetItem(5).GetItem(2).GetArray<byte>();
        tray.Update(TrayBadge.Recording, "Worklapse — Recording", "Pause Recording");
        Assert.Equal("NewIcon", await NextAsync(signals));
        Assert.Equal("NewToolTip", await NextAsync(signals));
        Assert.NotEqual(before, (await item.GetAsync("IconPixmap")).GetItem(5).GetItem(2).GetArray<byte>());
        Assert.Equal("Worklapse — Recording", (await item.GetAsync("ToolTip")).GetItem(2).GetString());

        var (revision, _) = await item.GetLayoutAsync(0, -1, []);
        tray.Update(TrayBadge.Paused, "Worklapse — Recording", "Resume Recording");
        Assert.Equal("NewIcon", await NextAsync(signals));
        Assert.Equal("2: Resume Recording", await NextAsync(signals));
        var (newRevision, root) = await item.GetLayoutAsync(0, -1, []);
        Assert.True(newRevision > revision);
        Assert.Equal("Resume Recording", root.Children[1].Properties["label"].GetString());

        // Nothing changed, nothing said.
        tray.Update(TrayBadge.Paused, "Worklapse — Recording", "Resume Recording");
        await item.GetLayoutAsync(0, 0, []); // a round trip, after which a signal would have arrived
        Assert.False(signals.Reader.TryRead(out var extra), extra);
    }

    [Fact]
    public async Task ItRegistersWithAWatcherThatStartsLaterAndAgainWhenOneRestarts()
    {
        using var bus = PrivateBus.Start();
        using var tray = new StatusNotifierTray(new CommandLog().Commands, null, bus.Address, "worklapse-test", "Worklapse test");
        await tray.Started.WaitAsync(TimeSpan.FromSeconds(10), Cancel); // no watcher: logged, and it waits for one

        var first = await FakeWatcher.StartAsync(bus);
        Assert.Equal(tray.ServiceName, await first.NextRegistrationAsync());
        await first.DisposeAsync(); // the panel's watcher going away…

        await using var second = await FakeWatcher.StartAsync(bus); // …and coming back
        Assert.Equal(tray.ServiceName, await second.NextRegistrationAsync());
    }

    [Fact]
    public async Task DisposingGivesUpTheName()
    {
        using var bus = PrivateBus.Start();
        await using var watcher = await FakeWatcher.StartAsync(bus);
        var tray = new StatusNotifierTray(new CommandLog().Commands, null, bus.Address, "worklapse-test", "Worklapse test");
        await watcher.NextRegistrationAsync();
        using var client = await bus.ConnectAsync();
        Assert.True(await HasOwnerAsync(client, tray.ServiceName));
        tray.Dispose();
        var deadline = Stopwatch.StartNew();
        while (await HasOwnerAsync(client, tray.ServiceName) && deadline.Elapsed < TimeSpan.FromSeconds(5))
            await Task.Delay(20, Cancel);
        Assert.False(await HasOwnerAsync(client, tray.ServiceName));
    }

    /// <summary>
    /// On the desktop's own session bus: the item is registered with the real watcher (Plasma's tray shows it for a
    /// moment), its menu reads back with busctl, and it goes away again. Explicit, since it touches the desktop:
    /// <c>Worklapse.Tests -method "*TheItemAppearsOnTheDesktopsSessionBus" -explicit only</c>. It uses a name and id of
    /// its own, never the running Worklapse's.
    /// </summary>
    [Fact(Explicit = true)]
    public async Task TheItemAppearsOnTheDesktopsSessionBus()
    {
        if (DBusAddress.Session is null)
            Assert.Skip("There is no session bus.");
        using var client = new DBusConnection(DBusAddress.Session);
        await client.ConnectAsync();
        var watcher = new Remote(client, StatusNotifierTray.WatcherService);
        async Task<string[]> RegisteredAsync() =>
            (await watcher.GetAsync("RegisteredStatusNotifierItems", StatusNotifierTray.WatcherPath, StatusNotifierTray.WatcherService))
                .GetArray<string>();

        var tray = new StatusNotifierTray(new CommandLog().Commands, null, DBusAddress.Session, "worklapse-tray-test", "Worklapse tray test");
        try
        {
            tray.Update(TrayBadge.Recording, "Worklapse tray test", "Pause Recording");
            await tray.Started.WaitAsync(TimeSpan.FromSeconds(10), Cancel);
            Assert.Contains(await RegisteredAsync(), name => name.StartsWith(tray.ServiceName, StringComparison.Ordinal));

            var layout = await RunAsync("busctl", "--user", "call", "--", tray.ServiceName, DBusMenu.ObjectPath, DBusMenu.MenuInterface,
                "GetLayout", "iias", "0", "-1", "0");
            TestContext.Current.SendDiagnosticMessage($"busctl GetLayout: {layout}");
            // busctl writes the ellipsis's UTF-8 bytes in octal.
            foreach (var label in new[] { "Show Worklapse", "Pause Recording", @"Settings\342\200\246", "Quit Worklapse" })
                Assert.Contains($"\"{label}\"", layout);
            Assert.Contains("\"separator\"", layout);
            var id = await RunAsync("busctl", "--user", "get-property", tray.ServiceName, StatusNotifierTray.ItemPath,
                StatusNotifierTray.ItemInterface, "Id");
            Assert.Equal("s \"worklapse-tray-test\"", id.Trim());
            // Long enough for the panel to read it (dbus-monitor shows its calls).
            await Task.Delay(TimeSpan.FromSeconds(2), Cancel);
        }
        finally
        {
            tray.Dispose();
        }
        var deadline = Stopwatch.StartNew();
        while ((await RegisteredAsync()).Any(name => name.StartsWith(tray.ServiceName, StringComparison.Ordinal))
               && deadline.Elapsed < TimeSpan.FromSeconds(5))
        {
            await Task.Delay(50, Cancel);
        }
        Assert.DoesNotContain(await RegisteredAsync(), name => name.StartsWith(tray.ServiceName, StringComparison.Ordinal));
    }

    private static async Task<string> RunAsync(string program, params string[] arguments)
    {
        using var process = Process.Start(new ProcessStartInfo(program, arguments) { RedirectStandardOutput = true })!;
        var output = await process.StandardOutput.ReadToEndAsync(Cancel);
        await process.WaitForExitAsync(Cancel);
        Assert.Equal(0, process.ExitCode);
        return output;
    }

    private static async Task<T> NextAsync<T>(Channel<T> channel)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Cancel);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        return await channel.Reader.ReadAsync(timeout.Token);
    }

    private static Task<bool> HasOwnerAsync(DBusConnection connection, string name) =>
        connection.CallAsync("org.freedesktop.DBus", "/org/freedesktop/DBus", "org.freedesktop.DBus", "NameHasOwner", "s",
            (ref MessageWriter w) => w.WriteString(name), static reply => reply.GetBodyReader().ReadBool());

    /// <summary>The commands the tray ran, in order (they run on D-Bus threads).</summary>
    private sealed class CommandLog
    {
        private readonly Channel<string> _ran = Channel.CreateUnbounded<string>();

        public CommandLog() => Commands = new TrayCommands(
            () => _ran.Writer.TryWrite("show"),
            () => _ran.Writer.TryWrite("pause"),
            () => _ran.Writer.TryWrite("settings"),
            () => _ran.Writer.TryWrite("quit"));

        public TrayCommands Commands { get; }

        public bool HasMore => _ran.Reader.TryPeek(out _);

        public Task<string> NextAsync() => StatusNotifierTrayTests.NextAsync(_ran);
    }

    /// <summary>Stands in for the panel's org.kde.StatusNotifierWatcher: notes each item registered with it.</summary>
    private sealed class FakeWatcher : IPathMethodHandler, IAsyncDisposable
    {
        private readonly Channel<string> _registered = Channel.CreateUnbounded<string>();
        private DBusConnection? _connection;

        public string Path => StatusNotifierTray.WatcherPath;

        public bool HandlesChildPaths => false;

        public static async Task<FakeWatcher> StartAsync(PrivateBus bus)
        {
            var watcher = new FakeWatcher();
            var connection = watcher._connection = await bus.ConnectAsync();
            connection.AddMethodHandler(watcher);
            var reply = await connection.CallAsync("org.freedesktop.DBus", "/org/freedesktop/DBus", "org.freedesktop.DBus",
                "RequestName", "su", (ref MessageWriter w) =>
                {
                    w.WriteString(StatusNotifierTray.WatcherService);
                    w.WriteUInt32(4);
                }, static reply => reply.GetBodyReader().ReadUInt32());
            Assert.Equal(1u, reply);
            return watcher;
        }

        public Task<string> NextRegistrationAsync() => NextAsync(_registered);

        public ValueTask HandleMethodAsync(MethodContext context)
        {
            if (context.Request.MemberAsString == "RegisterStatusNotifierItem")
            {
                _registered.Writer.TryWrite(context.Request.GetBodyReader().ReadString());
                using var writer = context.CreateReplyWriter("");
                context.Reply(writer.CreateMessage());
            }
            else
            {
                context.ReplyUnknownMethodError();
            }
            return default;
        }

        public ValueTask DisposeAsync()
        {
            _connection?.Dispose();
            return default;
        }
    }

    private sealed record MenuNode(int Id, Dictionary<string, VariantValue> Properties, List<MenuNode> Children);

    /// <summary>Calls to a service on the bus, as a panel makes them.</summary>
    private sealed class Remote(DBusConnection connection, string service)
    {
        public Task CallAsync(string path, string @interface, string member, string signature, WriteArguments write) =>
            connection.CallAsync(service, path, @interface, member, signature, write);

        public Task<VariantValue> GetAsync(string name, string path = StatusNotifierTray.ItemPath,
            string @interface = StatusNotifierTray.ItemInterface) =>
            connection.CallAsync(service, path, "org.freedesktop.DBus.Properties", "Get", "ss", (ref MessageWriter w) =>
            {
                w.WriteString(@interface);
                w.WriteString(name);
            }, static reply => reply.GetBodyReader().ReadVariantValue());

        public Task<Dictionary<string, VariantValue>> GetAllAsync(string @interface) =>
            connection.CallAsync(service, StatusNotifierTray.ItemPath, "org.freedesktop.DBus.Properties", "GetAll", "s",
                (ref MessageWriter w) => w.WriteString(@interface),
                static reply => reply.GetBodyReader().ReadDictionaryOfStringToVariantValue());

        public Task<(uint Revision, MenuNode Root)> GetLayoutAsync(int parent, int depth, string[] properties) =>
            connection.CallAsync(service, DBusMenu.ObjectPath, DBusMenu.MenuInterface, "GetLayout", "iias", (ref MessageWriter w) =>
            {
                w.WriteInt32(parent);
                w.WriteInt32(depth);
                w.WriteArray(properties);
            }, static reply =>
            {
                var reader = reply.GetBodyReader();
                var revision = reader.ReadUInt32();
                return (revision, ReadNode(ref reader));
            });

        public Task<List<(int Id, Dictionary<string, VariantValue> Properties)>> GetGroupPropertiesAsync(int[] ids, string[] properties) =>
            connection.CallAsync(service, DBusMenu.ObjectPath, DBusMenu.MenuInterface, "GetGroupProperties", "aias", (ref MessageWriter w) =>
            {
                w.WriteArray(ids);
                w.WriteArray(properties);
            }, static reply =>
            {
                var reader = reply.GetBodyReader();
                var items = new List<(int, Dictionary<string, VariantValue>)>();
                var end = reader.ReadArrayStart(DBusType.Struct);
                while (reader.HasNext(end))
                {
                    reader.AlignStruct();
                    items.Add((reader.ReadInt32(), reader.ReadDictionaryOfStringToVariantValue()));
                }
                return items;
            });

        private static MenuNode ReadNode(ref Reader reader)
        {
            reader.AlignStruct();
            var id = reader.ReadInt32();
            var properties = reader.ReadDictionaryOfStringToVariantValue();
            var children = new List<MenuNode>();
            var end = reader.ReadArrayStart(DBusType.Variant);
            while (reader.HasNext(end))
            {
                reader.ReadSignature("(ia{sv}av)");
                children.Add(ReadNode(ref reader));
            }
            return new MenuNode(id, properties, children);
        }
    }
}
