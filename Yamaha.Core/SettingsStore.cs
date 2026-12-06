using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Yamaha.Core;

public record SettingsLoadResult(ReceiverSettings? Settings, string Source)
{
    public bool Ready => Settings != null;
}

public interface ISettingsFiles
{
    byte[] Read(string path);
    void WriteDurable(string path, byte[] data);
    void Replace(string temporary, string destination);
    void Delete(string path);
}

public sealed class SettingsFiles : ISettingsFiles
{
    public byte[] Read(string path) => File.ReadAllBytes(path);
    public void WriteDurable(string path, byte[] data)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough);
        file.Write(data);
        file.Flush(flushToDisk: true);
    }
    public void Replace(string temporary, string destination)
    {
        if (File.Exists(destination)) File.Replace(temporary, destination, null);
        else File.Move(temporary, destination);
    }
    public void Delete(string path) => File.Delete(path);
}

/// <summary>Never replaces an unreadable file or writes defaults after an unsuccessful load.</summary>
public sealed class SettingsStore
{
    private readonly object _sync = new();
    private readonly ISettingsFiles _files;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;
    private readonly string? _legacy;
    private bool _loaded;
    public string Path { get; }
    public string BackupPath => Path + ".bak";
    private enum Failure { None, Missing, Invalid, Unreadable }
    private record ReadResult(byte[]? Bytes, ReceiverSettings? Settings, Failure Failure);

    public SettingsStore(string path, string? legacy = null, ISettingsFiles? files = null,
        Func<TimeSpan, CancellationToken, Task>? delay = null)
    { Path = System.IO.Path.GetFullPath(path); _legacy = legacy; _files = files ?? new SettingsFiles(); _delay = delay ?? Task.Delay; }

    public static void Validate(ReceiverSettings s)
    {
        if (s.Model != "R-N301" || string.IsNullOrWhiteSpace(s.SystemId) || s.SystemId.Contains('\0'))
            throw new InvalidDataException("Receiver model/identity is missing or invalid");
        if (s.Host == null || s.Host.Length > 0 && (!IPAddress.TryParse(s.Host, out var ip) || ip.AddressFamily != AddressFamily.InterNetwork))
            throw new InvalidDataException("Receiver host is not an IPv4 address");
        if (s.MaxVolume is < 0 or > 100 || s.Stations == null || s.Stations.Length is 0 or > 64 || s.Stations.Any(string.IsNullOrWhiteSpace)
            || s.WorkspaceId == null || s.LastStation == null || s.FmStationNames == null)
            throw new InvalidDataException("Receiver controls/settings are invalid");
    }
    private ReadResult Read(string path)
    {
        byte[]? bytes = null;
        try
        {
            bytes = _files.Read(path);
            if (bytes.Length is 0 or > 1_048_576) return new(bytes, null, Failure.Invalid);
            // Retain File.ReadAllText's BOM-aware behavior for existing installations.
            using var reader = new StreamReader(new MemoryStream(bytes), Encoding.UTF8, true);
            var settings = JsonSerializer.Deserialize<ReceiverSettings>(reader.ReadToEnd());
            if (settings == null) return new(bytes, null, Failure.Invalid);
            Validate(settings);
            return new(bytes, settings, Failure.None);
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { return new(null, null, Failure.Missing); }
        catch (Exception e) when (e is JsonException or InvalidDataException) { return new(bytes, null, Failure.Invalid); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return new(null, null, Failure.Unreadable); }
    }
    public async Task<SettingsLoadResult> LoadAsync(CancellationToken ct = default)
    {
        // Disk/cache/file-lock failures must never escape the SDK's synchronous Load callback.
        for (var attempt = 0; attempt < 3; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            if (attempt > 0) await _delay(TimeSpan.FromMilliseconds(attempt == 1 ? 250 : 1000), ct);
            lock (_sync)
            {
                var primary = Read(Path);
                if (primary.Settings != null) { _loaded = true; return new(primary.Settings, "primary"); }
            }
        }
        lock (_sync)
        {
            ct.ThrowIfCancellationRequested();
            var backup = Read(BackupPath);
            if (backup.Settings != null) { _loaded = true; return new(backup.Settings, "backup"); }
            if (_legacy != null && Read(Path).Failure == Failure.Missing)
            {
                var legacy = Read(_legacy);
                if (legacy.Settings != null) { _loaded = true; return new(legacy.Settings, "legacy"); }
            }
            return new(null, "unavailable");
        }
    }
    private void AtomicWrite(string path, byte[] bytes)
    {
        var temporary = path + ".tmp-" + Guid.NewGuid().ToString("N");
        try { _files.WriteDurable(temporary, bytes); _files.Replace(temporary, path); }
        finally { try { _files.Delete(temporary); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } }
    }
    private void PreserveInvalid(string path, ReadResult result)
    {
        if (result.Failure != Failure.Invalid || result.Bytes == null) return;
        var archive = path + ".corrupt-" + Convert.ToHexString(SHA256.HashData(result.Bytes))[..16];
        byte[]? old = null;
        try { old = _files.Read(archive); }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { }
        if (old == null) AtomicWrite(archive, result.Bytes);
        else if (!old.SequenceEqual(result.Bytes)) AtomicWrite(archive + "-" + Guid.NewGuid().ToString("N"), result.Bytes);
    }
    public void Save(ReceiverSettings settings)
    {
        lock (_sync)
        {
            if (!_loaded) throw new InvalidOperationException("Settings have not been safely loaded; default writes are disabled");
            Validate(settings);
            var bytes = JsonSerializer.SerializeToUtf8Bytes(settings, new JsonSerializerOptions { WriteIndented = true });
            var primary = Read(Path); var backup = Read(BackupPath);
            if (primary.Failure == Failure.Unreadable || backup.Failure == Failure.Unreadable)
                throw new IOException("Settings are temporarily unreadable; preserving files and retrying later");
            PreserveInvalid(Path, primary); PreserveInvalid(BackupPath, backup);
            // Keep the previous validated primary. Never rotate corrupt bytes over the backup.
            var backupBytes = primary.Settings != null ? primary.Bytes : backup.Settings == null ? bytes : null;
            if (backupBytes != null && (backup.Bytes == null || !backup.Bytes.SequenceEqual(backupBytes))) AtomicWrite(BackupPath, backupBytes);
            // Preserve an unchanged primary byte-for-byte, including BOM/formatting/unknown fields.
            var unchanged = primary.Settings != null && JsonSerializer.SerializeToUtf8Bytes(primary.Settings, new JsonSerializerOptions { WriteIndented = true }).SequenceEqual(bytes);
            if (!unchanged) AtomicWrite(Path, bytes);
        }
    }
}
