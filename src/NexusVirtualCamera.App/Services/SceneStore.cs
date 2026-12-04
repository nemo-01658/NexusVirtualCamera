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

    private readonly string _filePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "NexusVirtualCamera",
        "scenes.json");

    public IReadOnlyList<CameraSceneModel> Load()
    {
        try
        {
            if (!File.Exists(_filePath))
                return [];

            return JsonSerializer.Deserialize<List<CameraSceneModel>>(File.ReadAllText(_filePath), JsonOptions) ?? [];
        }
        catch
        {
            return [];
        }
    }

    public void Save(IEnumerable<CameraSceneModel> scenes)
    {
        var directory = Path.GetDirectoryName(_filePath)!;
        Directory.CreateDirectory(directory);
        var json = JsonSerializer.Serialize(scenes, JsonOptions);
        File.WriteAllText(_filePath, json);
    }
}
