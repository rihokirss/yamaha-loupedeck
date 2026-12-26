using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace Yamaha.Core;

// Each attempt owns its listener, sequence space and subscription ID.
internal sealed class RenderingEvents(string host, Action<int?, bool?> update, Action<string> log, int port = 8080)
{
    private uint? _sequence;
    private readonly object _sync = new();
    private int? _volume;
    private bool? _mute;
    private DateTime? _volumeMiss, _muteMiss;

    internal void Compare(ReceiverState state, DateTime now)
    {
        lock (_sync)
        {
            _volumeMiss = _volume != null && _volume != state.Volume ? _volumeMiss ?? now : null;
            _muteMiss = _mute != null && _mute != state.Muted ? _muteMiss ?? now : null;
        }
    }

    internal bool Missing(DateTime now)
    {
        lock (_sync) return now - _volumeMiss >= TimeSpan.FromSeconds(2) || now - _muteMiss >= TimeSpan.FromSeconds(2);
    }

    private static XElement Parse(string text)
    {
        using var reader = XmlReader.Create(new StringReader(text), new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit });
        return XElement.Load(reader);
    }

    internal bool Notify(uint seq, string body)
    {
        if (_sequence is uint last && (seq == 0 || unchecked((int)(seq - last)) <= 0)) return false;
        var change = Parse(body).Descendants().FirstOrDefault(e => e.Name.LocalName == "LastChange");
        if (change == null) return false;
        var instance = Parse(change.Value).Elements().FirstOrDefault(e => e.Name.LocalName == "InstanceID" && (string?)e.Attribute("val") == "0");
        string? Value(string name) => (string?)instance?.Elements().FirstOrDefault(e =>
            e.Name.LocalName == name && (string?)e.Attribute("channel") == "Master")?.Attribute("val");
        int? volume = int.TryParse(Value("Volume"), out var v) && v is >= 0 and <= 100 ? v : null;
        bool? mute = Value("Mute") switch { "0" => false, "1" => true, _ => null };
        if (volume == null && mute == null) return false;
        _sequence = seq;
        lock (_sync)
        {
            if (volume != null) { _volume = volume; _volumeMiss = null; }
            if (mute != null) { _mute = mute; _muteMiss = null; }
        }
        update(volume, mute);
        return true;
    }

    private async Task<bool> Receive(TcpClient client, string path, string sid, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(2000);
        var token = timeout.Token;
        var stream = client.GetStream();
        var data = new byte[8192];
        int used = 0, end;
        while ((end = data.AsSpan(0, used).IndexOf("\r\n\r\n"u8)) < 0)
        {
            if (used == data.Length) return false;
            int n = await stream.ReadAsync(data.AsMemory(used), token);
            if (n == 0) return false;
            used += n;
        }
        var lines = Encoding.ASCII.GetString(data, 0, end).Split("\r\n");
        if (lines[0] != $"NOTIFY {path} HTTP/1.1") return false;
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in lines.Skip(1))
        {
            int i = line.IndexOf(':');
            if (i < 1 || !headers.TryAdd(line[..i], line[(i+1)..].Trim())) return false;
        }
        if (headers.GetValueOrDefault("SID") != sid || headers.GetValueOrDefault("NTS") != "upnp:propchange"
            || !uint.TryParse(headers.GetValueOrDefault("SEQ"), out var seq)
            || !int.TryParse(headers.GetValueOrDefault("Content-Length"), out int size) || size is < 1 or > 65536
            || headers.ContainsKey("Transfer-Encoding")) return false;
        var body = new byte[size];
        int copied = Math.Min(size, used - end - 4);
        Array.Copy(data, end + 4, body, 0, copied);
        await stream.ReadExactlyAsync(body.AsMemory(copied), token);
        await stream.WriteAsync("HTTP/1.1 200 OK\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"u8.ToArray(), token);
        return Notify(seq, Encoding.UTF8.GetString(body));
    }

    private async Task Listen(TcpListener listener, IPAddress ip, string path, string sid,
        TaskCompletionSource ready, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            using var client = await listener.AcceptTcpClientAsync(ct);
            if ((client.Client.RemoteEndPoint as IPEndPoint)?.Address.Equals(ip) != true) continue;
            try
            {
                if (await Receive(client, path, sid, ct) && ready.TrySetResult()) log("Volume and mute notifications active");
            }
            catch (Exception ex) when (ex is IOException or XmlException or OperationCanceledException or SocketException) { }
        }
    }

    // True requests an early replacement after polling detected a lost event.
    internal async Task<bool> RunAsync(DateTime replaceAfter, CancellationToken ct)
    {
        var ip = (await Dns.GetHostAddressesAsync(host, AddressFamily.InterNetwork, ct)).First();
        using var route = new UdpClient(AddressFamily.InterNetwork);
        route.Connect(ip, port);
        var local = ((IPEndPoint)route.Client.LocalEndPoint!).Address;
        using var listener = new TcpListener(local, 0);
        listener.Start(8);
        var path = "/" + Guid.NewGuid().ToString("N");
        using var http = new HttpClient(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false })
            { Timeout = TimeSpan.FromSeconds(4) };
        string? sid = null;
        async Task<int> Subscribe(bool remove, CancellationToken token)
        {
            using var request = new HttpRequestMessage(new HttpMethod(remove ? "UNSUBSCRIBE" : "SUBSCRIBE"),
                $"http://{ip}:{port}/RenderingControl/evt");
            if (sid != null) request.Headers.Add("SID", sid);
            else
            {
                request.Headers.Add("CALLBACK", $"<http://{listener.LocalEndpoint}{path}>");
                request.Headers.Add("NT", "upnp:event");
            }
            if (!remove) request.Headers.Add("TIMEOUT", "Second-300");
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
            response.EnsureSuccessStatusCode();
            if (remove) return 0;
            var id = response.Headers.GetValues("SID").Single();
            if (string.IsNullOrWhiteSpace(id) || sid != null && sid != id) throw new InvalidDataException("Invalid SID");
            sid = id;
            var ttl = response.Headers.TryGetValues("TIMEOUT", out var values) ? values.First() : "";
            return ttl.StartsWith("Second-", StringComparison.OrdinalIgnoreCase) && int.TryParse(ttl[7..], out int seconds)
                ? Math.Clamp(seconds, 1, 300) : 300;
        }
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        Task? listening = null;
        try
        {
            var lifetime = await Subscribe(false, ct);
            var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            listening = Listen(listener, ip, path, sid!, ready, stop.Token);
            var initial = DateTime.UtcNow.AddSeconds(10);
            while (true)
            {
                var renew = DateTime.UtcNow.AddSeconds(lifetime * 0.8);
                while (DateTime.UtcNow < renew)
                {
                    if (listening.IsCompleted) { await listening; ct.ThrowIfCancellationRequested(); }
                    var now = DateTime.UtcNow;
                    if (!ready.Task.IsCompleted && now >= initial) throw new TimeoutException("No initial event");
                    if (now >= replaceAfter && Missing(now)) return true;
                    await Task.Delay(200, ct);
                }
                lifetime = await Subscribe(false, ct);
            }
        }
        finally
        {
            stop.Cancel();
            listener.Stop();
            if (listening != null) try { await listening; } catch (Exception) when (stop.IsCancellationRequested) { }
            if (sid != null)
            {
                using var cleanup = new CancellationTokenSource(900);
                try { await Subscribe(true, cleanup.Token); } catch (Exception) { /* expires automatically */ }
            }
        }
    }
}
