using System;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace DroverSwitch.Services;

/// <summary>
/// DroverSwitch.exe, запущенный браузером как хост Native Messaging (без окна и трея, WPF не грузится).
/// Кадры браузера: uint32 длина (LE) + JSON <c>{"id", "type", ...}</c>. Хост отвечает сам на hostPing/launch/subscribe,
/// остальное передаёт запущенному DroverSwitch: POST http://127.0.0.1:&lt;порт&gt;/xswift/api/nm с токеном из nm.json.
/// После subscribe держит у DroverSwitch «долгий» запрос wait и сразу пересылает расширению отправку прокси
/// (<c>{"type":"offer","seq","proxies":[{label,url,active}]}</c>). DroverSwitch закрылся — шлёт <c>{"type":"gone"}</c> и выходит.
/// </summary>
public static class NativeHost
{
    private static readonly HttpClient Http = new(new SocketsHttpHandler { UseProxy = false, ConnectTimeout = TimeSpan.FromSeconds(2) })
    { Timeout = Timeout.InfiniteTimeSpan };
    private static readonly object WriteLock = new();
    private static Stream _out = Stream.Null;
    private static string _origin = "";
    private static int _subscribed;
    private static volatile bool _autoSync;

    public static int Run(string[] args)
    {
        _origin = args[0].StartsWith("chrome-extension://", StringComparison.Ordinal) ? args[0].TrimEnd('/') : "moz:" + args[1];
        _out = Console.OpenStandardOutput();
        using var input = Console.OpenStandardInput();
        var len = new byte[4];
        while (true)
        {
            if (!ReadExact(input, len)) break;
            var n = BitConverter.ToInt32(len, 0);
            if (n <= 0 || n > 1 << 20) break;   // поток рассинхронизирован
            var buf = new byte[n];
            if (!ReadExact(input, buf)) break;
            JsonObject? msg = null;
            try { msg = JsonNode.Parse(buf) as JsonObject; } catch { }
            if (msg is null) continue;
            _ = Task.Run(() => HandleAsync(msg));
        }
        return 0; // браузер закрыл порт
    }

    private static async Task HandleAsync(JsonObject msg)
    {
        var id = msg["id"]?.DeepClone();
        var type = msg["type"]?.GetValue<string>() ?? "";
        JsonObject reply;
        try
        {
            reply = type switch
            {
                "hostPing" => new JsonObject { ["ok"] = true, ["host"] = XSwiftLink.Version },
                "launch" => await LaunchAsync(),
                "subscribe" => Subscribe(msg),
                _ => await ForwardAsync(msg, TimeSpan.FromSeconds(20)),
            };
        }
        catch (Exception e) { reply = Error("host_error", e.Message); }
        reply["id"] = id;
        Send(reply);
    }

    private static JsonObject Subscribe(JsonObject msg)
    {
        _autoSync = msg["autoSync"] is JsonValue v && v.TryGetValue<bool>(out var on) && on;
        if (Interlocked.Exchange(ref _subscribed, 1) == 0)
            _ = Task.Run(WaitLoopAsync);
        return new JsonObject { ["ok"] = true };
    }

    // Ждём отправки «Передать прокси» и сразу пересылаем её расширению.
    private static async Task WaitLoopAsync()
    {
        long after = -1;
        var haveRev = "";
        while (true)
        {
            var r = await ForwardAsync(new JsonObject { ["type"] = "wait", ["after"] = after, ["autoSync"] = _autoSync, ["haveRev"] = haveRev },
                TimeSpan.FromSeconds(80));
            if (r["ok"]?.GetValue<bool>() != true)
            {
                Send(new JsonObject { ["type"] = "gone" });
                Environment.Exit(0);
            }
            var seq = r["seq"]?.GetValue<long>() ?? after;
            if (r["proxies"] is JsonArray list && list.Count > 0)
            {
                var auto = r["auto"] is JsonValue a && a.TryGetValue<bool>(out var isAuto) && isAuto;
                var o = new JsonObject { ["type"] = "offer", ["seq"] = seq, ["proxies"] = list.DeepClone() };
                if (auto)
                {
                    haveRev = r["rev"]?.GetValue<string>() ?? "";
                    o["auto"] = true;
                    o["rev"] = haveRev;
                }
                Send(o);
            }
            after = seq;
        }
    }

    // Запускает DroverSwitch (через explorer — вне задания браузера, чтобы он жил после закрытия порта) и ждёт его.
    private static async Task<JsonObject> LaunchAsync()
    {
        var st = await ForwardAsync(new JsonObject { ["type"] = "status" }, TimeSpan.FromSeconds(5));
        if (st["ok"]?.GetValue<bool>() == true) return st;
        var exe = Environment.ProcessPath;
        if (exe is null) return Error("app_unreachable", "no exe path");
        Process.Start(new ProcessStartInfo("explorer.exe", "\"" + exe + "\"") { UseShellExecute = false, CreateNoWindow = true });
        for (var i = 0; i < 70; i++)   // первый запуск после установки бывает долгим (проверка антивирусом)
        {
            await Task.Delay(500);
            st = await ForwardAsync(new JsonObject { ["type"] = "status" }, TimeSpan.FromSeconds(3));
            if (st["ok"]?.GetValue<bool>() == true) return st;
        }
        return Error("app_unreachable", "DroverSwitch did not start in 35 s");
    }

    private static async Task<JsonObject> ForwardAsync(JsonObject msg, TimeSpan timeout)
    {
        int port; string token;
        try
        {
            var ipc = JsonNode.Parse(File.ReadAllText(NativeMessaging.IpcFile))!;
            port = ipc["port"]!.GetValue<int>();
            token = ipc["token"]!.GetValue<string>();
        }
        catch { return Error("app_not_running", "DroverSwitch is not running"); }

        var body = msg.DeepClone().AsObject();
        body.Remove("id");
        using var req = new HttpRequestMessage(HttpMethod.Post, $"http://127.0.0.1:{port}/xswift/api/nm")
        { Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json") };
        req.Headers.Add("X-Drover-Nm", token);
        req.Headers.Add("X-Drover-Origin", _origin);
        using var cts = new CancellationTokenSource(timeout);
        try
        {
            using var resp = await Http.SendAsync(req, cts.Token);
            var text = await resp.Content.ReadAsStringAsync(cts.Token);
            if (JsonNode.Parse(text) is JsonObject o)
            {
                if (!resp.IsSuccessStatusCode && o["ok"] is null) o["ok"] = false;
                return o;
            }
            return Error("bad_reply", "not JSON");
        }
        catch (OperationCanceledException) { return Error("timeout", "DroverSwitch did not answer"); }
        catch { return Error("app_not_running", "DroverSwitch is not running"); }
    }

    private static JsonObject Error(string code, string message) =>
        new() { ["ok"] = false, ["error"] = new JsonObject { ["code"] = code, ["message"] = message } };

    private static void Send(JsonObject o)
    {
        var b = Encoding.UTF8.GetBytes(o.ToJsonString());
        lock (WriteLock)
        {
            try
            {
                _out.Write(BitConverter.GetBytes(b.Length));
                _out.Write(b);
                _out.Flush();
            }
            catch { Environment.Exit(0); } // браузер ушёл
        }
    }

    private static bool ReadExact(Stream s, byte[] buf)
    {
        var got = 0;
        while (got < buf.Length)
        {
            int r;
            try { r = s.Read(buf, got, buf.Length - got); } catch { return false; }
            if (r <= 0) return false;
            got += r;
        }
        return true;
    }
}
