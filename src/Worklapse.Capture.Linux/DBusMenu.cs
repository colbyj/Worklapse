using Tmds.DBus.Protocol;
using Worklapse.Core.Tray;

namespace Worklapse.Capture.Linux;

/// <summary>
/// The tray icon's menu as com.canonical.dbusmenu, which the panel reads and draws itself: a root item (id 0) whose
/// children are <see cref="TrayMenu"/>'s items. Only the pause item's label ever changes, announced with
/// ItemsPropertiesUpdated. A click arrives as an Event and runs its command on the connection's thread.
/// </summary>
internal sealed class DBusMenu : ExportedObject
{
    public const string ObjectPath = "/MenuBar";
    public const string MenuInterface = "com.canonical.dbusmenu";

    private const string IntrospectionXml = """
        <interface name="com.canonical.dbusmenu">
          <method name="GetLayout"><arg type="i" name="parentId" direction="in"/><arg type="i" name="recursionDepth" direction="in"/><arg type="as" name="propertyNames" direction="in"/><arg type="u" name="revision" direction="out"/><arg type="(ia{sv}av)" name="layout" direction="out"/></method>
          <method name="GetGroupProperties"><arg type="ai" name="ids" direction="in"/><arg type="as" name="propertyNames" direction="in"/><arg type="a(ia{sv})" name="properties" direction="out"/></method>
          <method name="GetProperty"><arg type="i" name="id" direction="in"/><arg type="s" name="name" direction="in"/><arg type="v" name="value" direction="out"/></method>
          <method name="Event"><arg type="i" name="id" direction="in"/><arg type="s" name="eventId" direction="in"/><arg type="v" name="data" direction="in"/><arg type="u" name="timestamp" direction="in"/></method>
          <method name="EventGroup"><arg type="a(isvu)" name="events" direction="in"/><arg type="ai" name="idErrors" direction="out"/></method>
          <method name="AboutToShow"><arg type="i" name="id" direction="in"/><arg type="b" name="needUpdate" direction="out"/></method>
          <method name="AboutToShowGroup"><arg type="ai" name="ids" direction="in"/><arg type="ai" name="updatesNeeded" direction="out"/><arg type="ai" name="idErrors" direction="out"/></method>
          <signal name="ItemsPropertiesUpdated"><arg type="a(ia{sv})" name="updatedProps"/><arg type="a(ias)" name="removedProps"/></signal>
          <signal name="LayoutUpdated"><arg type="u" name="revision"/><arg type="i" name="parent"/></signal>
          <signal name="ItemActivationRequested"><arg type="i" name="id"/><arg type="u" name="timestamp"/></signal>
          <property name="Version" type="u" access="read"/>
          <property name="TextDirection" type="s" access="read"/>
          <property name="Status" type="s" access="read"/>
          <property name="IconThemePath" type="as" access="read"/>
        </interface>
        """;

    private const int RootId = 0;

    private static readonly string[] Properties = ["Version", "TextDirection", "Status", "IconThemePath"];

    private readonly Action<int> _invoke;
    private readonly Lock _gate = new();
    private IReadOnlyList<TrayMenu.Item> _items;
    private uint _revision = 1;

    /// <param name="invoke">Runs the command of the item clicked, by its id.</param>
    public DBusMenu(string pauseHeader, Action<int> invoke) : base(ObjectPath, MenuInterface, IntrospectionXml)
    {
        _items = TrayMenu.Items(pauseHeader);
        _invoke = invoke;
    }

    protected override IReadOnlyList<string> PropertyNames => Properties;

    /// <summary>
    /// Changes the pause item's label; true if it changed (then <see cref="AnnounceLabel"/> tells the panel).
    /// </summary>
    public bool SetPauseHeader(string pauseHeader)
    {
        lock (_gate)
        {
            if (Find(_items, TrayMenu.TogglePauseId)?.Label == pauseHeader)
                return false;
            _items = TrayMenu.Items(pauseHeader);
            _revision++;
            return true;
        }
    }

    /// <summary>Tells the panel the pause item's label changed (ItemsPropertiesUpdated).</summary>
    public void AnnounceLabel(DBusConnection connection)
    {
        TrayMenu.Item item;
        lock (_gate)
            item = Find(_items, TrayMenu.TogglePauseId)!.Value;
        connection.EmitSignal(ObjectPath, MenuInterface, "ItemsPropertiesUpdated", "a(ia{sv})a(ias)", (ref MessageWriter w) =>
        {
            var updated = w.WriteArrayStart(DBusType.Struct);
            w.WriteStructureStart();
            w.WriteInt32(item.Id);
            WriteItemProperties(ref w, item, []);
            w.WriteArrayEnd(updated);
            var removed = w.WriteArrayStart(DBusType.Struct);
            w.WriteArrayEnd(removed);
        });
    }

    protected override void WriteProperty(ref MessageWriter writer, string name)
    {
        switch (name)
        {
            case "Version":
                writer.WriteVariantUInt32(3);
                break;
            case "TextDirection":
                writer.WriteVariantString("ltr");
                break;
            case "Status":
                writer.WriteVariantString("normal");
                break;
            case "IconThemePath":
                writer.WriteSignature("as");
                writer.WriteArray(Array.Empty<string>());
                break;
        }
    }

