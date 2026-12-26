using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using BambuBar.Core.Json;
using BambuBar.Core.Model;

namespace BambuBar.Core.Protocol;

/// <summary>
/// Turns what a Snapmaker U1 reports through Moonraker (Klipper's web API) into the same <see cref="PrinterStatus"/> a
/// Bambu Lab printer gives. A port of the Mac's MoonrakerReport.swift, whose comments say where the names come from.
/// </summary>
public static class MoonrakerReport
{
    private static readonly string[] Extruders = ["extruder", "extruder1", "extruder2", "extruder3"];
    private static readonly string[] PartFans = ["fan", "fan_generic e1_fan", "fan_generic e2_fan", "fan_generic e3_fan"];

    /// <summary>What each poll asks for. Klipper answers an object it doesn't have with an empty one.</summary>
    private static readonly string[] Objects =
    [
        "webhooks", "print_stats", "display_status", "virtual_sdcard", "toolhead", "heater_bed", "temperature_sensor cavity",
        "fan_generic cavity_fan", "led cavity_led", "print_task_config", "machine_state_manager", .. Extruders, .. PartFans,
    ];

    public static string QueryPath => "/printer/objects/query?" + string.Join("&", Objects.Select(Uri.EscapeDataString));
    public static string MetadataPath(string file) => "/server/files/metadata?filename=" + Uri.EscapeDataString(file);

    /// <summary><c>product_info</c>, which Snapmaker adds to Moonraker's <c>/machine/system_info</c>.</summary>
    public sealed record Product(string MachineType, string SerialNumber, string DeviceName, string? Firmware, IReadOnlyList<double> NozzleDiameters)
    {
        /// <summary>Null for a Klipper printer that isn't Snapmaker's.</summary>
        public static Product? From(Dictionary<string, object?> result)
        {
            var info = Loose.Object(Loose.Object(result.Field("system_info")).Field("product_info"));
            if (info.Field("machine_type") is not string type) return null;
            var firmware = Loose.Text(info.Field("firmware_version"));
            return new Product(type, Loose.Text(info.Field("serial_number")).ToUpperInvariant(), Loose.Text(info.Field("device_name")),
                firmware.Length == 0 ? null : firmware, Loose.List(info.Field("nozzle_diameter")).Select(Loose.Number).OfType<double>().ToList());
        }

        public bool IsU1 => MachineType.Contains("U1", StringComparison.OrdinalIgnoreCase);

        /// <summary>The serial Bambu Bar files the printer under. The prefix keeps it apart from Bambu Lab's serials; a
        /// printer that doesn't know its serial goes by its address.</summary>
        public string Identity(string host) => (PrinterModel.SnapmakerU1.SerialPrefix + (SerialNumber.Length > 0 ? SerialNumber
            : string.Concat(host.Select(c => char.IsLetterOrDigit(c) ? c : '-')))).ToUpperInvariant();
    }

    /// <summary>What the slicer wrote into the file being printed.</summary>
    public sealed record Metadata(double? EstimatedSeconds, int? Layers)
    {
        public static Metadata From(Dictionary<string, object?> result) => new(
            Loose.Number(result.Field("estimated_time")) is > 0 and var t ? t : null,
            Loose.Int(result.Field("layer_count")) is > 0 and var n ? n : null);
    }

    public static string? FileName(Dictionary<string, object?> objects) =>
        Loose.Object(objects.Field("print_stats")).Field("filename") is string { Length: > 0 } file ? file : null;

