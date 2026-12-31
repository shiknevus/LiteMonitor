using System.Security.Cryptography;
using System.Text.Json;

namespace LiteMonitor.src.Core;

internal enum LoadState { Missing, Loaded, Recovered, Invalid, Unreadable }

internal interface IStoredData
{
    bool IsValid();
}

/// <summary>Validate before selecting a primary and before allowing it to replace a good backup.</summary>
internal sealed class PortableJson<T>(string path, bool protectExternalChanges = false) where T : class, IStoredData
{
    private readonly object _gate = new();
    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNameCaseInsensitive = true, WriteIndented = true,
        ReadCommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true
    };
    private bool _loaded, _readFailed;
    private string? _expected, _observed;
    public string? LastError { get; private set; }
    public DateTime? LastSaved { get; private set; }
    public T? Load() => Load(out _);

    public T? Load(out LoadState state)
    {
        lock (_gate)
        {
            var data = ReadBest(out state);
            _loaded = true;
            _readFailed = state is LoadState.Unreadable or LoadState.Invalid;
            _expected = _observed;
            return data;
        }
    }

    public bool Save(T value) => Update(_ => value);

    // A process-local lock cannot serialize a portable copy opened in two user sessions.
    // Hold the file lease over the entire read/merge/replace operation, not just the rename.
    public bool Update(Func<T?, T> update)
    {
        lock (_gate)
        {
            string temp = path + ".tmp";
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
                using var lease = new FileStream(path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite,
                    FileShare.None, 1, FileOptions.DeleteOnClose);
                var previous = ReadBest(out var state);
                if (state is LoadState.Unreadable or LoadState.Invalid) return false;
                // A stale desktop or a copy that could not read settings at startup
                // must not replace an existing profile with an old or default draft.
                // Traffic uses an explicit delta merge instead of this guard.
                if (protectExternalChanges && _loaded && (_readFailed || _expected != _observed))
                {
                    LastError = _readFailed ? "启动时未能读取原设置，请检查文件后重启程序" :
                        "设置已被其他会话更改，请重启程序以读取最新设置";
                    return false;
                }
                T value = update(previous);
                if (!value.IsValid())
                {
                    LastError = "内容不完整，已保留原文件";
                    return false;
                }

                var bytes = JsonSerializer.SerializeToUtf8Bytes(value, Options);
                try
                {
                    using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
                    {
                        stream.Write(bytes);
                        stream.Flush(flushToDisk: true);
                    }
                    if (state == LoadState.Loaded)
                    {
                        // On portable filesystems without ReplaceFile support retain a validated copy first.
                        try { File.Replace(temp, path, path + ".bak", ignoreMetadataErrors: true); }
                        catch (Exception ex) when (ex is PlatformNotSupportedException ||
                            ex is IOException io && (io.HResult & 0xffff) is 1 or 50)
                        {
                            File.Copy(path, path + ".bak", overwrite: true);
                            File.Move(temp, path, overwrite: true);
                        }
                    }
                    else File.Move(temp, path, overwrite: true);
                    if (protectExternalChanges)
                    {
                        _expected = Convert.ToHexString(SHA256.HashData(bytes));
                        _loaded = true;
                    }
                    LastSaved = DateTime.Now;
                    LastError = null;
                    return true;
                }
                finally
                {
                    try { File.Delete(temp); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Diagnostics.Report("清理临时文件", ex); }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
            {
                LastError = ex.Message;
                return false;
            }
        }
    }

    private T? ReadBest(out LoadState state)
    {
        LastError = null;
        _observed = null;
        T? primary = Read(path, out var main);
        if (primary != null) { state = LoadState.Loaded; return primary; }
        T? backup = Read(path + ".bak", out var saved);
        if (main == LoadState.Unreadable || saved == LoadState.Unreadable)
        {
            state = LoadState.Unreadable;
            return backup;
        }
        state = backup != null ? LoadState.Recovered :
            main == LoadState.Invalid || saved == LoadState.Invalid ? LoadState.Invalid : LoadState.Missing;
        return backup;
    }

    private T? Read(string file, out LoadState state)
    {
        try
        {
            using var input = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            var value = JsonSerializer.Deserialize<T>(input, Options);
            if (value?.IsValid() == true)
            {
                if (protectExternalChanges)
                {
                    input.Position = 0;
                    _observed = Convert.ToHexString(SHA256.HashData(input));
                }
                state = LoadState.Loaded;
                return value;
            }
            state = LoadState.Invalid;
            LastError = "文件内容未通过校验";
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            state = LoadState.Missing;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            state = ex is JsonException ? LoadState.Invalid : LoadState.Unreadable;
            LastError = ex.Message;
        }
        return null;
    }
}
