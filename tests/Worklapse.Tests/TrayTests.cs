using Worklapse.Core.Tray;

namespace Worklapse.Tests;

/// <summary>The tray icon's menu and pictures, the same on both platforms.</summary>
public class TrayTests
{
    [Fact]
    public void TheMenuIsShowPauseSettingsSeparatorQuit()
    {
        var items = TrayMenu.Items("Resume Recording");
        Assert.Equal(["Show Worklapse", "Resume Recording", "Settings…", null, "Quit Worklapse"], items.Select(i => i.Label));
        Assert.Equal([false, false, false, true, false], items.Select(i => i.IsSeparator));
        Assert.Equal(items.Count, items.Select(i => i.Id).Distinct().Count());
        Assert.DoesNotContain(0, items.Select(i => i.Id)); // the D-Bus menu's root, and "no choice" on Windows
    }

    [Fact]
    public void EachItemRunsItsCommand()
    {
        var ran = new List<string>();
        var commands = new TrayCommands(() => ran.Add("show"), () => ran.Add("pause"), () => ran.Add("settings"), () => ran.Add("quit"));
        foreach (var item in TrayMenu.Items("Pause Recording"))
            Assert.Equal(!item.IsSeparator, TrayMenu.Invoke(commands, item.Id));
        Assert.False(TrayMenu.Invoke(commands, 0));
        Assert.False(TrayMenu.Invoke(commands, 99));
        Assert.Equal(["show", "pause", "settings", "quit"], ran);
    }

    [Fact]
    public void EveryBadgeHasAPictureForEverySize()
    {
        foreach (var badge in Enum.GetValues<TrayBadge>())
        {
            var expected = badge == TrayBadge.None ? [.. TrayIcons.Sizes, .. TrayIcons.LargeSizes] : TrayIcons.Sizes;
            Assert.Equal(expected, TrayIcons.Pictures(badge).Select(p => p.Size));
            foreach (var size in expected)
            {
                var picture = TrayIcons.ForSize(badge, size);
                Assert.Equal(size, picture.Size);
                Assert.Equal(size * size * 4, TrayIcons.ToArgb(picture).Length);
            }
        }
        // A size in between gets the next larger picture; a larger one the largest.
        Assert.Equal(48, TrayIcons.ForSize(TrayBadge.Recording, 44).Size);
        Assert.Equal(64, TrayIcons.ForSize(TrayBadge.Recording, 200).Size);
    }

    [Theory]
    [InlineData(TrayBadge.Recording, 0xDA, 0x44, 0x53)]
    [InlineData(TrayBadge.Paused, 0xF0, 0xA3, 0x0A)]
    [InlineData(TrayBadge.Error, 0xC4, 0x2B, 0x1C)]
    public void TheBadgeIsADotCutOutOfTheIcon(TrayBadge badge, byte red, byte green, byte blue)
    {
        const int size = 64; // the dot: 32 pixels across, centred at (48, 48); the gap around it 5.76 pixels
        var argb = TrayIcons.ToArgb(TrayIcons.ForSize(badge, size));
        byte[] Pixel(int x, int y) => argb.AsSpan((y * size + x) * 4, 4).ToArray();

        // ARGB in network byte order: alpha first. Above the centre, clear of the error badge's diagonal cross.
        Assert.Equal(new byte[] { 255, red, green, blue }, Pixel(48, 38));
        // The gap cut around the dot is see-through.
        Assert.Equal(0, Pixel(29, 48)[0]);
        Assert.Equal(0, Pixel(48, 29)[0]);
        if (badge == TrayBadge.Error)
            Assert.Equal(new byte[] { 255, 255, 255, 255 }, Pixel(48, 48)); // the white cross's middle
    }

    [Fact]
    public void ThePlainIconHasNoDot()
    {
        var plain = TrayIcons.ToArgb(TrayIcons.ForSize(TrayBadge.None, 64));
        var recording = TrayIcons.ToArgb(TrayIcons.ForSize(TrayBadge.Recording, 64));
        Assert.NotEqual(recording.AsSpan((38 * 64 + 48) * 4, 4).ToArray(), plain.AsSpan((38 * 64 + 48) * 4, 4).ToArray());
        // Away from the corner the pictures are the same.
        Assert.Equal(recording.AsSpan(0, 64 * 4 * 16).ToArray(), plain.AsSpan(0, 64 * 4 * 16).ToArray());
    }
}