    /// <summary>Null until Klipper reports a print state (it's still starting).</summary>
    public static PrinterStatus? Status(Dictionary<string, object?> objects, Product? product = null, Metadata? metadata = null)
    {
        Dictionary<string, object?> Section(string name) => Loose.Object(objects.Field(name));
        var stats = Section("print_stats");
        if (stats.Field("state") is not string reported) return null;
        var elapsed = Math.Max(0, Loose.Number(stats.Field("print_duration")) ?? 0);
        // The toolhead in use; the others are parked.
        var active = Math.Max(0, Array.IndexOf(Extruders, Loose.Text(Section("toolhead").Field("extruder"))));
        var s = new PrinterStatus
        {
            State = reported switch
            {
                // Klipper counts print_duration from the first extrusion: zero while the U1 heats and levels.
                "printing" => elapsed < 1 ? JobState.Preparing : JobState.Printing,
                "paused" => JobState.Paused,
                "complete" => JobState.Finished,
                "cancelled" or "error" => JobState.Failed,
                _ => JobState.Idle,
            },
            Canceled = reported == "cancelled",
            Nozzle = Heater(Section(Extruders[active])),
            Bed = Heater(Section("heater_bed")),
            Chamber = Loose.Number(Section("temperature_sensor cavity").Field("temperature")),
            PartFan = Percent(Section(PartFans[active]).Field("speed")),
            AuxFan = Percent(Section("fan_generic cavity_fan").Field("speed")),
            Firmware = product?.Firmware,
        };
        // One white LED: [[red, green, blue, white]].
        if (Loose.List(Section("led cavity_led").Field("color_data")).FirstOrDefault() is List<object?> color)
            s.ChamberLightOn = color.Any(c => Loose.Number(c) > 0);
        if (product is not null && active < product.NozzleDiameters.Count) s.NozzleDiameter = product.NozzleDiameters[active];

        if (s.State != JobState.Idle)
        {
            s.JobName = Loose.JobName(FileName(objects) ?? "");
            var done = Math.Clamp(Loose.Number(Section("display_status").Field("progress")) ?? Loose.Number(Section("virtual_sdcard").Field("progress")) ?? 0, 0, 1);
            s.Progress = s.State == JobState.Finished ? 100 : Math.Min(99, (int)(done * 100));
            var info = Loose.Object(stats.Field("info"));
            s.Layer = Loose.Int(info.Field("current_layer")) ?? 0;
            s.TotalLayers = Loose.Int(info.Field("total_layer")) ?? metadata?.Layers ?? 0;
            if (s.State.IsActive()) s.RemainingMinutes = Remaining(elapsed, done, metadata?.EstimatedSeconds);
        }
        if (s.State is JobState.Preparing or JobState.Printing)
        {
            s.StageId = Stage(Loose.Int(Section("machine_state_manager").Field("action_code")));
            // No step named: say what it's waiting for.
            if (s.StageId is null && s.State == JobState.Preparing)
                s.StageId = s.Bed.Target - s.Bed.Current > 3 ? 2 : s.Nozzle.Target - s.Nozzle.Current > 5 ? 7 : null;
        }

        var spools = Spools(Section("print_task_config"));
        if (spools.Count > 0)
        {
            s.Ams = [new AmsUnit { Id = 0, Kind = AmsKind.Toolheads, Spools = spools }];
            s.ActiveSpoolId = Spool.ToolheadBase + active;
        }
        s.Issues = Issues(Section("webhooks"), stats, s.State);
        return s;
    }

    /// <summary>Minutes left: the slicer's estimate less the time printed, or, without one or once it has run out, the
    /// pace so far.</summary>
    public static int Remaining(double elapsed, double done, double? estimate)
    {
        var seconds = estimate is { } e && e > elapsed ? e - elapsed : done > 0.01 && elapsed > 0 ? elapsed / done - elapsed : 0;
        return seconds > 0 ? Math.Max(1, (int)Math.Round(seconds / 60, MidpointRounding.AwayFromZero)) : 0;
    }

    /// <summary>Snapmaker's action codes as the stages Bambu Bar already has words for.</summary>
    private static int? Stage(int? action) => action switch
    {
        1 => 13, 2 or 136 => 11, 131 or 132 => 4, 133 => 24, 135 => 22, 200 => 14, 256 or 258 => 1, 257 => 2,
        >= 320 and <= 323 => 8, 384 => 3, _ => null,
    };