    protected override bool HandleCall(MethodContext context)
    {
        var request = context.Request;
        if (request.InterfaceAsString != MenuInterface)
            return false;
        var reader = request.GetBodyReader();
        switch (request.MemberAsString, request.SignatureAsString)
        {
            case ("GetLayout", "iias"):
            {
                var parentId = reader.ReadInt32();
                var depth = reader.ReadInt32();
                var names = reader.ReadArrayOfString();
                var (revision, items) = Snapshot();
                if (parentId != RootId && Find(items, parentId) is null)
                {
                    NoSuchItem(context, parentId);
                    break;
                }
                Reply(context, "u(ia{sv}av)", (ref MessageWriter w) =>
                {
                    w.WriteUInt32(revision);
                    WriteLayout(ref w, items, parentId, depth, names);
                });
                break;
            }
            case ("GetGroupProperties", "aias"):
            {
                var ids = reader.ReadArrayOfInt32();
                var names = reader.ReadArrayOfString();
                var (_, items) = Snapshot();
                Reply(context, "a(ia{sv})", (ref MessageWriter w) =>
                {
                    var array = w.WriteArrayStart(DBusType.Struct);
                    // No ids asks for every item.
                    foreach (var id in ids.Length > 0 ? ids : [RootId, .. items.Select(i => i.Id)])
                    {
                        var item = Find(items, id);
                        if (id != RootId && item is null)
                            continue;
                        w.WriteStructureStart();
                        w.WriteInt32(id);
                        WriteItemProperties(ref w, item, names);
                    }
                    w.WriteArrayEnd(array);
                });
                break;
            }
            case ("GetProperty", "is"):
            {
                var id = reader.ReadInt32();
                var name = reader.ReadString();
                var (_, items) = Snapshot();
                var item = Find(items, id);
                if (id != RootId && item is null)
                {
                    NoSuchItem(context, id);
                    break;
                }
                if (ItemProperty(item, name) is not { } value)
                {
                    context.ReplyError("org.freedesktop.DBus.Error.InvalidArgs", $"Item {id} has no property {name}.");
                    break;
                }
                Reply(context, "v", (ref MessageWriter w) => w.WriteVariantString(value));
                break;
            }
            case ("Event", "isvu"):
            {
                var id = reader.ReadInt32();
                var eventId = reader.ReadString();
                Reply(context);
                if (eventId == "clicked")
                    _invoke(id);
                break;
            }
            case ("EventGroup", "a(isvu)"):
            {
                var clicked = new List<int>();
                var events = reader.ReadArrayStart(DBusType.Struct);
                while (reader.HasNext(events))
                {
                    reader.AlignStruct();
                    var id = reader.ReadInt32();
                    var eventId = reader.ReadString();
                    reader.ReadVariantValue();
                    reader.ReadUInt32();
                    if (eventId == "clicked")
                        clicked.Add(id);
                }
                Reply(context, "ai", (ref MessageWriter w) => w.WriteArray(Array.Empty<int>()));
                clicked.ForEach(_invoke);
                break;
            }
            case ("AboutToShow", "i"):
                Reply(context, "b", (ref MessageWriter w) => w.WriteBool(false));
                break;
            case ("AboutToShowGroup", "ai"):
                Reply(context, "aiai", (ref MessageWriter w) =>
                {
                    w.WriteArray(Array.Empty<int>());
                    w.WriteArray(Array.Empty<int>());
                });
                break;
            default:
                return false;
        }
        return true;
    }

    private (uint Revision, IReadOnlyList<TrayMenu.Item> Items) Snapshot()
    {
        lock (_gate)
            return (_revision, _items);
    }

    /// <summary>The item with an id; null for the root (0) or an id that isn't an item.</summary>
    private static TrayMenu.Item? Find(IReadOnlyList<TrayMenu.Item> items, int id)
    {
        foreach (var item in items)
        {
            if (item.Id == id)
                return item;
        }
        return null;
    }

    private static void NoSuchItem(MethodContext context, int id) =>
        context.ReplyError("org.freedesktop.DBus.Error.InvalidArgs", $"There is no menu item {id}.");

    /// <summary>An item and, from the root and while <paramref name="depth"/> allows (-1: no limit), its children.</summary>
    private static void WriteLayout(ref MessageWriter w, IReadOnlyList<TrayMenu.Item> items, int id, int depth,
        string[] names)
    {
        w.WriteStructureStart();
        w.WriteInt32(id);
        WriteItemProperties(ref w, Find(items, id), names);
        var children = w.WriteArrayStart(DBusType.Variant);
        if (id == RootId && depth != 0)
        {
            foreach (var item in items)
            {
                w.WriteSignature("(ia{sv}av)");
                WriteLayout(ref w, items, item.Id, depth - 1, names);
            }
        }
        w.WriteArrayEnd(children);
    }

    /// <summary>An item's properties (the root's for null), only those in <paramref name="names"/> unless it's empty.</summary>
    private static void WriteItemProperties(ref MessageWriter w, TrayMenu.Item? item, string[] names)
    {
        var properties = w.WriteDictionaryStart();
        foreach (var name in (string[])["children-display", "type", "label"])
        {
            if ((names.Length == 0 || names.Contains(name)) && ItemProperty(item, name) is { } value)
            {
                w.WriteDictionaryEntryStart();
                w.WriteString(name);
                w.WriteVariantString(value);
            }
        }
        w.WriteDictionaryEnd(properties);
    }

    /// <summary>
    /// The properties an item has that aren't the defaults (all strings): the root shows its children as a submenu,
    /// a separator has a type, and the rest have labels. Enabled and visible are true by default.
    /// </summary>
    private static string? ItemProperty(TrayMenu.Item? item, string name) => (item, name) switch
    {
        (null, "children-display") => "submenu",
        ({ IsSeparator: true }, "type") => "separator",
        ({ IsSeparator: false } shown, "label") => shown.Label,
        _ => null,
    };
}
