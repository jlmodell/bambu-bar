using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using BambuBar.Core.Json;
using BambuBar.Core.Model;

namespace BambuBar.Core.Protocol;

/// <summary>
/// The Anycubic account a Kobra X belongs to, through the web service Anycubic's own slicer and app use, so the printer
/// can stay out of LAN mode. Undocumented; a port of the Mac's AnycubicCloud.swift, whose comments say what it rests on.
/// </summary>
public sealed partial class AnycubicCloudClient(string accessToken, Uri? service = null)
{
    private static readonly Uri Service = new("https://cloud-universe.anycubic.com/p/p/workbench/api");
    /// <summary>How Anycubic Slicer Next introduces itself: the same for everyone, and published. These identify the
    /// slicer, not a person or an account.</summary>
    private const string AppId = "f9b3528877c94d5c9c5af32245db46ef", AppKey = "0cf75926606049a3937f56b0373b99fb", Version = "V3.0.0";

    private static readonly HttpClient Http = new(new SocketsHttpHandler
    {
        UseCookies = false, AllowAutoRedirect = false, PooledConnectionLifetime = TimeSpan.FromMinutes(10),
    }) { Timeout = Timeout.InfiniteTimeSpan };

    /// <summary>Session tokens by login, shared by an account's printers: Anycubic refuses logins that follow each other
    /// closely.</summary>
    private static readonly ConcurrentDictionary<string, Lazy<Task<string>>> Logins = new(StringComparer.Ordinal);

    private readonly string _base = (service ?? Service).ToString().TrimEnd('/');

    public sealed record Printer(long Id, string Name)
    {
        /// <summary>A Kobra X has no address here, only its maker's cloud.</summary>
        public PrinterConfig Config => new()
        {
            Host = "Anycubic Cloud", Serial = PrinterModel.AnycubicKobraX.SerialPrefix + Id.ToString(CultureInfo.InvariantCulture),
            Name = Name.Length == 0 ? PrinterModel.AnycubicKobraX.Name : Name, ModelCode = PrinterModel.AnycubicKobraX.Code,
        };
    }

    public enum Order { Pause = 2, Resume = 3, Stop = 4 }

    /// <summary>The account's Kobra X printers.</summary>
    public async Task<List<Printer>> Printers(CancellationToken cancellation = default) =>
        Loose.List(await Get("/work/printer/getPrinters", cancellation: cancellation)).Select(Loose.Object)
            .Where(AnycubicReport.IsKobraX).Where(p => Loose.Long(p.Field("id")) is not null)
            .Select(p => new Printer(Loose.Long(p.Field("id"))!.Value, Loose.Text(p.Field("name")))).ToList();

    public async Task<Dictionary<string, object?>> Info(long printer, CancellationToken cancellation) =>
        Cast.Dict(await Get("/v2/printer/info", $"?id={printer}", cancellation: cancellation)) ?? throw Refused("");

    /// <summary>The printer's newest job, with the settings only its own page has. Null when it hasn't printed yet.</summary>
    public async Task<(Dictionary<string, object?> Job, Dictionary<string, object?>? Details)?> LatestJob(long printer, CancellationToken cancellation)
    {
        var jobs = Loose.List(await Get("/work/project/getProjects", "?limit=50&page=1", emptyIsFine: true, cancellation));
        if (jobs.OfType<Dictionary<string, object?>>().FirstOrDefault(j => Loose.Long(j.Field("printer_id")) == printer) is not { } job) return null;
        if (Loose.Long(job.Field("id")) is not { } id || !AnycubicReport.IsActive(job)) return (job, null);
        // Target temperatures and the fan; the job is worth showing without them.
        try { return (job, Cast.Dict(await Get("/v2/project/info", $"?id={id}", cancellation: cancellation))); }
        catch (LinkException) { return (job, null); }
    }

    /// <summary>Sent once and never repeated: a second stop could reach the next job.</summary>
    public async Task Send(Order order, long printer, long job)
    {
        var body = new Dictionary<string, object?>
        {
            ["order_id"] = (int)order, ["printer_id"] = printer, ["project_id"] = job, ["data"] = null, ["ams_info"] = null, ["settings"] = null,
        };
        var answer = await Call(HttpMethod.Post, "/work/operation/sendOrder", body, await Token(default), default);
        if (answer.Field("data") is null) throw Refused(Loose.Text(answer.Field("msg")));
    }