    private static List<Spool> Spools(Dictionary<string, object?> config)
    {
        string Text(string key, int i)
        {
            var list = Loose.List(config.Field(key));
            return i < list.Count && list[i] is string s && !s.Equals("NONE", StringComparison.OrdinalIgnoreCase) ? s : "";
        }
        return Loose.List(config.Field("filament_exist")).Take(Extruders.Length).Select((loaded, i) =>
        {
            var material = Text("filament_type", i);
            var vendor = Text("filament_vendor", i);
            var color = Text("filament_color_rgba", i).ToUpperInvariant();
            color = color.Length switch { 8 => color, 6 => color + "FF", _ => "FFFFFFFF" };
            var name = string.Join(" ", new[] { material, Text("filament_sub_type", i) }.Where(t => t.Length > 0));
            return new Spool
            {
                Id = Spool.ToolheadBase + i, Slot = i, Material = material, Name = name.Length == 0 ? Loc.T("Filament") : name,
                Color = color, Colors = [color], IsLoaded = Cast.AsBool(loaded) == true, Brand = vendor.Length == 0 ? null : vendor,
            };
        }).ToList();
    }

    private static List<PrinterIssue> Issues(Dictionary<string, object?> host, Dictionary<string, object?> stats, JobState state)
    {
        var found = new List<PrinterIssue>();
        if (host.Field("state") is "shutdown" or "error")
        {
            var message = FirstLine(host.Field("state_message"));
            found.Add(new PrinterIssue
            {
                Id = "KLIPPER_" + Loose.Text(host.Field("state")).ToUpperInvariant(), Severity = IssueSeverity.Fatal,
                Message = message.Length == 0 ? Loc.T("Klipper has stopped on the printer.") : message,
            });
        }
        var fault = FirstLine(stats.Field("message"));
        if (fault.Length > 0 && (state == JobState.Paused || stats.Field("state") is "error"))
        {
            // Snapmaker numbers its faults: module, index, code.
            var numbers = Loose.Object(stats.Field("exception"));
            var code = string.Join("_", new[] { "id", "index", "code" }.Select(k => Loose.Int(numbers.Field(k))).OfType<int>());
            found.Add(new PrinterIssue
            {
                Id = code.Length == 0 ? "KLIPPER_PRINT" : "U1_" + code, Message = fault,
                Severity = state == JobState.Failed ? IssueSeverity.Fatal : IssueSeverity.Serious,
            });
        }
        return found;
    }

    private static int? Percent(object? value) =>
        Loose.Number(value) is { } d ? (int)Math.Round(Math.Clamp(d, 0, 1) * 100, MidpointRounding.AwayFromZero) : null;

    private static Temperature Heater(Dictionary<string, object?> heater) =>
        new(Loose.Number(heater.Field("temperature")) ?? 0, Loose.Number(heater.Field("target")) ?? 0);

    private static string FirstLine(object? value) =>
        Loose.Text(value).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault() ?? "";
}

/// <summary>Moonraker at one address: plain HTTP on the local network.</summary>
public sealed class MoonrakerClient(string host, int port, string apiKey)
{
    public const int DefaultPort = 7125;

    // Never through a proxy: the printer is on this network.
    private static readonly HttpClient Http = new(new SocketsHttpHandler
    {
        UseCookies = false, UseProxy = false, AllowAutoRedirect = false, ConnectTimeout = TimeSpan.FromSeconds(8),
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
    }) { Timeout = Timeout.InfiniteTimeSpan };

