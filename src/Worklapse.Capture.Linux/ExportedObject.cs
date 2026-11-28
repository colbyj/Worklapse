using System.Text;
using Tmds.DBus.Protocol;

namespace Worklapse.Capture.Linux;

/// <summary>
/// An object Worklapse serves on the bus at one path with one interface: answers introspection and reads of its
/// properties (they're read-only), and hands every other call to <see cref="HandleCall"/>. Calls arrive on the
/// connection's threads.
/// </summary>
internal abstract class ExportedObject(string path, string @interface, string introspectionXml) : IPathMethodHandler
{
    public const string PropertiesInterface = "org.freedesktop.DBus.Properties";

    private readonly ReadOnlyMemory<byte> _introspectionXml = Encoding.UTF8.GetBytes(introspectionXml);

    public string Path => path;

    public bool HandlesChildPaths => false;

    public string Interface => @interface;

    /// <summary>What <see cref="WriteProperty"/> writes, in the order GetAll lists them.</summary>
    protected abstract IReadOnlyList<string> PropertyNames { get; }

    /// <summary>Writes a property's value as a variant: its signature, then the value.</summary>
    protected abstract void WriteProperty(ref MessageWriter writer, string name);

    /// <summary>Answers a call to the object's own interface; false if it isn't one of its methods.</summary>
    protected abstract bool HandleCall(MethodContext context);

    public ValueTask HandleMethodAsync(MethodContext context)
    {
        if (context.IsDBusIntrospectRequest)
            context.ReplyIntrospectXml([_introspectionXml], ReadOnlySpan<string>.Empty);
        else if (context.Request.InterfaceAsString == PropertiesInterface)
            HandlePropertiesCall(context);
        else if (!HandleCall(context))
            context.ReplyUnknownMethodError();
        return default;
    }

    /// <summary>Replies to a method call with values written by <paramref name="write"/>, unless no reply is wanted.</summary>
    protected static void Reply(MethodContext context, string signature = "", WriteArguments? write = null)
    {
        if (context.NoReplyExpected)
            return;
        var writer = context.CreateReplyWriter(signature);
        try
        {
            write?.Invoke(ref writer);
            context.Reply(writer.CreateMessage());
        }
        finally
        {
            writer.Dispose();
        }
    }

    private void HandlePropertiesCall(MethodContext context)
    {
        var request = context.Request;
        var reader = request.GetBodyReader();
        switch (request.MemberAsString, request.SignatureAsString)
        {
            case ("Get", "ss"):
            {
                var owner = reader.ReadString();
                var name = reader.ReadString();
                if (owner != Interface || !PropertyNames.Contains(name))
                    context.ReplyError("org.freedesktop.DBus.Error.UnknownProperty", $"{owner} has no property {name} here.");
                else
                    Reply(context, "v", (ref MessageWriter w) => WriteProperty(ref w, name));
                break;
            }
            case ("GetAll", "s"):
            {
                var owner = reader.ReadString();
                Reply(context, "a{sv}", (ref MessageWriter w) =>
                {
                    var properties = w.WriteDictionaryStart();
                    if (owner == Interface)
                    {
                        foreach (var name in PropertyNames)
                        {
                            w.WriteDictionaryEntryStart();
                            w.WriteString(name);
                            WriteProperty(ref w, name);
                        }
                    }
                    w.WriteDictionaryEnd(properties);
                });
                break;
            }
            case ("Set", _):
                context.ReplyError("org.freedesktop.DBus.Error.PropertyReadOnly", "These properties are read-only.");
                break;
            default:
                context.ReplyUnknownMethodError();
                break;
        }
    }
}
