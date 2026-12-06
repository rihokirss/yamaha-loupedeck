using System.Text;
using System.Text.Json;
using Yamaha.Core;

internal static class SettingsTests
{
    private static readonly string Main = Path.GetFullPath(".tmp/settings-unit/settings.json");
    private static readonly string Legacy = Path.GetFullPath(".tmp/settings-unit/legacy.json");
    private static ReceiverSettings Config() => new() { Host = "127.0.0.1", SystemId = "TEST", MaxVolume = 21,
        Stations = ["My radio", "Another radio"], LastStation = "My radio", FmStationNames = new() { ["95.4"] = "TEST FM" } };
    private static byte[] Bytes(ReceiverSettings s) => JsonSerializer.SerializeToUtf8Bytes(s);
    private static ReceiverSettings Parse(byte[] bytes) => JsonSerializer.Deserialize<ReceiverSettings>(bytes)!;
    private static SettingsStore Store(MemorySettingsFiles f, string? legacy = null, List<TimeSpan>? waits = null) => new(Main, legacy, f,
        (time, ct) => { ct.ThrowIfCancellationRequested(); waits?.Add(time); return Task.CompletedTask; });
    private static bool Failed(Action action) { try { action(); return false; } catch (Exception e) when (e is IOException or InvalidOperationException or InvalidDataException) { return true; } }

