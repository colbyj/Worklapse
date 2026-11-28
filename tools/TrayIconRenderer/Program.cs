using System.Buffers.Binary;
using Avalonia;
using Avalonia.Headless;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Worklapse.Core.Tray;

// Draws the tray icon's pictures, the app icon with each badge at each size, into one .ico per badge, which the app
// embeds (Worklapse.Core/Tray/TrayIcons). Run it after changing the app icon or the badges:
//
//   dotnet run --project tools/TrayIconRenderer
//
// It reads src/Worklapse.App/Assets/worklapse.ico and writes src/Worklapse.Core/Tray/Icons/*.ico, from the repository
// root (or the root given as its argument).

var root = args.Length > 0 ? args[0] : FindRoot();
AppBuilder.Configure<Application>()
    .UseSkia()
    .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false })
    .SetupWithoutStarting();

var appIcon = File.ReadAllBytes(Path.Combine(root, "src", "Worklapse.App", "Assets", "worklapse.ico"));
var output = Path.Combine(root, "src", "Worklapse.Core", "Tray", "Icons");
Directory.CreateDirectory(output);
foreach (var badge in Enum.GetValues<TrayBadge>())
{
    var sizes = badge == TrayBadge.None ? [.. TrayIcons.Sizes, .. TrayIcons.LargeSizes] : TrayIcons.Sizes;
    var pictures = sizes.Select(size => (size, Png(BadgeRenderer.Render(appIcon, badge, size)))).ToList();
    var path = Path.Combine(output, TrayIcons.FileName(badge));
    File.WriteAllBytes(path, Ico(pictures));
    Console.WriteLine($"{path}: {string.Join(", ", sizes)}");
}

static string FindRoot()
{
    for (var dir = new DirectoryInfo(Environment.CurrentDirectory); dir is not null; dir = dir.Parent)
    {
        if (File.Exists(Path.Combine(dir.FullName, "Worklapse.slnx")))
            return dir.FullName;
    }
    throw new InvalidOperationException("Run it from the repository, or give the repository's root.");
}

/// <summary>A picture as a PNG, as Windows has taken in icons since Vista: as the app made them at run time.</summary>
static byte[] Png(Bitmap bitmap)
{
    using var png = new MemoryStream();
    using (bitmap)
        bitmap.Save(png, PngBitmapEncoderOptions.Default);
    return png.ToArray();
}

/// <summary>ICONDIR, an ICONDIRENTRY per picture, then the pictures.</summary>
static byte[] Ico(IReadOnlyList<(int Size, byte[] Png)> pictures)
{
    var offset = 6 + 16 * pictures.Count;
    var ico = new byte[offset + pictures.Sum(p => p.Png.Length)];
    var span = ico.AsSpan();
    BinaryPrimitives.WriteUInt16LittleEndian(span[2..], 1); // an icon
    BinaryPrimitives.WriteUInt16LittleEndian(span[4..], (ushort)pictures.Count);
    for (var i = 0; i < pictures.Count; i++)
    {
        var (size, png) = pictures[i];
        var entry = span.Slice(6 + 16 * i, 16);
        entry[0] = entry[1] = (byte)(size >= 256 ? 0 : size);
        BinaryPrimitives.WriteUInt16LittleEndian(entry[4..], 1);
        BinaryPrimitives.WriteUInt16LittleEndian(entry[6..], 32);
        BinaryPrimitives.WriteInt32LittleEndian(entry[8..], png.Length);
        BinaryPrimitives.WriteInt32LittleEndian(entry[12..], offset);
        png.CopyTo(span[offset..]);
        offset += png.Length;
    }
    return ico;
}

/// <summary>
/// The app icon with a badge dot in its lower right corner, cut out of the icon so it reads on light and dark task bars
/// alike. Drawn from the .ico's own picture for the size (16 to 48 pixels), so small icons stay sharp. This is how the
/// app drew them at run time until 2026-11-28 (App/Tray/TrayIconImages), unchanged.
/// </summary>
internal static class BadgeRenderer
{
    // Fixed rather than the theme's: the task bar's colours needn't match the windows'.
    private static readonly IBrush RecordingDot = new SolidColorBrush(Color.Parse("#DA4453"));
    private static readonly IBrush PausedDot = new SolidColorBrush(Color.Parse("#F0A30A"));
    private static readonly IBrush ErrorDot = new SolidColorBrush(Color.Parse("#C42B1C"));

    /// <summary>The badge's diameter and the gap cut around it, as fractions of the icon's size.</summary>
    private const double DotSize = 0.5, CutOut = 0.09;

    public static Bitmap Render(byte[] appIcon, TrayBadge badge, int size)
    {
        using var icon = PictureForSize(appIcon, size);
        var bitmap = new RenderTargetBitmap(new PixelSize(size, size));
        using (var context = bitmap.CreateDrawingContext())
        {
            var whole = new Rect(0, 0, size, size);
            var dot = new Rect(size * (1 - DotSize), size * (1 - DotSize), size * DotSize, size * DotSize);
            var source = new Rect(icon.Size);
            if (DotBrush(badge) is not { } brush)
            {
                context.DrawImage(icon, source, whole);
            }
            else
            {
                var gap = size * CutOut;
                var outside = new CombinedGeometry(GeometryCombineMode.Exclude, new RectangleGeometry(whole),
                    new EllipseGeometry(dot.Inflate(gap)));
                using (context.PushGeometryClip(outside))
                    context.DrawImage(icon, source, whole);
                context.DrawEllipse(brush, null, dot);
                if (badge == TrayBadge.Error)
                {
                    // A cross, as on the "Not recording" message bar.
                    var pen = new Pen(Brushes.White, Math.Max(1, size / 16.0), lineCap: PenLineCap.Round);
                    var arm = dot.Width * 0.2;
                    var centre = dot.Center;
                    context.DrawLine(pen, centre + new Point(-arm, -arm), centre + new Point(arm, arm));
                    context.DrawLine(pen, centre + new Point(arm, -arm), centre + new Point(-arm, arm));
                }
            }
        }
        return bitmap;
    }

    private static IBrush? DotBrush(TrayBadge badge) => badge switch
    {
        TrayBadge.Recording => RecordingDot,
        TrayBadge.Paused => PausedDot,
        TrayBadge.Error => ErrorDot,
        _ => null,
    };

    /// <summary>
    /// The .ico's picture closest to <paramref name="size"/> from above. An entry stored as a bitmap rather than a PNG
    /// can't be decoded alone; then the whole .ico is (its largest picture, scaled when drawn).
    /// </summary>
    private static Bitmap PictureForSize(byte[] ico, int size)
    {
        // ICONDIR (6 bytes), then a 16-byte entry per picture: width, height (0 = 256), …, byte count, offset.
        int count = BitConverter.ToUInt16(ico, 4), best = -1, bestSize = 0;
        for (var i = 0; i < count; i++)
        {
            var width = ico[6 + 16 * i] == 0 ? 256 : ico[6 + 16 * i];
            var better = best < 0 || (width >= size ? bestSize < size || width < bestSize : width > bestSize);
            if (better)
                (best, bestSize) = (i, width);
        }
        var length = BitConverter.ToInt32(ico, 6 + 16 * best + 8);
        var offset = BitConverter.ToInt32(ico, 6 + 16 * best + 12);
        ReadOnlySpan<byte> pngSignature = [0x89, (byte)'P', (byte)'N', (byte)'G'];
        return ico.AsSpan(offset, length).StartsWith(pngSignature)
            ? new Bitmap(new MemoryStream(ico, offset, length, writable: false))
            : new Bitmap(new MemoryStream(ico, writable: false));
    }
}