    /// <summary>Sends a request and returns the <c>result</c> Moonraker wraps its answers in.</summary>
    public async Task<object?> Request(HttpMethod method, string path, object? body = null, TimeSpan? timeout = null, CancellationToken cancellation = default)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        limit.CancelAfter(timeout ?? TimeSpan.FromSeconds(10));
        if (!Uri.TryCreate($"http://{host}:{port}{path}", UriKind.Absolute, out var url)) throw NotU1();
        using var request = new HttpRequestMessage(method, url);
        if (apiKey.Length > 0) request.Headers.TryAddWithoutValidation("X-Api-Key", apiKey);
        if (method == HttpMethod.Post) request.Content = new StringContent(body is null ? "" : JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
        int status;
        Dictionary<string, object?>? json;
        try
        {
            using var response = await Http.SendAsync(request, limit.Token);
            status = (int)response.StatusCode;
            json = PlainJson.ParseObject(await response.Content.ReadAsByteArrayAsync(limit.Token));
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
        {
            throw new LinkException(LinkException.Kind.TimedOut, Loc.T("The printer didn't answer."));
        }
        catch (Exception e) when (e is HttpRequestException or IOException)
        {
            var socket = (e.InnerException as SocketException ?? e.InnerException?.InnerException as SocketException)?.SocketErrorCode;
            throw new LinkException(LinkException.Kind.Unreachable, socket is { } code ? MqttClient.Describe(code, e.Message) : e.Message);
        }
        if (status is 401 or 403) throw new LinkException(LinkException.Kind.Unauthorized, Loc.T("The printer asks for a Moonraker API key."));
        if (status == 503) throw NotReady();
        if (status != 200)
        {
            var text = Loose.Text(Loose.Object(json?.Field("error")).Field("message"));
            throw new LinkException(LinkException.Kind.Refused, text.Length == 0 ? $"HTTP {status}" : text, status);
        }
        return json is not null && json.TryGetValue("result", out var result) ? result : throw NotU1();
    }

    internal static LinkException NotReady() => new(LinkException.Kind.Refused, Loc.T("Klipper isn't ready on the printer."), 503);
    internal static LinkException NotU1() => new(LinkException.Kind.Refused, Loc.T("That address didn't answer as a Snapmaker U1."));

    public async Task<MoonrakerReport.Product> Product(CancellationToken cancellation = default) =>
        MoonrakerReport.Product.From(Loose.Object(await Request(HttpMethod.Get, "/machine/system_info", cancellation: cancellation))) is { IsU1: true } product
            ? product : throw NotU1();

    /// <summary>The U1 at a typed address, ready to add. Tries Moonraker's own port, then the web interface's, which passes
    /// requests on. Throws <see cref="LinkException"/> when there is none.</summary>
    public static async Task<PrinterConfig> Find(string address, string name, string apiKey, CancellationToken cancellation = default)
    {
        var typed = new PrinterConfig { Host = address, Serial = "", Name = "", ModelCode = PrinterModel.SnapmakerU1.Code }.Endpoint;
        LinkException? first = null;
        foreach (var port in address.Contains(':') ? [typed.Port] : new[] { DefaultPort, 80 })
        {
            try
            {
                var product = await new MoonrakerClient(typed.Host, port, apiKey).Product(cancellation);
                var host = port == DefaultPort ? typed.Host : $"{typed.Host}:{port}";
                return new PrinterConfig
                {
                    Host = host, Serial = product.Identity(host), ModelCode = PrinterModel.SnapmakerU1.Code,
                    Name = name.Length > 0 ? name : product.DeviceName.Length > 0 ? product.DeviceName : PrinterModel.SnapmakerU1.Name,
                };
            }
            catch (LinkException e)
            {
                if (e.Reason == LinkException.Kind.Unauthorized) throw;
                first ??= e;
            }
        }
        throw first ?? NotU1();
    }
}

/// <summary>Watches a Snapmaker U1 by asking its Moonraker every few seconds, and backs off while it can't be reached.</summary>
public sealed class MoonrakerConnection : PollingLink
{
    private static readonly double[] Backoff = [2, 4, 8, 15, 30];
    private MoonrakerClient? _client;
    private MoonrakerReport.Product? _product;
    private (string File, MoonrakerReport.Metadata? Value)? _metadata;
    private PrinterStatus? _last;

