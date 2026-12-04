namespace NexusVirtualCamera.App.Models;

public sealed record ObsSceneModel(string Name)
{
    public override string ToString() => Name;
}

public sealed class ObsSceneItemModel
{
    public ObsSceneItemModel(long id, string sourceName, bool isEnabled)
    {
        Id = id;
        SourceName = sourceName;
        IsEnabled = isEnabled;
    }

    public long Id { get; }
    public string SourceName { get; }
    public bool IsEnabled { get; set; }
}
