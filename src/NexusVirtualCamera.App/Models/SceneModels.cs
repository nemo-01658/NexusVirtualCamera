namespace NexusVirtualCamera.App.Models;

public sealed class CameraSceneModel
{
    public string Name { get; set; } = string.Empty;
    public string SourceType { get; set; } = "Camera";
    public string? CameraId { get; set; }
    public string? CameraDisplayName { get; set; }
    public string? VideoFilePath { get; set; }
    public double AudioVolume { get; set; } = 1.0;
    public bool IsMuted { get; set; }

    public override string ToString() => Name;
}
