namespace NexusVirtualCamera.App.Models;

public sealed class SceneSourceModel
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Kind { get; set; } = "Camera"; // "Camera" | "Video"
    public string Name { get; set; } = "Source";
    public bool Visible { get; set; } = true;
    public bool Locked { get; set; }
    public double X { get; set; }
    public double Y { get; set; }
    public double Width { get; set; } = 1920;
    public double Height { get; set; } = 1080;
    public int NaturalWidth { get; set; }
    public int NaturalHeight { get; set; }
    public string? CameraId { get; set; }
    public string? CameraDisplayName { get; set; }
    public string? VideoFilePath { get; set; }
    public double AudioVolume { get; set; } = 1.0;
    public bool IsMuted { get; set; }
}

public sealed class CameraSceneModel
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = string.Empty;
    public List<SceneSourceModel> Sources { get; set; } = new();

    // Legacy single-source fields kept for automatic JSON migration
    public string SourceType { get; set; } = "Camera";
    public string? CameraId { get; set; }
    public string? CameraDisplayName { get; set; }
    public string? VideoFilePath { get; set; }

    public double AudioVolume { get; set; } = 1.0;
    public bool IsMuted { get; set; }

    public string PrimaryKind =>
        Sources.Any(s => string.Equals(s.Kind, "Video", StringComparison.OrdinalIgnoreCase))
            ? "Video"
            : SourceType;

    public int SourceCount => Sources.Count;

    public override string ToString() => Name;
}

public sealed class AppSettingsModel
{
    public int OutputWidth { get; set; } = 1920;
    public int OutputHeight { get; set; } = 1080;
    public int OutputFps { get; set; } = 30;
    public string OutputPreset { get; set; } = "1080p";
    public bool PreventDistortion { get; set; } = true;
    public bool AutoCheckUpdates { get; set; } = true;
}

public sealed record ResolutionPresetItem(string Id, string Label, int Width, int Height)
{
    public override string ToString() => Label;
}
