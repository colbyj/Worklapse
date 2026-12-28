using Worklapse.App.Updates;

namespace Worklapse.App.ViewModels;

/// <summary>A component Worklapse ships, as the About page lists it.</summary>
public sealed record ThirdPartyComponent(string Name, string License);

/// <summary>
/// Settings' About page: the version, whether an update is waiting, the license, and what Worklapse ships from others.
/// The full texts are in LICENSE.txt and THIRD-PARTY-NOTICES.txt beside the executable.
/// </summary>
public sealed class AboutViewModel(UpdatesViewModel updates)
{
    public UpdatesViewModel Updates { get; } = updates;

    public string VersionText => $"Version {AppUpdates.CurrentVersion}";

    public static string LicensePath => Path.Combine(AppContext.BaseDirectory, "LICENSE.txt");
    public static string NoticesPath => Path.Combine(AppContext.BaseDirectory, "THIRD-PARTY-NOTICES.txt");

    public bool HasLicense => File.Exists(LicensePath);
    public bool HasNotices => File.Exists(NoticesPath);

    /// <summary>
    /// The list at the top of THIRD-PARTY-NOTICES.txt, without the versions, for the OS this runs on; keep the two alike.
    /// </summary>
    public IReadOnlyList<ThirdPartyComponent> Components { get; } =
    [
        new("libaom", "BSD-2-Clause, AOM Patent License 1.0"),
        new("libjpeg-turbo", "IJG, BSD-3-Clause, zlib"),
        new("libwebp", "BSD-3-Clause, Google patent grant"),
        .. OperatingSystem.IsLinux() ? LinuxReading : [],
        new(".NET runtime", "MIT"),
        new("Avalonia", "MIT"),
        .. OperatingSystem.IsWindows() ? WindowsOnly : [],
        new("SkiaSharp and HarfBuzzSharp", "MIT"),
        new("SQLite", "Public domain"),
        new("SQLitePCLRaw", "Apache-2.0"),
        new("Microsoft.Data.Sqlite", "MIT"),
        new("Dapper and Dapper.AOT", "Apache-2.0"),
        new("CommunityToolkit.Mvvm", "MIT"),
        new("FluentIcons and Fluent UI System Icons", "MIT"),
        new("Windsock.Avalonia", "MIT"),
        new("Tmds.DBus.Protocol", "MIT"),
        new("MicroCom.Runtime", "MIT"),
        new("Velopack", "MIT"),
        .. OperatingSystem.IsLinux() ? LinuxOnly : [],
    ];

    private static readonly ThirdPartyComponent[] WindowsOnly = [new("ANGLE", "BSD-3-Clause")];

    /// <summary>What reads text off the screen on Linux (Windows has its own).</summary>
    private static readonly ThirdPartyComponent[] LinuxReading =
    [
        new("Tesseract", "Apache-2.0"),
        new("Leptonica", "BSD-2-Clause"),
        new("GCC runtime libraries", "GPL-3.0 with the GCC Runtime Library Exception"),
        new("tessdata_fast", "Apache-2.0"),
    ];

    /// <summary>The AppImage's runtime and what's linked into it.</summary>
    private static readonly ThirdPartyComponent[] LinuxOnly =
    [
        new("AppImage type2-runtime", "MIT"),
        new("musl libc", "MIT"),
        new("libfuse", "LGPL-2.1"),
        new("squashfuse", "BSD-2-Clause"),
        new("zstd", "BSD-3-Clause"),
        new("zlib", "zlib"),
    ];
}