    private async Task<object?> Get(string path, string query = "", bool emptyIsFine = false, CancellationToken cancellation = default)
    {
        for (var attempt = 0; ; attempt++)
        {
            var token = await Token(cancellation);
            var answer = await Call(HttpMethod.Get, path + query, null, token, cancellation);
            if (answer.Field("data") is { } data) return data;
            // No data: either there is none, or the session ended. The account page tells which.
            var account = await Call(HttpMethod.Get, "/user/profile/userInfo", null, token, cancellation);
            if (account.Field("data") is not null) return emptyIsFine ? null : throw Refused(Loose.Text(answer.Field("msg")));
            var reason = Loose.Text(account.Field("msg"));
            if (IsPassing(reason) || attempt > 0) throw Refused(reason);
            if (Logins.TryGetValue(accessToken, out var login) && login.IsValueCreated && login.Value.IsCompletedSuccessfully && login.Value.Result == token)
                Logins.TryRemove(new(accessToken, login));
        }
    }

    private async Task<string> Token(CancellationToken cancellation)
    {
        var login = Logins.GetOrAdd(accessToken, _ => new(LogIn));
        try { return await login.Value.WaitAsync(cancellation); }
        catch (LinkException)
        {
            Logins.TryRemove(new(accessToken, login));
            throw;
        }
    }

    /// <summary>Trades the slicer's login for the session token the other calls want.</summary>
    private async Task<string> LogIn()
    {
        if (Expiry(accessToken) is { } expiry && expiry < DateTimeOffset.UtcNow) throw Rejected();
        var answer = await Call(HttpMethod.Post, "/v3/public/loginWithAccessToken",
            new Dictionary<string, object?> { ["device_type"] = "pcf", ["access_token"] = accessToken }, null, default).ConfigureAwait(false);
        if (Loose.Object(answer.Field("data")).Field("token") is string { Length: > 0 } token) return token;
        var reason = Loose.Text(answer.Field("msg"));
        throw IsPassing(reason) ? Refused(reason) : Rejected();
    }

    private static LinkException Rejected() => new(LinkException.Kind.Unauthorized, Loc.T("Anycubic didn't accept the login token. It may have expired."));
    private static LinkException Refused(string reason) => new(LinkException.Kind.Refused, reason.Length == 0
        ? Loc.T("Anycubic's cloud returned an error.") : Loc.F("Anycubic's cloud answered: %@", reason));
    private static LinkException Unreachable() => new(LinkException.Kind.Unreachable, Loc.T("Anycubic's cloud can't be reached."));

    /// <summary>Maintenance and rate limits, which say nothing about the login.</summary>
    private static bool IsPassing(string reason) => reason.Equals("request error", StringComparison.OrdinalIgnoreCase)
        || reason.Contains("frequent", StringComparison.OrdinalIgnoreCase) || reason.Contains("maintenance", StringComparison.OrdinalIgnoreCase);

