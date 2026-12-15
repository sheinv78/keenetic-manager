namespace KeeneticManager.Desktop;

internal static class PrivateFile
{
    private const UnixFileMode OwnerOnly = UnixFileMode.UserRead | UnixFileMode.UserWrite;

    // Права задаём при создании, не меняя существующие родительские каталоги.
    internal static void CreateDirectory(string directory)
    {
        if (OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(directory);
            return;
        }
        // UnixFileMode применяется только к последнему уровню пути.
        var parent = Path.GetDirectoryName(Path.GetFullPath(directory));
        if (parent != null && !Directory.Exists(parent)) CreateDirectory(parent);
        Directory.CreateDirectory(directory, OwnerOnly | UnixFileMode.UserExecute);
    }

    internal static FileStream Create(string path)
    {
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = OwnerOnly;
        return new FileStream(path, options);
    }

    internal static void WriteNewText(string path, string text)
    {
        using var writer = new StreamWriter(Create(path));
        writer.Write(text);
    }

    internal static void WriteText(string path, string text, bool overwrite = true)
    {
        var directory = Path.GetDirectoryName(Path.GetFullPath(path))!;
        CreateDirectory(directory);
        var temporary = Path.Combine(directory, Path.GetRandomFileName());
        var stream = Create(temporary);
        try
        {
            using (var writer = new StreamWriter(stream)) writer.Write(text);
            File.Move(temporary, path, overwrite);
        }
        finally { File.Delete(temporary); }
    }
}
