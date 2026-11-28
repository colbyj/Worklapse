using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Worklapse.Core.Settings;

/// <summary>
/// Loads and saves <see cref="WorklapseSettings"/> as JSON in the per-user config folder. Settings live
/// apart from the data folder because the data folder itself is one of the settings.
/// </summary>
public sealed class SettingsStore
{
    private readonly string _path;
    private readonly Lock _gate = new();
    private WorklapseSettings _current;

    /// <exception cref="SettingsFileException">The settings file exists but can't be used.</exception>
    public SettingsStore(string? path = null)
    {
        _path = path ?? DefaultPath;
        _current = Load(_path);
    }

    public static string DefaultPath => Path.Combine(ConfigFolder, "settings.json");

    /// <summary>
    /// The per-user config folder. WORKLAPSE_CONFIG_DIR overrides it, so test runs can use their own
    /// settings (and through them their own data folder) without touching the real ones.
    /// </summary>
    public static string ConfigFolder =>
        Environment.GetEnvironmentVariable("WORKLAPSE_CONFIG_DIR") is { Length: > 0 } overridden
            ? overridden
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData, Environment.SpecialFolderOption.DoNotVerify), "Worklapse");

    public event EventHandler<WorklapseSettings>? Changed;

    public WorklapseSettings Current
    {
        get { lock (_gate) return _current; }
    }

    public void Save(WorklapseSettings settings)
    {
        settings = settings.Normalized();
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        var temp = _path + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(settings, SettingsJson.Default.WorklapseSettings));
        File.Move(temp, _path, overwrite: true);
        lock (_gate) _current = settings;
        Changed?.Invoke(this, settings);
    }

    /// <summary>
    /// Renames an unusable settings file out of the way (keeping it for reference), so the next
    /// <see cref="SettingsStore"/> starts from defaults. Returns the new name.
    /// </summary>
    public static string SetAside(string path)
    {
        var aside = $"{path}.broken-{DateTime.Now:yyyyMMdd-HHmmss}";
        File.Move(path, aside);
        return aside;
    }

    private static WorklapseSettings Load(string path)
    {
        if (!File.Exists(path))
            return new WorklapseSettings();

        // A corrupt or unreadable file is surfaced rather than silently replaced with defaults,
        // which would quietly change where data is written.
        try
        {
            var file = JsonNode.Parse(File.ReadAllText(path))
                ?? throw new InvalidDataException("The file contains null instead of settings.");
            if (file is not JsonObject fileSettings)
                throw new JsonException($"The file contains a JSON {file.GetValueKind()} instead of settings.");

            // The generated serializer sets every property as it makes the record (they're init-only), so a setting
            // missing from the file (one newer than the file, say) would get its type's default (false, 0) rather
            // than the record's (RecordAtStartup is true). So the file's settings are laid over the defaults first.
            var merged = JsonSerializer.SerializeToNode(new WorklapseSettings(), SettingsJson.Default.WorklapseSettings)!.AsObject();
            foreach (var (name, value) in fileSettings.ToList())
            {
                fileSettings.Remove(name);
                merged[name] = value;
            }
            var settings = merged.Deserialize(SettingsJson.Default.WorklapseSettings)!;
            return settings.Normalized();
        }
        catch (Exception ex) when (ex is JsonException or InvalidDataException or IOException or UnauthorizedAccessException)
        {
            throw new SettingsFileException(path, ex);
        }
    }
}

/// <summary>
/// How settings.json is read and written: indented, enums by name. Generated at build time, so it needs no reflection
/// and works compiled ahead of time.
/// </summary>
[JsonSourceGenerationOptions(WriteIndented = true, UseStringEnumConverter = true)]
[JsonSerializable(typeof(WorklapseSettings))]
internal sealed partial class SettingsJson : JsonSerializerContext;

/// <summary>The settings file exists but can't be used: not valid JSON, a wrong value, or unreadable.</summary>
public sealed class SettingsFileException(string path, Exception inner)
    : Exception($"The settings file '{path}' can't be read: {inner.Message}", inner)
{
    public string Path { get; } = path;
}
