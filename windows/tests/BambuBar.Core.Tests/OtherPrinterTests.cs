using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using BambuBar.Core.Json;
using BambuBar.Core.Model;
using BambuBar.Core.Protocol;
using Phase = BambuBar.Core.Protocol.PrinterConnection.Phase;

namespace BambuBar.Core.Tests;

/// <summary>The Snapmaker U1 and the Anycubic Kobra X: their answers as statuses (the Mac's MoonrakerReportTests and
/// AnycubicCloudTests; shapes from published sources, values made up), and both connections against local stand-ins.</summary>
public class OtherPrinterTests
{
    private static Dictionary<string, object?> Json(string text) => (Dictionary<string, object?>)PlainJson.Parse(text)!;

    // MARK: Snapmaker U1

    private static Dictionary<string, object?> U1(string state, double printed = 600, double bed = 59.8, string message = "") => Json($$$"""
        {"webhooks": {"state": "ready", "state_message": "Printer is ready"},
         "print_stats": {"filename": "parts/Benchy_PLA.gcode", "print_duration": {{{printed.ToString(System.Globalization.CultureInfo.InvariantCulture)}}},
                         "state": "{{{state}}}", "exception": {"id": 523, "index": 1, "code": 3}, "message": "{{{message}}}", "info": {"total_layer": 240, "current_layer": 60}},
         "display_status": {"progress": 0.254, "message": null}, "toolhead": {"extruder": "extruder2"},
         "heater_bed": {"temperature": {{{bed.ToString(System.Globalization.CultureInfo.InvariantCulture)}}}, "target": 60.0},
         "extruder": {"temperature": 31.0, "target": 0.0}, "extruder2": {"temperature": 219.6, "target": 220.0},
         "fan": {"speed": 0.0, "rpm": null}, "fan_generic e2_fan": {"speed": 0.8}, "fan_generic cavity_fan": {"speed": 0.35},
         "temperature_sensor cavity": {"temperature": 34.2}, "led cavity_led": {"color_data": [[0.0, 0.0, 0.0, 1.0]]},
         "machine_state_manager": {"main_state": 1, "action_code": 0},
         "print_task_config": {"filament_exist": [true, false, true, true],
             "filament_type": ["PLA", "NONE", "PETG", "NONE"], "filament_sub_type": ["SnapSpeed", "NONE", "NONE", "NONE"],
             "filament_vendor": ["Snapmaker", "NONE", "NONE", "NONE"], "filament_color_rgba": ["FF0000FF", "FFFFFFFF", "00AE42FF", "FFFFFFFF"]}}
        """);

    [Fact]
    public void U1Printing()
    {
        var s = MoonrakerReport.Status(U1("printing"), metadata: new(2400, 240))!;
        s.FitTo(PrinterModel.SnapmakerU1);
        Assert.Equal(JobState.Printing, s.State);
        Assert.Equal("Benchy_PLA", s.JobName);
        Assert.Equal((25, 60, 240, 30), (s.Progress, s.Layer, s.TotalLayers, s.RemainingMinutes));
        Assert.Equal(new Temperature(219.6, 220), s.Nozzle);
        Assert.Equal((80, 35), (s.PartFan, s.AuxFan));
        Assert.Equal(34.2, s.Chamber);
        Assert.True(s.ChamberLightOn);
        Assert.Empty(s.Issues);
        var unit = Assert.Single(s.Ams);
        Assert.Equal([true, false, true, true], unit.Spools.Select(p => p.IsLoaded));
        Assert.Equal(["1", "2", "3", "4"], unit.Spools.Select(p => p.Label));
        Assert.Equal("PLA SnapSpeed", unit.Spools[0].DisplayName);
        Assert.Equal("00AE42FF", s.ActiveSpool?.Color);
    }

