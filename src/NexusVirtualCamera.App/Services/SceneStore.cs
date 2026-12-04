using System.IO;
using System.Text.Json;
using NexusVirtualCamera.App.Models;

namespace NexusVirtualCamera.App.Services;

public sealed class SceneStore
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true
    };

    private static string AppDataDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "NexusVirtualCamera");

    private readonly string _scenesFilePath = Path.Combine(AppDataDirectory, "scenes.json");
    private readonly string _settingsFilePath = Path.Combine(AppDataDirectory, "settings.json");

    public IReadOnlyList<CameraSceneModel> Load(int defaultWidth = 1920, int defaultHeight = 1080)
    {
        try
        {
            if (!File.Exists(_scenesFilePath))
                return [];

            var loaded = JsonSerializer.Deserialize<List<CameraSceneModel>>(File.ReadAllText(_scenesFilePath), JsonOptions) ?? [];
            foreach (var scene in loaded)
            {
                scene.Id = string.IsNullOrWhiteSpace(scene.Id) ? Guid.NewGuid().ToString("N") : scene.Id;
                scene.Sources ??= new List<SceneSourceModel>();

                // Migrate legacy single-source scene schema cleanly into Sources
                if (scene.Sources.Count == 0)
                {
                    if (string.Equals(scene.SourceType, "Video", StringComparison.OrdinalIgnoreCase) &&
                        !string.IsNullOrWhiteSpace(scene.VideoFilePath))
                    {
                        scene.Sources.Add(new SceneSourceModel
                        {
                            Kind = "Video",
                            Name = Path.GetFileName(scene.VideoFilePath),
                            VideoFilePath = scene.VideoFilePath,
                            X = 0,
                            Y = 0,
                            Width = defaultWidth,
                            Height = defaultHeight,
                            AudioVolume = scene.AudioVolume,
                            IsMuted = scene.IsMuted
                        });
                    }
                    else if (!string.IsNullOrWhiteSpace(scene.CameraId))
                    {
                        scene.Sources.Add(new SceneSourceModel
                        {
                            Kind = "Camera",
                            Name = string.IsNullOrWhiteSpace(scene.CameraDisplayName) ? "Camera" : scene.CameraDisplayName,
                            CameraId = scene.CameraId,
                            CameraDisplayName = scene.CameraDisplayName,
                            X = 0,
                            Y = 0,
                            Width = defaultWidth,
                            Height = defaultHeight,
                            AudioVolume = 1.0,
                            IsMuted = true
                        });
                    }
                }

                foreach (var src in scene.Sources)
                {
                    if (string.IsNullOrWhiteSpace(src.Id))
                        src.Id = Guid.NewGuid().ToString("N");
                    if (src.Width < 32) src.Width = defaultWidth;
                    if (src.Height < 32) src.Height = defaultHeight;
                }
            }
            return loaded;
        }
        catch
        {
            return [];
        }
    }

    public void Save(IEnumerable<CameraSceneModel> scenes)
    {
        Directory.CreateDirectory(AppDataDirectory);
        var json = JsonSerializer.Serialize(scenes, JsonOptions);
        File.WriteAllText(_scenesFilePath, json);
    }

    public AppSettingsModel LoadSettings()
    {
        try
        {
            if (!File.Exists(_settingsFilePath))
                return new AppSettingsModel();

            var loaded = JsonSerializer.Deserialize<AppSettingsModel>(File.ReadAllText(_settingsFilePath), JsonOptions)
                ?? new AppSettingsModel();
            var (w, h, valid) = SanitizeResolution(loaded.OutputWidth, loaded.OutputHeight);
            if (!valid)
            {
                loaded.OutputWidth = 1920;
                loaded.OutputHeight = 1080;
                loaded.OutputPreset = "1080p";
            }
            else
            {
                loaded.OutputWidth = w;
                loaded.OutputHeight = h;
            }
            if (loaded.OutputFps is not (15 or 24 or 30 or 60))
                loaded.OutputFps = 30;
            return loaded;
        }
        catch
        {
            return new AppSettingsModel();
        }
    }

    public void SaveSettings(AppSettingsModel settings)
    {
        Directory.CreateDirectory(AppDataDirectory);
        var json = JsonSerializer.Serialize(settings, JsonOptions);
        File.WriteAllText(_settingsFilePath, json);
    }

    public static (int Width, int Height, bool Valid) SanitizeResolution(int width, int height)
    {
        if (width < 160 || width > 3840 || height < 120 || height > 2160)
            return (1920, 1080, false);

        var evenW = width & ~1;
        var evenH = height & ~1;
        if (evenW < 160 || evenH < 120)
            return (1920, 1080, false);

        return (evenW, evenH, true);
    }
}
