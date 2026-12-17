using System.Text.Json;

namespace DualAudio;

internal sealed class WindowPlacement
{
    public int X { get; set; }
    public int Y { get; set; }
    /// <summary>Size at 100 % scaling (96 DPI).</summary>
    public int Width { get; set; }
    public int Height { get; set; }
    public bool Maximized { get; set; }
}

internal sealed class OutputSetting
{
    public bool Enabled { get; set; }
    public int VolumePercent { get; set; } = 100;
    public int DelayMs { get; set; }
}

/// <summary>User settings, stored as JSON in %APPDATA%\DualAudio\settings.json.</summary>
internal sealed class AppSettings
{
    public static string Folder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "DualAudio");
    private static string FilePath => Path.Combine(Folder, "settings.json");

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    /// <summary>Endpoint id of the device whose sound is copied. Null = the Windows default output.</summary>
    public string? SourceDeviceId { get; set; }

    /// <summary>True when the source is a playback device (loopback), false for a recording device.</summary>
    public bool SourceIsLoopback { get; set; } = true;

    /// <summary>Base buffer in milliseconds (higher = fewer dropouts, more delay).</summary>
    public int BufferMs { get; set; } = 60;

    public Dictionary<string, OutputSetting> Outputs { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public bool AutoStartMirroring { get; set; }
    public bool CloseToTray { get; set; } = true;
    public bool ShowHandsFreeEndpoints { get; set; }
    public bool TrayHintShown { get; set; }

    /// <summary>Window look: auto, acrylic (frosted glass), mica (blurred wallpaper) or solid.</summary>
    public string GlassMode { get; set; } = "auto";

    /// <summary>Where the window was last time.</summary>
    public WindowPlacement? Window { get; set; }

    /// <summary>The page that was open last (devices, share, apps, settings).</summary>
    public string? LastPage { get; set; }

    /// <summary>Whether mirroring was running when the app last closed (used with AutoStartMirroring).</summary>
    public bool WasMirroring { get; set; }

    public OutputSetting GetOutput(string deviceId)
    {
        if (!Outputs.TryGetValue(deviceId, out var setting))
        {
            setting = new OutputSetting();
            Outputs[deviceId] = setting;
        }
        return setting;
    }

    public static AppSettings Load()
    {
        try
        {
            if (File.Exists(FilePath))
            {
                var loaded = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(FilePath), JsonOptions);
                if (loaded != null)
                {
                    loaded.Outputs = new Dictionary<string, OutputSetting>(loaded.Outputs ?? new(), StringComparer.OrdinalIgnoreCase);
                    loaded.BufferMs = Math.Clamp(loaded.BufferMs, 20, 500);
                    return loaded;
                }
            }
        }
        catch (Exception ex)
        {
            Log.Write("Loading settings failed", ex);
        }
        return new AppSettings();
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Folder);
            string tmp = FilePath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(this, JsonOptions));
            File.Move(tmp, FilePath, overwrite: true);
        }
        catch (Exception ex)
        {
            Log.Write("Saving settings failed", ex);
        }
    }
}