    public static async Task Run()
    {
        var f = new MemorySettingsFiles(); var config = Config(); f.Data[Main] = Bytes(config);
        var store = Store(f); var loaded = await store.LoadAsync();
        Tests.Assert(loaded.Ready && loaded.Source == "primary" && loaded.Settings!.MaxVolume == 21 && loaded.Settings.Stations.SequenceEqual(config.Stations) && loaded.Settings.FmStationNames["95.4"] == "TEST FM", "settings load retains identity, volume ceiling, custom stations and RDS names");
        store.Save(loaded.Settings!);
        Tests.Assert(Parse(f.Data[store.BackupPath]).SystemId == "TEST" && Parse(f.Data[Main]).MaxVolume == 21, "first validated save seeds a known-good backup");
        var writes = f.Writes; store.Save(loaded.Settings!);
        Tests.Assert(f.Writes == writes, "unchanged settings avoid repeated disk writes");
        loaded.Settings!.MaxVolume = 17; store.Save(loaded.Settings);
        Tests.Assert(Parse(f.Data[Main]).MaxVolume == 17 && Parse(f.Data[store.BackupPath]).MaxVolume == 21, "durable update retains previous validated settings in backup");

        var corrupt = new byte[435]; f.Data[Main] = corrupt; var waits = new List<TimeSpan>(); store = Store(f, waits: waits);
        loaded = await store.LoadAsync();
        Tests.Assert(loaded.Source == "backup" && loaded.Settings!.MaxVolume == 21 && waits.Count == 2, "NUL-filled startup file is retried before using validated backup");
        var goodBackup = f.Data[store.BackupPath].ToArray(); store.Save(loaded.Settings!);
        Tests.Assert(Parse(f.Data[Main]).MaxVolume == 21 && f.Data.Any(p => p.Key.StartsWith(Main + ".corrupt-") && p.Value.SequenceEqual(corrupt)) && f.Data[store.BackupPath].SequenceEqual(goodBackup), "recovery preserves corrupt bytes and never rotates them over the good backup");

        f.Data[Main] = Encoding.UTF8.GetBytes("{\"Host\":"); store = Store(f); loaded = await store.LoadAsync(); store.Save(loaded.Settings!);
        Tests.Assert(Parse(f.Data[Main]).SystemId == "TEST" && f.Data.Count(p => p.Key.StartsWith(Main + ".corrupt-")) == 2, "truncated JSON also recovers while preserving evidence");
        f.Data[store.BackupPath] = Encoding.UTF8.GetBytes("bad backup"); store = Store(f); loaded = await store.LoadAsync(); store.Save(loaded.Settings!);
        Tests.Assert(Parse(f.Data[store.BackupPath]).SystemId == "TEST" && f.Data.Keys.Any(p => p.StartsWith(store.BackupPath + ".corrupt-")), "valid primary repairs a corrupt backup without deleting the bad bytes");

        f = new(); f.Data[Main] = corrupt; store = Store(f); loaded = await store.LoadAsync();
        Tests.Assert(!loaded.Ready && f.Writes == 0 && f.Data[Main].SequenceEqual(corrupt), "no usable config leaves files untouched and returns a retryable waiting state");
        Tests.Assert(Failed(() => store.Save(Config())) && f.Writes == 0, "unsuccessful startup cannot write defaults or overwrite configuration");
        f.Data[Main] = Bytes(Config()); loaded = await store.LoadAsync();
        Tests.Assert(loaded.Ready && loaded.Source == "primary", "waiting settings store recovers after the file becomes readable without a process restart");

        f = new(); f.Data[Main] = Bytes(Config()); f.Data[Main + ".bak"] = Bytes(Config() with { MaxVolume = 9 });
        f.ReadOverride = (path, attempt) => path == Main && attempt == 1 ? throw new IOException("transient read") : null;
        store = Store(f); loaded = await store.LoadAsync();
        Tests.Assert(loaded.Source == "primary" && loaded.Settings!.MaxVolume == 21, "transient I/O failure retries the latest primary instead of reverting to stale backup");
        f.ReadCounts.Clear(); f.ReadOverride = (path, attempt) => path == Main && attempt == 1 ? corrupt : null;
        store = Store(f); loaded = await store.LoadAsync();
        Tests.Assert(loaded.Source == "primary" && f.Writes == 0 && !f.Data.Keys.Any(p => p.Contains(".corrupt-")), "transient NUL read does not rewrite or archive a currently valid file");
        f.ReadCounts.Clear(); f.ReadOverride = (path, _) => path == Main ? throw new IOException("locked") : null;
        store = Store(f); loaded = await store.LoadAsync(); writes = f.Writes;
        Tests.Assert(loaded.Source == "backup" && Failed(() => store.Save(loaded.Settings!)) && f.Writes == writes && Parse(f.Data[Main]).MaxVolume == 21, "locked primary can use backup in memory but cannot be overwritten blindly");

        f = new(); f.Data[Legacy] = Bytes(Config()); store = Store(f, Legacy); loaded = await store.LoadAsync(); store.Save(loaded.Settings!);
        Tests.Assert(loaded.Source == "legacy" && Parse(f.Data[Main]).SystemId == "TEST" && f.Data[Legacy].SequenceEqual(Bytes(Config())), "missing primary supports original legacy migration without modifying legacy settings");
        f = new(); f.Data[Main] = corrupt; f.Data[Legacy] = Bytes(Config()); store = Store(f, Legacy); loaded = await store.LoadAsync();
        Tests.Assert(!loaded.Ready && f.Writes == 0, "corrupt existing primary never silently reverts to obsolete legacy configuration");

        var invalid = new[] { Array.Empty<byte>(), Encoding.UTF8.GetBytes("null"), Encoding.UTF8.GetBytes("{}"),
            Bytes(Config() with { Model = "RX-V4A" }), Bytes(Config() with { SystemId = "" }), Bytes(Config() with { Host = "not an IP" }),
            Bytes(Config() with { MaxVolume = 101 }), Bytes(Config() with { Stations = [] }), Bytes(Config() with { Stations = null! }),
            Bytes(Config() with { FmStationNames = null! }) };
        foreach (var bytes in invalid)
        {
            f = new(); f.Data[Main] = bytes; store = Store(f); loaded = await store.LoadAsync();
            if (loaded.Ready || f.Writes != 0) throw new Exception("Invalid settings were accepted");
        }
        Tests.Assert(true, "empty/null/incomplete settings, wrong receiver, invalid host/limits and null controls are rejected safely");
        f = new(); f.Data[Main] = corrupt; f.Data[Main + ".bak"] = Bytes(Config() with { Model = "RX-V4A" }); store = Store(f);
        Tests.Assert(!(await store.LoadAsync()).Ready && f.Writes == 0, "backup validation also refuses an unrelated Yamaha model");
        foreach (var encoding in new Encoding[] { new UTF8Encoding(true), Encoding.Unicode })
        {
            f = new(); f.Data[Main] = encoding.GetPreamble().Concat(encoding.GetBytes(JsonSerializer.Serialize(Config()))).ToArray();
            if (!(await Store(f).LoadAsync()).Ready) throw new Exception("BOM compatibility failed");
        }
        Tests.Assert(true, "UTF-8 and UTF-16 BOM settings retain existing read compatibility");

        f = new(); store = Store(f); using var cancel = new CancellationTokenSource(); cancel.Cancel(); var cancelled = false;
        try { await store.LoadAsync(cancel.Token); } catch (OperationCanceledException) { cancelled = true; }
        Tests.Assert(cancelled && f.ReadCounts.Count == 0, "shutdown cancellation stops settings recovery before disk/network work");
        f = new(); using var duringRetry = new CancellationTokenSource();
        store = new(Main, files: f, delay: (_, ct) => { duringRetry.Cancel(); return Task.FromCanceled(ct); }); cancelled = false;
        try { await store.LoadAsync(duringRetry.Token); } catch (OperationCanceledException) { cancelled = true; }
        Tests.Assert(cancelled && f.ReadCounts[Main] == 1, "shutdown also cancels an in-progress settings retry delay");

        f = new(); f.Data[Main] = Bytes(Config()); store = Store(f); loaded = await store.LoadAsync(); store.Save(loaded.Settings!);
        var originalMain = f.Data[Main].ToArray(); var originalBackup = f.Data[store.BackupPath].ToArray();
        loaded.Settings!.MaxVolume = 11; f.FailWritePrefix = Main + ".tmp-";
        Tests.Assert(Failed(() => store.Save(loaded.Settings)) && f.Data[Main].SequenceEqual(originalMain) && (f.Data[store.BackupPath].SequenceEqual(originalBackup) || f.Data[store.BackupPath].SequenceEqual(originalMain)) && !f.Data.Keys.Any(p => p.Contains(".tmp-")), "interrupted temporary write preserves primary/validated backup and clears partial temp file");
        f.FailWritePrefix = null; f.FailReplace = true;
        Tests.Assert(Failed(() => store.Save(loaded.Settings)) && f.Data[Main].SequenceEqual(originalMain), "failed atomic replacement cannot truncate the primary");
        f.FailReplace = false; store.Save(loaded.Settings);
        Tests.Assert(Parse(f.Data[Main]).MaxVolume == 11 && Parse(f.Data[store.BackupPath]).MaxVolume == 21, "save succeeds on the next attempt after a disk/replace failure");
        f.Data[Main] = corrupt; store.Save(loaded.Settings);
        Tests.Assert(Parse(f.Data[Main]).MaxVolume == 11 && Parse(f.Data[store.BackupPath]).MaxVolume == 21, "running plugin can repair later corruption from validated memory without damaging backup");
        store.Save(loaded.Settings);
        Tests.Assert(Parse(f.Data[store.BackupPath]).MaxVolume == 11, "next validated read refreshes backup to latest configuration even when memory settings are unchanged");
        writes = f.Writes; store.Save(loaded.Settings);
        Tests.Assert(f.Writes == writes, "settled primary/backup do not produce recurring disk writes");
        f.Data[Main] = corrupt; f.FailWritePrefix = Main + ".corrupt-";
        // Use different corrupt bytes so this exercises creating a new evidence archive.
        f.Data[Main] = new byte[437];
        Tests.Assert(Failed(() => store.Save(loaded.Settings)) && f.Data[Main].Length == 437, "failed evidence-archive write does not replace the damaged primary");
        f.FailWritePrefix = null; store.Save(loaded.Settings);
        Tests.Assert(Parse(f.Data[Main]).MaxVolume == 11, "evidence-archive failure is retryable rather than leaving recovery permanently blocked");

        var directory = Path.GetFullPath(Path.Combine(".tmp", "settings-io", Guid.NewGuid().ToString("N")));
        var pathOnDisk = Path.Combine(directory, "settings.json"); var disk = new SettingsFiles();
        disk.WriteDurable(pathOnDisk, Bytes(Config())); var diskStore = new SettingsStore(pathOnDisk);
        loaded = await diskStore.LoadAsync(); diskStore.Save(loaded.Settings!); loaded.Settings!.MaxVolume = 12; diskStore.Save(loaded.Settings);
        Tests.Assert(Parse(File.ReadAllBytes(pathOnDisk)).MaxVolume == 12 && Parse(File.ReadAllBytes(diskStore.BackupPath)).MaxVolume == 21 && Directory.GetFiles(directory, "*.tmp-*").Length == 0, "real Windows write-through, flush-to-disk and file replacement produce valid primary/backup without orphan temps");
    }
}

