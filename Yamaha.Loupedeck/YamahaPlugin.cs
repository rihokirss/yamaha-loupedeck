using Yamaha.Core;

namespace Loupedeck.YamahaDirectPlugin;

public sealed class YamahaDirectPlugin : Plugin
{
    public override bool UsesApplicationApiOnly => true;
    public override bool HasNoApplication => true;
    public static YamahaDirectPlugin? Current { get; private set; }
    internal Receiver Receiver { get; private set; } = null!;
    internal VolumePump Volume { get; private set; } = null!;
    internal event Action? Updated;
    internal event Action? VolumeUpdated;
    internal string UiError { get; private set; } = "";
    private readonly CancellationTokenSource _stop = new();
    private DateTime _visibleUntil;
    private readonly string _settingsPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "YamahaDirect", "settings.json");
    private Task? _pollTask;
    private SettingsStore _settings = null!;
    private volatile bool _settingsReady;
    private int _sourceIndex = -1;
    private DateTime _sourceExpires;
    public override void Load()
    {
        // No configuration I/O in the SDK callback: even a broken/locked file must leave actions loaded.
        var legacyPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CodexController", "Yamaha", "settings.json");
        _settings = new SettingsStore(_settingsPath, legacyPath);
        InitializeReceiver(new());
        Current = this;
        _pollTask = Task.Run(Poll);
    }
    private void InitializeReceiver(ReceiverSettings settings)
    {
        // The placeholder is offline; commands remain disabled until a validated settings load succeeds.
        var oldVolume = Volume; var oldReceiver = Receiver;
        Receiver = new Receiver(settings, new HttpYamahaTransport(), _stop.Token);
        Receiver.Changed += () => { if (!Receiver.State.Available) Volume?.Discard(); Updated?.Invoke(); };
        Receiver.EnableFeedback(message => Log.Info("Yamaha: " + message));
        Receiver.AddressChanged += SaveSettings;
        Receiver.SettingsChanged += SaveSettings;
        Volume = new VolumePump(Receiver);
        Volume.Changed += () => VolumeUpdated?.Invoke();
        Volume.Failed += ex => Error(ex);
        oldVolume?.Dispose(); oldReceiver?.Dispose();
    }
    private void SaveSettings()
    {
        if (!_settingsReady) return;
        try { _settings.Save(Receiver.Settings); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        { Error(new ReceiverException("Seadeid ei saa salvestada; proovin uuesti")); Log.Error("Yamaha settings save: " + ex.GetType().Name); }
    }
    private async Task Poll()
    {
        var nextDiscovery = DateTime.MinValue;
        var nextRefresh = DateTime.MinValue;
        while (!_stop.IsCancellationRequested)
        {
            try
            {
                if (!_settingsReady)
                {
                    var loaded = await _settings.LoadAsync(_stop.Token);
                    if (!loaded.Ready)
                    {
                        Error(new ReceiverException("Seaded pole loetavad; proovin uuesti"));
                        await Task.Delay(5000, _stop.Token);
                        continue; // Never discover a different receiver or save empty defaults.
                    }
                    InitializeReceiver(loaded.Settings!);
                    _sourceIndex = -1;
                    _settingsReady = true;
                    Log.Info("Yamaha settings loaded from " + loaded.Source);
                    SaveSettings(); // Seed/repair the validated backup even while the receiver is offline.
                    Updated?.Invoke();
                }
                bool visible;
                try { visible = await WorkspaceVisibility.IsVisible(_stop.Token, Receiver.Settings.WorkspaceId); }
                catch { visible = DateTime.UtcNow < _visibleUntil; }
                if (!visible && DateTime.UtcNow < nextRefresh) { await Task.Delay(2000, _stop.Token); continue; }
                nextRefresh = DateTime.UtcNow.AddSeconds(10);
                if (Receiver.Settings.Host.Length == 0) await Receiver.RediscoverAsync();
                else await Receiver.RefreshAsync();
                if (Receiver.State.Available) { var hadError = UiError.Length > 0; UiError = ""; SaveSettings(); if (hadError) Updated?.Invoke(); }
            }
            catch (Exception ex) when (!_stop.IsCancellationRequested)
            {
                Error(ex);
                if (_settingsReady && DateTime.UtcNow > nextDiscovery)
                {
                    nextDiscovery = DateTime.UtcNow.AddSeconds(30);
                    try { await Receiver.RediscoverAsync(); } catch (Exception foundError) { Error(foundError); }
                }
            }
            try { await Task.Delay(2000, _stop.Token); } catch (OperationCanceledException) { }
        }
    }
    internal void Touch() => _visibleUntil = DateTime.UtcNow.AddSeconds(4);
    internal void Execute(Func<Task> action, bool requireSettings = true)
    {
        Touch();
        if (requireSettings && !_settingsReady) { Error(new ReceiverException("Seaded pole veel laaditud; käsk tühistatud")); return; }
        _ = Task.Run(async () =>
        {
            try { UiError = ""; await action(); Updated?.Invoke(); }
            catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
            catch (Exception ex) { Error(ex); }
        });
    }
    private void Error(Exception ex) { UiError = ex.Message; Log.Error("Yamaha: " + ex.Message); Updated?.Invoke(); }
    internal void AdjustVolume(int diff)
    {
        Touch();
        if (!_settingsReady) { Error(new ReceiverException("Seaded pole veel laaditud; käsk tühistatud")); return; }
        if (!Volume.Adjust(diff)) Error(new ReceiverException(Receiver.State.Available ? "Receiver is in standby" : "Receiver offline"));
    }
    internal void BrowseSource(int diff)
    {
        Touch(); var list = Receiver.Inputs;
        if (list.Length == 0) return;
        if (_sourceIndex < 0 || DateTime.UtcNow > _sourceExpires) _sourceIndex = Math.Max(0, Array.FindIndex(list, i => i.Id == Receiver.State.Input));
        _sourceIndex = ((_sourceIndex + diff) % list.Length + list.Length) % list.Length;
        _sourceExpires = DateTime.UtcNow.AddSeconds(10); Updated?.Invoke();
    }
    internal static string ShortInput(string value) => value switch { "NET RADIO" => "Radio", "TUNER" => "FM", "SERVER" => "Server", "OPTICAL" => "Optical", "COAXIAL" => "Coax", "LINE1" => "Line 1", "LINE2" => "Line 2", "LINE3" => "Line 3", _ => value };
    internal string SourcePreview => _sourceIndex >= 0 && DateTime.UtcNow < _sourceExpires && _sourceIndex < Receiver.Inputs.Length ? "→" + ShortInput(Receiver.Inputs[_sourceIndex].Id) : ShortInput(Receiver.State.Input);
    internal string ShortStation => Receiver.State.Station switch { "Raadio Kuku" => "Kuku", "Raadio 2" => "R2", "Power Hit Radio" => "Power", "Vikerraadio" => "Viker", "Raadio Elmar" => "Elmar", "Sky Plus" => "Sky+", "Star FM" => "Star", "NRJ" => "NRJ", "" => ShortInput(Receiver.State.Input), var name => name.Length <= 7 ? name : name[..7] };
    internal void ApplySource()
    {
        if (_sourceIndex < 0 || DateTime.UtcNow > _sourceExpires) return;
        var id = Receiver.Inputs[_sourceIndex].Id; _sourceIndex = -1; Execute(() => Receiver.SelectInputAsync(id));
    }
    public override void Unload()
    {
        _stop.Cancel(); Volume?.Dispose();
        try { _pollTask?.Wait(2000); } catch (AggregateException) { }
        Receiver?.Dispose(); Current = null;
    }
}
