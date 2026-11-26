using System.IO;
using System.Text.Json;

namespace MacDow.Windows;

internal sealed class BrowserFavorites(string? filePath = null)
{
    readonly string path = Path.GetFullPath(filePath ?? Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MAC-DOW", "folder-favorites.json"));
    static readonly object writeLock = new();

    public IReadOnlyList<string> Get(string scope)
    {
        try
        {
            var all = Read();
            return all.TryGetValue(scope, out var folders) ? folders : [];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    public static bool SamePath(string scope, string left, string right)
    {
        if (scope != "pc")
            return string.Equals(left.TrimEnd('/'), right.TrimEnd('/'), StringComparison.Ordinal);
        return string.Equals(left.Replace('/', '\\').TrimEnd('\\'), right.Replace('/', '\\').TrimEnd('\\'),
            StringComparison.OrdinalIgnoreCase);
    }

    public void Set(string scope, string folder, bool favorite)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(scope);
        ArgumentException.ThrowIfNullOrWhiteSpace(folder);
        lock (writeLock)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            // Separate Windows sessions can share this user's settings.
            using var writer = new FileStream(path + ".lock", FileMode.OpenOrCreate, FileAccess.Write,
                FileShare.None, 1, FileOptions.DeleteOnClose);
            var all = Read();
            if (!all.TryGetValue(scope, out var folders))
                all[scope] = folders = [];
            int index = folders.FindIndex(saved => SamePath(scope, saved, folder));
            bool alreadyFavorite = index >= 0;
            if (alreadyFavorite == favorite)
                return;
            if (favorite)
                folders.Add(folder);
            else
                folders.RemoveAt(index);
            if (folders.Count == 0)
                all.Remove(scope);

            string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllText(temporary, JsonSerializer.Serialize(all));
                File.Move(temporary, path, true);
            }
            finally
            {
                File.Delete(temporary);
            }
        }
    }

    Dictionary<string, List<string>> Read()
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            var all = JsonSerializer.Deserialize<Dictionary<string, List<string>>>(stream);
            if (all is null || all.Values.Any(folders => folders is null || folders.Any(string.IsNullOrWhiteSpace)))
                throw new JsonException();
            return all;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return [];
        }
        catch (JsonException ex)
        {
            throw new IOException("The saved favorites file could not be read.", ex);
        }
    }
}
