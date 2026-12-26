namespace Yamaha.Core;

public sealed partial class Receiver
{
    private readonly object _stateLock = new();
    private volatile ReceiverState _state = new();
    private long _volumeVersion, _muteVersion;
    private RenderingEvents? _events;
    private CancellationTokenSource? _feedbackStop;
    private Task _feedbackTask = Task.CompletedTask;
    private Action<string>? _log;
    private string? _feedbackHost;

    internal int EventPort { get; init; } = 8080;

    public void EnableFeedback(Action<string> log)
    {
        lock (_stateLock)
        {
            _log = log;
            if (State.Available && _verified) RestartFeedback(Settings.Host);
        }
    }

    private void RestartFeedback(string? host)
    {
        _feedbackStop?.Cancel();
        _events = null;
        _feedbackHost = host;
        if (host == null || _log == null) return;
        var stop = _feedbackStop = CancellationTokenSource.CreateLinkedTokenSource(_ct);
        var log = _log;
        var previous = _feedbackTask;
        _feedbackTask = Task.Run(async () =>
        {
            await previous;
            var ct = stop.Token;
            var replaceAfter = DateTime.MinValue;
            try
            {
                while (!ct.IsCancellationRequested)
                {
                    RenderingEvents? session = null;
                    session = new(host, (volume, mute) => ApplyNotification(session!, volume, mute), log, EventPort);
                    lock (_stateLock)
                    {
                        if (ct.IsCancellationRequested) return;
                        _events = session;
                    }
                    try
                    {
                        if (await session.RunAsync(replaceAfter, ct))
                        {
                            replaceAfter = DateTime.UtcNow.AddSeconds(30);
                            log("Missing volume or mute notification, refreshing subscription");
                        }
                    }
                    catch (Exception ex) when (!ct.IsCancellationRequested)
                    {
                        log("Volume notifications unavailable (" + ex.GetType().Name + "), polling continues");
                        await Task.Delay(60000, ct);
                    }
                }
            }
            catch (Exception) when (ct.IsCancellationRequested) { }
            finally
            {
                lock (_stateLock) { if (_feedbackStop == stop) _feedbackStop = null; }
                stop.Dispose();
            }
        });
    }

    private void ApplyNotification(RenderingEvents session, int? volume, bool? mute)
    {
        lock (_stateLock)
        {
            if (_events != session || !State.Available || _ct.IsCancellationRequested) return;
            if (volume != null) _volumeVersion++;
            if (mute != null) _muteVersion++;
            var next = State with { Volume = volume ?? State.Volume, Muted = mute ?? State.Muted };
            if (next == State) return;
            _state = next;
        }
        Changed?.Invoke();
    }

    private void PublishPoll(ReceiverState next, long volumeVersion, long muteVersion)
    {
        lock (_stateLock)
        {
            var wake = State.Available && !State.Power && next.Power;
            if (volumeVersion != _volumeVersion) next = next with { Volume = State.Volume };
            if (muteVersion != _muteVersion) next = next with { Muted = State.Muted };
            _state = next;
            if (_log != null && _verified && (wake || _feedbackHost != Settings.Host)) RestartFeedback(Settings.Host);
            _events?.Compare(next, DateTime.UtcNow);
        }
        Changed?.Invoke();
    }

    public void Dispose()
    {
        lock (_stateLock) { _log = null; RestartFeedback(null); }
        _feedbackTask.Wait(1500);
        _transport.Dispose();
    }
}