    protected override bool Prepare(PrinterConfig config, string accessCode)
    {
        _client = new MoonrakerClient(config.Endpoint.Host, config.Endpoint.Port, accessCode);
        return true;
    }

    protected override void Reset()
    {
        _client = null;
        _product = null;
        _metadata = null;
        _last = null;
    }

    public override void Pause() => Post("pause", "/printer/print/pause");
    public override void Resume() => Post("resume", "/printer/print/resume");
    public override void StopPrint() => Post("stop", "/printer/print/cancel");
    public override void SetChamberLight(bool on) => Post("light", "/printer/gcode/script",
        new Dictionary<string, string> { ["script"] = $"SET_LED LED=cavity_led WHITE={(on ? 1 : 0)} SYNC=0" });

    /// <summary>Moonraker answers once the printer has carried the command out, which takes a while for a pause or a stop.</summary>
    private void Post(string name, string path, object? body = null)
    {
        if (_client is { } client) Command(name, () => client.Request(HttpMethod.Post, path, body, TimeSpan.FromSeconds(120)), TimeSpan.Zero);
    }

    protected override async Task<TimeSpan?> Ask(CancellationToken cancellation)
    {
        if (_client is not { } client || Config is not { } config) return null;
        try
        {
            var product = _product;
            if (product is null)
            {
                product = await client.Product(cancellation);
                // The router may have handed this address to another U1: never show, or stop, the wrong printer.
                if (product.SerialNumber.Length > 0 && product.Identity(config.Host) != config.Serial)
                    throw new LinkException(LinkException.Kind.Unreachable, Loc.T("Another printer answered at this address."));
            }
            var result = Loose.Object(await client.Request(HttpMethod.Get, MoonrakerReport.QueryPath, cancellation: cancellation));
            if (Cast.Dict(result.Field("status")) is not { } objects) throw MoonrakerClient.NotU1();
            var file = MoonrakerReport.FileName(objects);
            if (file is not null && _metadata?.File != file)
            {
                // Not every file has metadata; asked for once, it isn't worth failing over.
                MoonrakerReport.Metadata? found = null;
                try { found = MoonrakerReport.Metadata.From(Loose.Object(await client.Request(HttpMethod.Get, MoonrakerReport.MetadataPath(file), cancellation: cancellation))); }
                catch (LinkException) { }
                cancellation.ThrowIfCancellationRequested();
                _metadata = (file, found);
            }
            cancellation.ThrowIfCancellationRequested();
            var status = MoonrakerReport.Status(objects, product, file is null ? null : _metadata?.Value) ?? throw MoonrakerClient.NotReady();
            _product = product;
            // Keep the time the remaining minutes were measured at, so the finish time doesn't drift between reports.
            if (_last is { } last && last.RemainingMinutes == status.RemainingMinutes && last.Progress == status.Progress && last.State == status.State)
                status.UpdatedAt = last.UpdatedAt;
            _last = status;
            Heard(status);
            return TimeSpan.FromSeconds(status.State.IsActive() ? 2 : 5);
        }
        catch (LinkException e)
        {
            cancellation.ThrowIfCancellationRequested();
            Failures++;
            if (e.Reason == LinkException.Kind.Unauthorized)
            {
                // A missing key won't turn up by itself; wait for the person to enter it.
                SetPhase(new PrinterConnection.Phase.Unauthorized());
                return null;
            }
            // A single lost round doesn't take the printer offline.
            if (CurrentPhase is PrinterConnection.Phase.Online && Failures < 3) return TimeSpan.FromSeconds(2);
            // Whoever answers next has to say who it is again.
            _product = null;
            SetPhase(new PrinterConnection.Phase.Offline(e.Message));
            return TimeSpan.FromSeconds(Backoff[Math.Min(Failures - 1, Backoff.Length - 1)]);
        }
    }
}
