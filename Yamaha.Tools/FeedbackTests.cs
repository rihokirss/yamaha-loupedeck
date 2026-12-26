using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Xml.Linq;
using Yamaha.Core;
using static Tests;

internal static class FeedbackTests
{
    private static string Body(string fields) => new XElement("propertyset", new XElement("property",
        new XElement("LastChange", $"<Event xmlns='urn:test'><InstanceID val='0'>{fields}</InstanceID></Event>"))).ToString();
    private const string Volume = "<Volume channel='Master' val='19'/>";
    private const string Mute = "<Mute channel='Master' val='1'/>";

    internal static async Task Run()
    {
        var events = new RenderingEvents("localhost", (_, _) => { }, _ => { });
        Assert(events.Notify(0, Body(Volume + Mute)), "escaped initial RenderingControl event");
        Assert(!events.Notify(1, Body("<Volume channel='LF' val='5'/><Mute channel='Master' val='2'/>")) &&
            !events.Notify(1, Body(Volume.Replace("19", "101"))), "ignore non-master and invalid values");
        var now = DateTime.UtcNow;
        events.Compare(new(Volume: 12, Muted: false), now);
        Assert(events.Notify(2, Body(Volume)) && !events.Missing(now.AddSeconds(1)) && events.Missing(now.AddSeconds(2)),
            "volume alone cannot clear missing mute after grace period");
        Assert(!events.Notify(2, Body(Mute)) && !events.Notify(1, Body(Mute)) && events.Notify(3, Body(Mute)) &&
            !events.Missing(now.AddSeconds(3)), "ignore old sequence and accept delayed mute");

        using var limit = new CancellationTokenSource(8000);
        var ct = limit.Token;
        using var server = new TcpListener(IPAddress.Loopback, 0);
        server.Start();
        var fake = new FakeTransport();
        using var receiver = new Receiver(new() { Host = "127.0.0.1", SystemId = "TEST" }, fake)
            { EventPort = ((IPEndPoint)server.LocalEndpoint).Port };
        async Task<string> Request(string method)
        {
            using var client = await server.AcceptTcpClientAsync(ct);
            var stream = client.GetStream();
            using var reader = new StreamReader(stream);
            var first = await reader.ReadLineAsync(ct);
            Assert(first == method + " /RenderingControl/evt HTTP/1.1", method + " RenderingControl");
            string url = "";
            while (await reader.ReadLineAsync(ct) is { Length: > 0 } line)
                if (line.StartsWith("CALLBACK:", StringComparison.OrdinalIgnoreCase)) url = line[9..].Trim(' ', '<', '>');
            await stream.WriteAsync("HTTP/1.1 200 OK\r\nSID: uuid:test\r\nTIMEOUT: Second-2\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"u8.ToArray(), ct);
            return url;
        }
        receiver.EnableFeedback(_ => { });
        await receiver.RefreshAsync();
        var callback = await Request("SUBSCRIBE");
        using var http = new HttpClient(new HttpClientHandler { UseProxy = false });
        async Task Send(int seq, string fields)
        {
            using var request = new HttpRequestMessage(new("NOTIFY"), callback) { Content = new StringContent(Body(fields), Encoding.UTF8, "text/xml") };
            request.Headers.Add("SID", "uuid:test");
            request.Headers.Add("NTS", "upnp:propchange");
            request.Headers.Add("SEQ", seq.ToString());
            using var response = await http.SendAsync(request, ct);
            response.EnsureSuccessStatusCode();
        }
        await Send(0, Volume);
        while (receiver.State.Volume != 19) await Task.Delay(10, ct);
        await Send(1, Mute);
        while (!receiver.State.Muted) await Task.Delay(10, ct);
        Assert(receiver.State.Volume == 19 && fake.Writes.Count == 0, "mute preserves volume without commands");
        fake.DuringStatus = async () =>
        {
            await Send(2, Volume.Replace("19", "22"));
            while (receiver.State.Volume != 22) await Task.Delay(10, ct);
        };
        await receiver.RefreshAsync();
        Assert(receiver.State.Volume == 22 && !receiver.State.Muted, "poll preserves a concurrent volume event and still updates mute");
        Assert(await Request("SUBSCRIBE") == "", "renew without a new callback");
        var unsubscribe = Request("UNSUBSCRIBE");
        receiver.Dispose();
        await unsubscribe;
    }
}