    private async Task<Dictionary<string, object?>> Call(HttpMethod method, string path, object? body, string? token, CancellationToken cancellation)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        limit.CancelAfter(TimeSpan.FromSeconds(30));
        using var request = new HttpRequestMessage(method, _base + path);
        foreach (var (name, value) in Headers(Guid.NewGuid().ToString(), DateTimeOffset.UtcNow.ToUnixTimeMilliseconds())) request.Headers.TryAddWithoutValidation(name, value);
        if (token is not null) request.Headers.TryAddWithoutValidation("XX-Token", token);
        if (body is not null) request.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
        try
        {
            using var response = await Http.SendAsync(request, limit.Token).ConfigureAwait(false);
            return PlainJson.ParseObject(await response.Content.ReadAsByteArrayAsync(limit.Token).ConfigureAwait(false)) ?? throw Unreachable();
        }
        catch (Exception e) when (e is HttpRequestException or IOException || (e is OperationCanceledException && !cancellation.IsCancellationRequested))
        {
            throw Unreachable();
        }
    }

    /// <summary>Every call is signed with the time and a one-off number.</summary>
    internal static Dictionary<string, string> Headers(string nonce, long milliseconds)
    {
        var time = milliseconds.ToString(CultureInfo.InvariantCulture);
        return new()
        {
            ["Xx-Device-Type"] = "pcf", ["Xx-Is-Cn"] = "1", ["Xx-Nonce"] = nonce, ["Xx-Timestamp"] = time, ["Xx-Version"] = Version, ["XX-LANGUAGE"] = "US",
            ["Xx-Signature"] = Convert.ToHexStringLower(MD5.HashData(Encoding.UTF8.GetBytes(AppId + time + Version + AppKey + nonce + AppId))),
        };
    }

    // MARK: The login token

    /// <summary>When a token stops working, as written inside it.</summary>
    internal static DateTimeOffset? Expiry(string token)
    {
        var parts = token.Split('.');
        if (parts.Length != 3) return null;
        try
        {
            var payload = System.Buffers.Text.Base64Url.DecodeFromChars(parts[1]);
            return Loose.Long(PlainJson.ParseObject(payload)?.Field("exp")) is { } seconds ? DateTimeOffset.FromUnixTimeSeconds(seconds) : null;
        }
        catch (Exception e) when (e is FormatException or ArgumentOutOfRangeException) { return null; }
    }

    public static string SlicerLogs => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "AnycubicSlicerNext", "log");

    /// <summary>The newest login Anycubic Slicer Next wrote to its own log on this computer when it signed in. Read only
    /// when the person presses the button for it.</summary>
    public static string? TokenFromSlicer(string? logs = null)
    {
        try
        {
            foreach (var file in new DirectoryInfo(logs ?? SlicerLogs).GetFiles("debug_*").OrderByDescending(f => f.LastWriteTimeUtc))
            {
                try
                {
                    // The slicer may have it open.
                    using var stream = new FileStream(file.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    using var reader = new StreamReader(stream);
                    string? found = null;
                    while (reader.ReadLine() is { } line) found = TokenIn(line) ?? found;
                    if (found is not null) return found;
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { }
        return null;
    }

    internal static string? TokenIn(string text) => Login().Matches(text).LastOrDefault()?.Groups[1].Value;

    [GeneratedRegex(@"(?:accessToken\s*=\s*|id_token=)(eyJ[A-Za-z0-9_-]+\.[A-Za-z0-9_-]+\.[A-Za-z0-9_-]+)")]
    private static partial Regex Login();
}

/// <summary>Turns what Anycubic's cloud says about a Kobra X into the <see cref="PrinterStatus"/> the app shows.</summary>
public static class AnycubicReport
{
    /// <summary>Anycubic's number for the model.</summary>
    private const int KobraX = 20030;

    public static bool IsKobraX(Dictionary<string, object?> printer) =>
        Loose.Int(printer.Field("machine_type")) == KobraX || Loose.Text(printer.Field("model")).EndsWith("kobra x", StringComparison.OrdinalIgnoreCase);

    public static bool IsOnline(Dictionary<string, object?> printer) => Loose.Int(printer.Field("device_status")) == 1;

    /// <summary>Anything but finished (2) and stopped (3).</summary>
    public static bool IsActive(Dictionary<string, object?> job) => Loose.Int(job.Field("print_status")) is not (null or 2 or 3);

    public static PrinterStatus Status(Dictionary<string, object?> printer, Dictionary<string, object?>? job = null, Dictionary<string, object?>? details = null)
    {
        var progress = Math.Clamp(Loose.Int(job?.Field("progress")) ?? 0, 0, 100);
        var settings = Loose.Object(job?.Field("settings"));
        var layer = Loose.Int(settings.Field("curr_layer")) ?? 0;
        var code = Loose.Int(job?.Field("print_status"));
        var s = new PrinterStatus
        {
            State = code switch
            {
                1 => JobState.Printing,
                2 => JobState.Finished,
                3 => JobState.Failed,
                4 or 5 or 6 or 7 or 9 => JobState.Preparing,
                // Seen on the Kobra X alone: heating before a print, changing filament during one.
                19 or 26 or 27 or 29 or 30 when Loose.Int(printer.Field("is_printing")) == 2 => progress == 0 && layer == 0 ? JobState.Preparing : JobState.Printing,
                _ => JobState.Idle,
            },
            StageId = code switch { 6 => 2, 9 => 1, _ => null },
        };
        if (s.State is JobState.Printing or JobState.Preparing && (Loose.Int(job?.Field("pause")) ?? 0) != 0) { s.State = JobState.Paused; s.StageId = null; }

        var now = Loose.Object(printer.Field("parameter"));
        var goal = s.State.IsActive() ? Loose.Object(details?.Field("temp")) : [];
        s.Nozzle = new(Loose.Number(now.Field("curr_nozzle_temp")) ?? 0, Loose.Number(goal.Field("target_nozzle_temp")) ?? 0);
        s.Bed = new(Loose.Number(now.Field("curr_hotbed_temp")) ?? 0, Loose.Number(goal.Field("target_hotbed_temp")) ?? 0);
        if (s.State.IsActive() && Loose.Int(details?.Field("fan_speed_pct")) is { } fan) s.PartFan = Math.Clamp(fan, 0, 100);

        if (s.State != JobState.Idle && job is not null)
        {
            s.JobName = Loose.JobName(Loose.Text(job.Field("gcode_name")));
            s.TaskId = Loose.Long(job.Field("id"))?.ToString(CultureInfo.InvariantCulture);
            s.Progress = s.State == JobState.Finished ? 100 : Math.Min(99, progress);
            s.Layer = layer;
            s.TotalLayers = Loose.Int(settings.Field("total_layers")) ?? 0;
            // Whole minutes.
            if (s.State.IsActive()) s.RemainingMinutes = Math.Max(0, Loose.Int(job.Field("remain_time")) ?? 0);
            var reason = Loose.Text(job.Field("reason"));
            // Often only a number, which would tell nobody anything.
            if (reason.Length > 0 && !reason.All(char.IsAsciiDigit) && (s.State.IsActive() || s.State == JobState.Failed))
                s.Issues = [new PrinterIssue { Id = "ANYCUBIC_PRINT", Severity = s.State == JobState.Failed ? IssueSeverity.Fatal : IssueSeverity.Serious, Message = reason }];
            // Anycubic has one state for stopped and failed; without a reason it was stopped.
            if (s.State == JobState.Failed) s.Canceled = reason is "" or "0";
        }

        Fill(s, printer.Field("multi_color_box"));
        var firmware = Loose.Text(Loose.Object(printer.Field("version")).Field("firmware_version"));
        s.Firmware = firmware.Length == 0 ? null : firmware;
        if (Loose.Number(printer.Field("nozzle_diameter")) is > 0 and var diameter) s.NozzleDiameter = diameter;
        return s;
    }

    /// <summary>The four spools on the printer (box -1) and any ACE beside it.</summary>
    private static void Fill(PrinterStatus s, object? value)
    {
        foreach (var box in (value as List<object?> ?? [value]).OfType<Dictionary<string, object?>>())
        {
            var slots = Loose.List(box.Field("slots")).OfType<Dictionary<string, object?>>().ToList();
            if (Loose.Int(box.Field("id")) is not (>= -1 and <= 24 and var id) || slots.Count == 0) continue;
            var unit = id + 1;
            var spools = slots.Select((slot, position) =>
            {
                var index = Loose.Int(slot.Field("index")) ?? position;
                var color = Hex(slot.Field("color"));
                var group = Loose.List(slot.Field("color_group")).Select(Hex).ToList();
                var loaded = Loose.Int(slot.Field("status")) == 5;
                var material = loaded ? Loose.Text(slot.Field("type")) : "";
                return new Spool
                {
                    Id = Spool.AnycubicBase + unit * 8 + index, Unit = unit, Slot = index, Material = material, IsLoaded = loaded,
                    Name = material.Length == 0 ? Loc.T("Filament") : material, Color = color, Colors = group.Count == 0 ? [color] : group,
                    // Only a spool the printer recognised by its tag has a level; a zero means it doesn't know.
                    Remain = loaded && Loose.Int(slot.Field("edit_status")) == 0 && Loose.Int(slot.Field("consumables_percent")) is >= 1 and <= 100 and var level ? level : null,
                };
            }).ToList();
            s.Ams.Add(new AmsUnit
            {
                // The rack has no sensors of its own.
                Id = unit, Kind = unit == 0 ? AmsKind.Rack : AmsKind.Ace, Spools = spools,
                Humidity = unit > 0 && Loose.Int(box.Field("humidity")) is >= 1 and <= 100 and var humidity ? humidity : null,
                Temperature = unit > 0 ? Loose.Number(box.Field("temp")) : null,
            });
            if (Loose.Int(box.Field("loaded_slot")) is >= 0 and var active && spools.Find(p => p.Slot == active) is { } spool) s.ActiveSpoolId = spool.Id;
        }
        s.Ams.Sort((a, b) => a.Id.CompareTo(b.Id));
    }

    /// <summary>[175, 175, 175] or [175, 175, 175, 255] → "AFAFAFFF".</summary>
    private static string Hex(object? value)
    {
        var parts = Loose.List(value).Select(Loose.Int).OfType<int>().Take(3).Select(p => Math.Clamp(p, 0, 255).ToString("X2", CultureInfo.InvariantCulture)).ToList();
        return parts.Count == 3 ? string.Concat(parts) + "FF" : "FFFFFFFF";
    }
}

/// <summary>Watches a Kobra X through its Anycubic account: once a minute, as often as other tools ask, and again soon after
/// a command.</summary>
public sealed class AnycubicConnection(Uri? service = null, TimeSpan? interval = null) : PollingLink
{
    private readonly TimeSpan _interval = interval ?? TimeSpan.FromSeconds(60);
    private AnycubicCloudClient? _client;
    private long _printer;
    /// <summary>The job the last answer was about; commands name it, so they can't reach another one.</summary>
    private long? _job;
    private DateTimeOffset _asked = DateTimeOffset.MinValue;

    protected override bool Prepare(PrinterConfig config, string accessCode)
    {
        if (config.AnycubicId is not { } id)
        {
            SetPhase(new PrinterConnection.Phase.Offline(Loc.T("This printer has to be added again.")));
            return false;
        }
        _printer = id;
        _client = new AnycubicCloudClient(accessCode, service);
        return true;
    }

    protected override void Reset()
    {
        _client = null;
        _job = null;
        _asked = DateTimeOffset.MinValue;
    }

    /// <summary>Opening the panel asks for fresh values; the cloud isn't asked again within ten seconds for that.</summary>
    public override void Refresh()
    {
        if (_client is not null && DateTimeOffset.Now - _asked > Least(10)) Poll(TimeSpan.Zero);
    }

    private TimeSpan Least(double seconds) => TimeSpan.FromSeconds(Math.Min(seconds, _interval.TotalSeconds));

    public override void Pause() => Send("pause", AnycubicCloudClient.Order.Pause);
    public override void Resume() => Send("resume", AnycubicCloudClient.Order.Resume);
    public override void StopPrint() => Send("stop", AnycubicCloudClient.Order.Stop);

    private void Send(string name, AnycubicCloudClient.Order order)
    {
        // The printer takes a moment, and the cloud another, to show what came of it.
        if (_client is { } client && _job is { } job) Command(name, () => client.Send(order, _printer, job), Least(5));
    }

    protected override async Task<TimeSpan?> Ask(CancellationToken cancellation)
    {
        if (_client is not { } client) return null;
        _asked = DateTimeOffset.Now;
        try
        {
            var info = await client.Info(_printer, cancellation);
            cancellation.ThrowIfCancellationRequested();
            if (!AnycubicReport.IsOnline(info))
            {
                Failures = 0;
                _job = null;
                SetPhase(new PrinterConnection.Phase.Offline(Loc.T("Anycubic's cloud says the printer is offline.")));
                return _interval;
            }
            var latest = await client.LatestJob(_printer, cancellation);
            cancellation.ThrowIfCancellationRequested();
            var status = AnycubicReport.Status(info, latest?.Job, latest?.Details);
            _job = status.State.IsActive() ? Loose.Long(latest?.Job.Field("id")) : null;
            Heard(status);
            return _interval;
        }
        catch (LinkException e)
        {
            cancellation.ThrowIfCancellationRequested();
            Failures++;
            if (e.Reason == LinkException.Kind.Unauthorized)
            {
                // It takes a new token from here; the person enters one in the printer's settings.
                SetPhase(new PrinterConnection.Phase.Unauthorized());
                return null;
            }
            // One lost answer doesn't take the printer offline.
            if (CurrentPhase is not PrinterConnection.Phase.Online || Failures > 1) SetPhase(new PrinterConnection.Phase.Offline(e.Message));
            return _interval / 2 * Math.Pow(2, Math.Min(Failures, 4) - 1);
        }
    }
}
