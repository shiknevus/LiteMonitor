using System.Diagnostics;
using System.Text.Json;

namespace LiteMonitor.src.Core;

/// <summary>Portable settings and traffic use the same atomic file format and recovery rules.</summary>
internal sealed class PortableJson<T>(string path) where T : class
{
    private readonly object _gate = new();
    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNameCaseInsensitive = true, WriteIndented = true,
        ReadCommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true
    };

    public T? Load()
    {
        lock (_gate) return Read(path) ?? Read(path + ".bak");
    }

    public bool Save(T value)
    {
        lock (_gate)
        {
            string temp = path + ".tmp";
            try
            {
                File.WriteAllBytes(temp, JsonSerializer.SerializeToUtf8Bytes(value, Options));
                // A failed primary must never displace a good backup.
                if (Read(path) != null) File.Copy(path, path + ".bak", overwrite: true);
                File.Move(temp, path, overwrite: true);
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                Debug.WriteLine(ex);
                try { File.Delete(temp); } catch (IOException) { } catch (UnauthorizedAccessException) { }
                return false;
            }
        }
    }

    private static T? Read(string file)
    {
        try
        {
            return File.Exists(file) ? JsonSerializer.Deserialize<T>(File.ReadAllText(file), Options) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            Debug.WriteLine(ex);
            return null;
        }
    }
}