    [Fact]
    public void U1States()
    {
        PrinterStatus Status(string state) => MoonrakerReport.Status(U1(state))!;
        Assert.Equal((JobState.Idle, ""), (Status("standby").State, Status("standby").JobName));
        Assert.Equal(JobState.Paused, Status("paused").State);
        Assert.Equal((JobState.Finished, 100), (Status("complete").State, Status("complete").Progress));
        Assert.True(Status("cancelled").Canceled);
        Assert.Equal((JobState.Failed, false), (Status("error").State, Status("error").Canceled));
        var heating = MoonrakerReport.Status(U1("printing", printed: 0, bed: 30))!;
        Assert.Equal((JobState.Preparing, 2), (heating.State, heating.StageId));
        Assert.Null(MoonrakerReport.Status(Json("""{"print_stats": {}}""")));
        var fault = Assert.Single(MoonrakerReport.Status(U1("paused", message: "Filament tangled"))!.Issues);
        Assert.Equal(("U1_523_1_3", "Filament tangled"), (fault.Id, fault.Message));
        Assert.Equal(30, MoonrakerReport.Remaining(600, 0.25, null));
        Assert.Equal(0, MoonrakerReport.Remaining(5, 0, null));
        Assert.Contains("temperature_sensor%20cavity", MoonrakerReport.QueryPath);
    }

    // MARK: Kobra X

    private static Dictionary<string, object?> Kobra(int busy = 2) => Json($$"""
        {"id": 12345678, "name": "Kobra", "machine_type": 20030, "model": "Anycubic Kobra X", "device_status": 1, "is_printing": {{busy}},
         "parameter": {"curr_hotbed_temp": 59, "curr_nozzle_temp": 214}, "nozzle_diameter": 0.4, "version": {"firmware_version": "2.0.2.2"},
         "multi_color_box": [
           {"id": -1, "temp": 0, "humidity": 90, "loaded_slot": 1, "slots": [
             {"index": 0, "type": "PLA", "color": [255, 0, 0], "status": 5, "edit_status": 1, "consumables_percent": 0},
             {"index": 1, "type": "PETG", "color": [0, 174, 66], "status": 5, "edit_status": 0, "consumables_percent": 62},
             {"index": 2, "type": "", "color": [0, 0, 0], "status": 4, "edit_status": 1}]},
           {"id": 0, "temp": 31, "humidity": 37, "loaded_slot": -1, "slots": [{"index": 0, "type": "PLA", "color": [1, 2, 3], "status": 5, "edit_status": 1}]}]}
        """);

    private static Dictionary<string, object?> Job(int status, int pause = 0, string reason = "0") => Json($$"""
        {"id": 777, "printer_id": 12345678, "gcode_name": "Benchy.gcode", "progress": "41", "remain_time": "52", "print_status": {{status}},
         "pause": {{pause}}, "reason": "{{reason}}", "settings": "{\"curr_layer\": 80, \"total_layers\": 200}"}
        """);

    [Fact]
    public void KobraPrinting()
    {
        var s = AnycubicReport.Status(Kobra(), Job(1), Json("""{"temp": {"target_nozzle_temp": 215, "target_hotbed_temp": 60}, "fan_speed_pct": 70}"""));
        s.FitTo(PrinterModel.AnycubicKobraX);
        Assert.Equal((JobState.Printing, "Benchy"), (s.State, s.JobName));
        Assert.Equal((41, 52, 80, 200), (s.Progress, s.RemainingMinutes, s.Layer, s.TotalLayers));
        Assert.Equal((new Temperature(214, 215), new Temperature(59, 60), 70), (s.Nozzle, s.Bed, s.PartFan));
        Assert.Null(s.ChamberLightOn);
        Assert.Empty(s.Issues);
        Assert.Equal([AmsKind.Rack, AmsKind.Ace], s.Ams.Select(u => u.Kind));
        Assert.Equal([null, 62, null], s.Ams[0].Spools.Select(p => p.Remain));
        Assert.Equal((null, 37), (s.Ams[0].Humidity, s.Ams[1].Humidity));
        Assert.Equal("00AE42FF", s.ActiveSpool?.Color);
        Assert.Equal("ACE", s.Ams[1].Title);
    }

    [Fact]
    public void KobraStates()
    {
        PrinterStatus State(int status, int busy = 2) => AnycubicReport.Status(Kobra(busy), Job(status));
        Assert.Equal(JobState.Idle, AnycubicReport.Status(Kobra(1)).State);
        Assert.Equal((JobState.Finished, 100), (State(2, 1).State, State(2, 1).Progress));
        Assert.Equal((JobState.Preparing, 1), (State(9).State, State(9).StageId));
        Assert.Equal((JobState.Printing, JobState.Idle, JobState.Idle), (State(19).State, State(19, 1).State, State(8).State));
        Assert.True(State(3, 1).Canceled);
        Assert.Equal(JobState.Paused, AnycubicReport.Status(Kobra(), Job(1, pause: 1)).State);
        var failed = AnycubicReport.Status(Kobra(), Job(3, reason: "Nozzle heating failed"));
        Assert.False(failed.Canceled);
        Assert.Equal("Nozzle heating failed", failed.Issues[0].Message);
    }

