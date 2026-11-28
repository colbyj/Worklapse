using System.Buffers.Binary;
using System.Collections.Concurrent;

namespace Worklapse.Core.Tray;

/// <summary>
/// The tray icon's pictures, one .ico per badge (Tray/Icons, embedded), drawn ahead of time by tools/TrayIconRenderer
/// so that nothing is drawn at run time. Each picture in them is a PNG, which Windows takes as it is and which
/// <see cref="Png"/> reads for Linux.
/// </summary>
public static class TrayIcons
{
    /// <summary>The sizes every badge has: Windows' small icon at 100 % to 400 %, and Linux panels' usual sizes.</summary>
    public static readonly IReadOnlyList<int> Sizes = [16, 20, 22, 24, 28, 32, 36, 40, 48, 56, 64];

    /// <summary>
    /// The sizes the plain icon (no badge) also has: Windows' large icon at 225 % to 400 %, for notifications.
    /// </summary>
    public static readonly IReadOnlyList<int> LargeSizes = [72, 80, 96, 112, 128];

    private static readonly ConcurrentDictionary<TrayBadge, IReadOnlyList<Picture>> s_pictures = new();

    /// <summary>One picture from a badge's .ico: its size and the bytes stored for it (a PNG).</summary>
    public readonly record struct Picture(int Size, ReadOnlyMemory<byte> Data);

    public static string FileName(TrayBadge badge) => badge switch
    {
        TrayBadge.Recording => "recording.ico",
        TrayBadge.Paused => "paused.ico",
        TrayBadge.Error => "error.ico",
        _ => "none.ico",
    };

    /// <summary>The badge's pictures, smallest first.</summary>
    public static IReadOnlyList<Picture> Pictures(TrayBadge badge) => s_pictures.GetOrAdd(badge, static badge =>
    {
        using var stream = typeof(TrayIcons).Assembly.GetManifestResourceStream($"Worklapse.Core.Tray.Icons.{FileName(badge)}")
            ?? throw new InvalidOperationException($"The tray icon {FileName(badge)} isn't in the assembly.");
        var ico = new byte[stream.Length];
        stream.ReadExactly(ico);
        return ReadIco(ico);
    });

    /// <summary>The picture of <paramref name="size"/>, or the nearest larger one (the largest if none is).</summary>
    public static Picture ForSize(TrayBadge badge, int size)
    {
        var pictures = Pictures(badge);
        foreach (var picture in pictures)
        {
            if (picture.Size >= size)
                return picture;
        }
        return pictures[^1];
    }

    /// <summary>The entries of an .ico file: ICONDIR (6 bytes), then a 16-byte entry per picture.</summary>
    public static IReadOnlyList<Picture> ReadIco(byte[] ico)
    {
        var data = ico.AsSpan();
        if (BinaryPrimitives.ReadUInt16LittleEndian(data[2..]) != 1)
            throw new InvalidDataException("Not an icon file.");
        int count = BinaryPrimitives.ReadUInt16LittleEndian(data[4..]);
        var pictures = new List<Picture>(count);
        for (var i = 0; i < count; i++)
        {
            var entry = data.Slice(6 + 16 * i, 16);
            var size = entry[0] == 0 ? 256 : entry[0];
            var length = BinaryPrimitives.ReadInt32LittleEndian(entry[8..]);
            var offset = BinaryPrimitives.ReadInt32LittleEndian(entry[12..]);
            pictures.Add(new Picture(size, ico.AsMemory(offset, length)));
        }
        pictures.Sort((a, b) => a.Size.CompareTo(b.Size));
        return pictures;
    }

    /// <summary>
    /// A picture's pixels as StatusNotifierItem wants them: ARGB, 4 bytes a pixel in network byte order (A, R, G, B),
    /// rows from the top, alpha not premultiplied.
    /// </summary>
    public static byte[] ToArgb(Picture picture)
    {
        var (width, height, rgba) = Png.ReadRgba(picture.Data.Span);
        if (width != picture.Size || height != picture.Size)
            throw new InvalidDataException($"The tray icon's {picture.Size}-pixel picture is {width}×{height}.");
        for (var i = 0; i < rgba.Length; i += 4)
            (rgba[i], rgba[i + 1], rgba[i + 2], rgba[i + 3]) = (rgba[i + 3], rgba[i], rgba[i + 1], rgba[i + 2]);
        return rgba;
    }
}
