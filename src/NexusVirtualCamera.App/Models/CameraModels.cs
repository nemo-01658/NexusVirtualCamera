namespace NexusVirtualCamera.App.Models;

public sealed record CameraDeviceModel(string Id, string DisplayName, bool IsObsVirtualCamera)
{
    public override string ToString() => DisplayName;
}

public sealed record CameraFormatModel(uint Width, uint Height, double FramesPerSecond)
{
    public string DisplayName => $"{Width} × {Height}";
    public string FpsDisplayName => $"{FramesPerSecond:0.#} FPS";
}

public enum NexusConnectionState
{
    Idle,
    Discovering,
    InputReady,
    Starting,
    Running,
    ReconnectPending,
    Stopping,
    Faulted
}