    [Fact]
    public void LoginTokensAndSignature()
    {
        const string old = "eyJhbGciOiJIUzI1NiJ9.eyJleHAiOjE3MDAwMDAwMDB9.c2ln"; // {"exp":1700000000}
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1_700_000_000), AnycubicCloudClient.Expiry(old));
        Assert.Null(AnycubicCloudClient.Expiry("nonsense"));
        Assert.Equal(old, AnycubicCloudClient.TokenIn($"GET /x?id_token=eyJa.eyJb.c1&y=1 POST ?id_token={old}&z"));
        Assert.Null(AnycubicCloudClient.TokenIn("nothing here"));
        Assert.Equal("36bf59776bb809b463d072f95a77b152", AnycubicCloudClient.Headers("n", 1)["Xx-Signature"]);
        var folder = Directory.CreateTempSubdirectory("bambubar-log");
        try
        {
            Assert.Null(AnycubicCloudClient.TokenFromSlicer(folder.FullName));
            File.WriteAllText(Path.Combine(folder.FullName, "debug_1.log"), $"start\naccessToken = {old}\nend\n");
            Assert.Equal(old, AnycubicCloudClient.TokenFromSlicer(folder.FullName));
            Assert.Null(AnycubicCloudClient.TokenFromSlicer(Path.Combine(folder.FullName, "missing")));
        }
        finally { folder.Delete(true); }
    }

    [Fact]
    public void Identities()
    {
        var u1 = new PrinterConfig { Host = "10.0.0.9", Serial = "U1-ABC", Name = "", ModelCode = "SNAPMAKER-U1" };
        Assert.Equal((true, false, ("10.0.0.9", 7125), "ABC"), (u1.IsMoonraker, u1.IsBambu, u1.Endpoint, u1.DisplaySerial));
        var kobra = new AnycubicCloudClient.Printer(12345678, "").Config;
        Assert.Equal((true, 12345678L, "Anycubic Kobra X"), (kobra.IsAnycubic, kobra.AnycubicId, kobra.FullModelName));
        Assert.Equal(PrinterModel.AnycubicKobraX, PrinterModel.Named("Anycubic Kobra X"));
        Assert.Equal(PrinterShape.BedSlinger, PrinterShapes.FromModel("Anycubic Kobra X"));
        Assert.False(AnycubicReport.IsKobraX(Json("""{"machine_type": 20025, "model": "Anycubic Kobra S1"}""")));
        Assert.Equal("Bambu Lab P2S", new PrinterConfig { Host = "h", Serial = "22E8BJ600000001", Name = "" }.FullModelName);
        Assert.DoesNotContain(PrinterModel.All, m => !m.IsBambu);
    }

    // MARK: Connections

    /// <summary>A web server on loopback that answers with whatever the test says; null drops the connection.</summary>
    private sealed class FakeServer : IDisposable
    {
        private readonly HttpListener _listener = new();
        public int Port { get; }

        public FakeServer(Func<HttpListenerRequest, string, (int Status, object Body)?> answer)
        {
            using (var probe = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0))
            {
                probe.Start();
                Port = ((IPEndPoint)probe.LocalEndpoint).Port;
            }
            _listener.Prefixes.Add($"http://127.0.0.1:{Port}/");
            _listener.Start();
            _ = Task.Run(async () =>
            {
                while (true)
                {
                    HttpListenerContext context;
                    try { context = await _listener.GetContextAsync(); }
                    catch (Exception e) when (e is HttpListenerException or ObjectDisposedException or InvalidOperationException) { return; }
                    var body = await new StreamReader(context.Request.InputStream).ReadToEndAsync();
                    if (answer(context.Request, body) is not { } reply) { context.Response.Abort(); continue; }
                    context.Response.StatusCode = reply.Status;
                    var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(reply.Body));
                    context.Response.ContentLength64 = bytes.Length;
                    await context.Response.OutputStream.WriteAsync(bytes);
                    context.Response.Close();
                }
            });
        }

        public void Dispose() => _listener.Close();
    }

    private static async Task Until(Func<bool> done)
    {
        for (var i = 0; i < 1500 && !done(); i++) await Task.Delay(10, TestContext.Current.CancellationToken);
        Assert.True(done());
    }

    /// <summary>Runs a connection on a context of its own, as the app does on the UI thread.</summary>
    private sealed class Watch<T> : IDisposable where T : PollingLink
    {
        private readonly SerialContext _context = new("OtherPrinterTests");
        public readonly ConcurrentQueue<(string Command, bool Ok)> Acks = new();
        public volatile PrinterStatus? Status;
        public volatile Phase Now = new Phase.Idle();
        public T Link { get; }

        public Watch(Func<T> make)
        {
            Link = _context.Invoke(make);
            Link.OnPhase = p => Now = p;
            Link.OnStatus = s => Status = s;
            Link.OnAck = (command, ok, _) => Acks.Enqueue((command, ok));
        }

        public void Do(Action<T> action) => _context.Send(_ => action(Link), null);
        public void Dispose() { Do(l => l.Dispose()); _context.Dispose(); }
    }

    [Fact]
    public async Task U1OverMoonraker()
    {
        var state = "printing";
        var key = "";
        var light = 1;
        var drop = 0;
        var posts = new ConcurrentQueue<string>();
        using var server = new FakeServer((request, body) =>
        {
            object Ok(object result) => new { result };
            var path = request.Url!.AbsolutePath;
            if (key.Length > 0 && request.Headers["X-Api-Key"] != key) return (401, new { error = new { message = "Unauthorized" } });
            if (request.HttpMethod == "POST")
            {
                posts.Enqueue(path);
                if (path.EndsWith("/pause", StringComparison.Ordinal))
                {
                    if (state == "paused") return (400, new { error = new { message = "Print already paused" } });
                    state = "paused";
                }
                if (path.EndsWith("/script", StringComparison.Ordinal)) light = body.Contains("WHITE=1", StringComparison.Ordinal) ? 1 : 0;
                return (200, Ok("ok"));
            }
            if (path == "/machine/system_info")
                return (200, Ok(new { system_info = new { product_info = new { machine_type = "Snapmaker U1", serial_number = "abc123", device_name = "Shop U1", firmware_version = "1.2", nozzle_diameter = new[] { 0.4, 0.4, 0.4, 0.4 } } } }));
            if (path == "/server/files/metadata") return (200, Ok(new { estimated_time = 2400, layer_count = 240 }));
            if (path != "/printer/objects/query") return (404, new { error = new { message = "nope" } });
            if (Interlocked.CompareExchange(ref drop, 0, 1) == 1) return null;
            return (200, Ok(new { status = new Dictionary<string, object>
            {
                ["print_stats"] = new { filename = "a b.gcode", state, print_duration = 600 }, ["display_status"] = new { progress = .25 },
                ["led cavity_led"] = new { color_data = new[] { new[] { 0, 0, 0, light } } },
            } }));
        });
        var config = await MoonrakerClient.Find($"127.0.0.1:{server.Port}", "", "", TestContext.Current.CancellationToken);
        Assert.Equal(("U1-ABC123", "Shop U1", $"127.0.0.1:{server.Port}"), (config.Serial, config.Name, config.Host));

        using var watch = new Watch<MoonrakerConnection>(() => new MoonrakerConnection());
        watch.Do(l => l.Start(config, ""));
        await Until(() => watch.Status?.State == JobState.Printing);
        Assert.Equal((new Phase.Online(), 30, 240), (watch.Now, watch.Status!.RemainingMinutes, watch.Status.TotalLayers));
        watch.Do(l => l.SetChamberLight(false));
        await Until(() => watch.Status!.ChamberLightOn == false);
        watch.Do(l => l.Pause());
        await Until(() => watch.Status!.State == JobState.Paused);
        watch.Do(l => l.Pause());
        await Until(() => watch.Acks.Count == 3);
        Assert.Equal([("light", true), ("pause", true), ("pause", false)], watch.Acks);
        drop = 1;
        watch.Do(l => l.Refresh());
        await Until(() => drop == 0);
        Assert.IsType<Phase.Online>(watch.Now);

        key = "goodkey";
        watch.Do(l => l.Refresh());
        await Until(() => watch.Now is Phase.Unauthorized);
        watch.Do(l => l.Start(config, "goodkey"));
        await Until(() => watch.Now is Phase.Online);
        // Another U1 at the address is never shown.
        watch.Do(l => l.Start(config with { Serial = "U1-OTHER" }, "goodkey"));
        await Until(() => watch.Now is Phase.Offline);
        var before = posts.Count;
        watch.Do(l => l.StopPrint());
        await Task.Delay(200, TestContext.Current.CancellationToken);
        Assert.Equal(before, posts.Count);
    }

    [Fact]
    public async Task KobraOverTheCloud()
    {
        var session = 1;
        var on = 1;
        var pause = 0;
        var revoked = false;
        var orders = new ConcurrentQueue<string>();
        var logins = 0;
        using var server = new FakeServer((request, body) =>
        {
            (int, object) Data(object? data, string msg = "ok") => (200, new { code = data is null ? 0 : 1, msg, data });
            var path = request.Url!.AbsolutePath;
            if (path == "/v3/public/loginWithAccessToken")
            {
                Interlocked.Increment(ref logins);
                return revoked || !body.Contains("good", StringComparison.Ordinal) ? Data(null, "token invalid") : Data(new { token = $"session{session}" });
            }
            if (revoked || request.Headers["XX-Token"] != $"session{session}") return Data(null, "please log in");
            switch (path)
            {
                case "/user/profile/userInfo": return Data(new { id = 1 });
                case "/work/printer/getPrinters": return Data(new object[] { new { id = 9, name = "S1", model = "Anycubic Kobra S1", machine_type = 20025 }, new { id = 42, name = "Shop Kobra", machine_type = 20030 } });
                case "/v2/printer/info": return Data(new { id = 42, device_status = on, is_printing = 2, parameter = new { curr_hotbed_temp = 60, curr_nozzle_temp = 214 } });
                case "/work/project/getProjects": return Data(new object[] { new { id = 5, printer_id = 9, print_status = 1, pause = 0 }, new { id = 777, printer_id = 42, print_status = 1, pause } });
                case "/v2/project/info": return Data(new { temp = new { target_nozzle_temp = 215, target_hotbed_temp = 60 } });
                case "/work/operation/sendOrder":
                    orders.Enqueue(body);
                    pause = body.Contains("\"order_id\":2", StringComparison.Ordinal) ? 1 : 0;
                    return Data(new { msgid = "m" });
                default: return Data(null, "?");
            }
        });
        var service = new Uri($"http://127.0.0.1:{server.Port}");
        var found = Assert.Single(await new AnycubicCloudClient("good", service).Printers(TestContext.Current.CancellationToken));
        Assert.Equal(("KX-42", "Shop Kobra"), (found.Config.Serial, found.Config.Name));
        var bad = await Assert.ThrowsAsync<LinkException>(() => new AnycubicCloudClient("bad", service).Printers(TestContext.Current.CancellationToken));
        Assert.Equal(LinkException.Kind.Unauthorized, bad.Reason);

        using var watch = new Watch<AnycubicConnection>(() => new AnycubicConnection(service, TimeSpan.FromMilliseconds(100)));
        watch.Do(l => l.Start(found.Config, "good"));
        await Until(() => watch.Status?.State == JobState.Printing);
        Assert.Equal(215, watch.Status!.Nozzle.Target);
        Assert.Equal(2, logins); // One for each token: the connection reuses the first client's session.
        watch.Do(l => l.Pause());
        await Until(() => watch.Status!.State == JobState.Paused);
        Assert.Contains("\"project_id\":777", Assert.Single(orders));
        session = 2;
        await Until(() => logins == 3);
        watch.Status = null;
        await Until(() => watch.Status is not null);
        on = 2;
        await Until(() => watch.Now is Phase.Offline);
        watch.Do(l => l.StopPrint());
        on = 1;
        await Until(() => watch.Now is Phase.Online);
        Assert.Single(orders);
        revoked = true;
        await Until(() => watch.Now is Phase.Unauthorized);
    }
}
