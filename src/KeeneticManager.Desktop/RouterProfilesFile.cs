using System.Text.Json;

namespace KeeneticManager.Desktop;

internal sealed record RouterProfile(Guid Id, string Name, string Address, string Username,
    bool Remote, bool Remember, bool Primary);

internal sealed class RouterProfilesFile(string path)
{
    private string? snapshot;

    public RouterProfile[] Read()
    {
        snapshot = File.Exists(path) ? LocalTextFile.Read(path) : null;
        if (snapshot == null) return [];
        var items = JsonSerializer.Deserialize<RouterProfile[]>(snapshot) ?? throw new InvalidDataException();
        if (items.Any(item => item == null || item.Id == Guid.Empty || string.IsNullOrWhiteSpace(item.Name) ||
            string.IsNullOrWhiteSpace(item.Username) || !MainWindow.ValidProfileAddress(item)) ||
            items.Select(item => item.Id).Distinct().Count() != items.Length ||
            items.Select(item => item.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count() != items.Length ||
            items.Count(item => item.Primary) > 1)
            throw new InvalidDataException("Invalid router profiles.");
        return items;
    }

    public void Write(RouterProfile[] items)
    {
        PrivateFile.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = path + "." + Guid.NewGuid().ToString("N");
        var json = JsonSerializer.Serialize(items);
        try
        {
            PrivateFile.WriteNewText(temp, json);
            if ((File.Exists(path) ? LocalTextFile.Read(path) : null) != snapshot)
                throw new IOException("Router profiles changed in another window.");
            File.Move(temp, path, true);
            snapshot = json;
        }
        finally { File.Delete(temp); }
    }
}