internal sealed class MemorySettingsFiles : ISettingsFiles
{
    public Dictionary<string, byte[]> Data = [];
    public Dictionary<string, int> ReadCounts = [];
    public Func<string, int, byte[]?>? ReadOverride;
    public string? FailWritePrefix;
    public bool FailReplace;
    public int Writes;
    public byte[] Read(string path)
    {
        ReadCounts[path] = ReadCounts.GetValueOrDefault(path) + 1;
        var custom = ReadOverride?.Invoke(path, ReadCounts[path]);
        if (custom != null) return custom.ToArray();
        return Data.TryGetValue(path, out var bytes) ? bytes.ToArray() : throw new FileNotFoundException();
    }
    public void WriteDurable(string path, byte[] data)
    {
        Writes++;
        if (Data.ContainsKey(path)) throw new IOException("File already exists");
        if (FailWritePrefix != null && path.StartsWith(FailWritePrefix)) { Data[path] = data.Take(data.Length / 2).ToArray(); throw new IOException("Interrupted write"); }
        Data[path] = data.ToArray();
    }
    public void Replace(string temporary, string destination)
    { if (FailReplace) throw new IOException("Replace failed"); Data[destination] = Data[temporary]; Data.Remove(temporary); }
    public void Delete(string path) => Data.Remove(path);
}
