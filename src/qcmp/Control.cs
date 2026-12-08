using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace Qcmp;

/// <summary>
/// Line-delimited JSON control server on 127.0.0.1 for the test harness.
/// Each request is one JSON object with a "cmd" field; the handler runs on the game's main thread.
/// </summary>
internal sealed class Control
{
    private readonly TcpListener _listener;
    private readonly ConcurrentQueue<(JsonElement req, TaskCompletionSource<string> done)> _queue = new();
    private readonly Func<JsonElement, Utf8JsonWriter, bool> _handler;

    public Control(int port, Func<JsonElement, Utf8JsonWriter, bool> handler)
    {
        _handler = handler;
        _listener = new TcpListener(IPAddress.Loopback, port);
        _listener.Start();
        new Thread(AcceptLoop) { IsBackground = true, Name = "qcmp-control" }.Start();
        Log.Info($"control: listening on 127.0.0.1:{port}");
    }

    private void AcceptLoop()
    {
        while (true)
        {
            try
            {
                var client = _listener.AcceptTcpClient();
                new Thread(() => Serve(client)) { IsBackground = true, Name = "qcmp-control-conn" }.Start();
            }
            catch (Exception e) { Log.Error("control accept", e); Thread.Sleep(500); }
        }
    }

    private void Serve(TcpClient client)
    {
        using var _ = client;
        using var stream = client.GetStream();
        using var reader = new StreamReader(stream, new UTF8Encoding(false));
        using var writer = new StreamWriter(stream, new UTF8Encoding(false)) { AutoFlush = true, NewLine = "\n" };
        string? line;
        while ((line = reader.ReadLine()) != null)
        {
            if (line.Trim().Length == 0) continue;
            string reply;
            try
            {
                using var doc = JsonDocument.Parse(line);
                var req = doc.RootElement.Clone();
                var cmd = req.TryGetProperty("cmd", out var c) ? c.GetString() : null;
                if (cmd == "ping") reply = "{\"ok\":true,\"pong\":true}";
                else
                {
                    var tcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
                    _queue.Enqueue((req, tcs));
                    var timeout = req.TryGetProperty("timeout_ms", out var t) ? t.GetInt32() : 5000;
                    reply = tcs.Task.Wait(timeout) ? tcs.Task.Result : "{\"ok\":false,\"error\":\"main thread did not respond (loading?)\"}";
                }
            }
            catch (Exception e)
            {
                reply = JsonSerializerLite.Error(e.Message);
            }
            writer.WriteLine(reply);
        }
    }

    /// <summary>Main thread: run queued requests.</summary>
    public void Pump()
    {
        int budget = 16;
        while (budget-- > 0 && _queue.TryDequeue(out var item))
        {
            try
            {
                var buf = new MemoryStream();
                using (var w = new Utf8JsonWriter(buf))
                {
                    w.WriteStartObject();
                    var ok = _handler(item.req, w);
                    w.WriteBoolean("ok", ok);
                    w.WriteEndObject();
                }
                item.done.TrySetResult(Encoding.UTF8.GetString(buf.ToArray()));
            }
            catch (Exception e)
            {
                item.done.TrySetResult(JsonSerializerLite.Error(e.Message));
            }
        }
    }
}

internal static class JsonSerializerLite
{
    public static string Error(string message)
    {
        var buf = new MemoryStream();
        using (var w = new Utf8JsonWriter(buf))
        {
            w.WriteStartObject();
            w.WriteBoolean("ok", false);
            w.WriteString("error", message);
            w.WriteEndObject();
        }
        return Encoding.UTF8.GetString(buf.ToArray());
    }

    public static void WriteVec(this Utf8JsonWriter w, string name, Vec3 v)
    {
        w.WriteStartArray(name);
        w.WriteNumberValue(Math.Round(v.X, 3));
        w.WriteNumberValue(Math.Round(v.Y, 3));
        w.WriteNumberValue(Math.Round(v.Z, 3));
        w.WriteEndArray();
    }

    public static Vec3 ReadVec(this JsonElement e) =>
        new(e[0].GetSingle(), e[1].GetSingle(), e[2].GetSingle());
}
