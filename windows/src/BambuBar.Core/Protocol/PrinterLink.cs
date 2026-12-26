using BambuBar.Core.Model;

namespace BambuBar.Core.Protocol;

/// <summary>How a session talks to its printer: MQTT for Bambu Lab, Moonraker for the Snapmaker U1, Anycubic's cloud
/// for the Kobra X.</summary>
public interface IPrinterLink : IDisposable
{
    Action<PrinterConnection.Phase>? OnPhase { get; set; }
    /// <summary>Any message from the printer, changed or not.</summary>
    Action? OnHeartbeat { get; set; }
    /// <summary>A command acknowledgement: command name, success, reason.</summary>
    Action<string, bool, string?>? OnAck { get; set; }
    SynchronizationContext Context { get; }

    void Start(PrinterConfig config, string accessCode, bool insecure = false);
    void Stop();
    void Refresh();
    void OnSleep();
    void OnWake();
    void Pause();
    void Resume();
    void StopPrint();
    void SetSpeed(SpeedLevel level);
    void SetChamberLight(bool on);
}

/// <summary>Why a printer's web service didn't do what it was asked.</summary>
public sealed class LinkException(LinkException.Kind reason, string message = "", int status = 0) : Exception(message)
{
    public enum Kind
    {
        /// <summary>The key or login is missing, expired or not accepted.</summary>
        Unauthorized,
        Unreachable,
        TimedOut,
        /// <summary>It answered with an error, in its own words.</summary>
        Refused,
    }

    public Kind Reason { get; } = reason;
    public int Status { get; } = status;
}

/// <summary>
/// A printer that is asked for its status every so often rather than announcing it. Everything happens on one
/// <see cref="SynchronizationContext"/>, as in <see cref="PrinterConnection"/>.
/// </summary>
public abstract class PollingLink : IPrinterLink
{
    private readonly SerialContext? _ownContext;
    private CancellationTokenSource? _loop;
    private PrinterConnection.Phase _phase = new PrinterConnection.Phase.Idle();

    protected PollingLink()
    {
        if (SynchronizationContext.Current is { } current) Context = current;
        else Context = _ownContext = new SerialContext("BambuBar.PrinterLink");
    }

    public Action<PrinterConnection.Phase>? OnPhase { get; set; }
    public Action<PrinterStatus>? OnStatus { get; set; }
    public Action? OnHeartbeat { get; set; }
    public Action<string, bool, string?>? OnAck { get; set; }
    public SynchronizationContext Context { get; }

    protected PrinterConfig? Config { get; private set; }
    /// <summary>Failed rounds in a row.</summary>
    protected int Failures { get; set; }

    public PrinterConnection.Phase CurrentPhase => _phase;

    protected void SetPhase(PrinterConnection.Phase phase)
    {
        if (phase == _phase) return;
        _phase = phase;
        OnPhase?.Invoke(phase);
    }

    public void Start(PrinterConfig config, string accessCode, bool insecure = false)
    {
        Stop();
        Config = config;
        SetPhase(new PrinterConnection.Phase.Connecting());
        if (Prepare(config, accessCode)) Poll(TimeSpan.Zero);
    }

    public void Stop()
    {
        _loop?.Cancel();
        _loop = null;
        Config = null;
        Failures = 0;
        Reset();
        SetPhase(new PrinterConnection.Phase.Idle());
    }

    public virtual void Refresh() { if (Config is not null) Poll(TimeSpan.Zero); }

    public void OnSleep()
    {
        _loop?.Cancel();
        _loop = null;
    }

    /// <summary>The computer woke up: ask again once the network is back.</summary>
    public void OnWake() { if (Config is not null) Poll(TimeSpan.FromSeconds(2)); }

    public void Dispose()
    {
        Stop();
        _ownContext?.Dispose();
        GC.SuppressFinalize(this);
    }

    /// <summary>Sets the client up for a printer. False when it can't be asked at all.</summary>
    protected abstract bool Prepare(PrinterConfig config, string accessCode);
    protected abstract void Reset();
    /// <summary>One round. The time until the next, or null to stop asking.</summary>
    protected abstract Task<TimeSpan?> Ask(CancellationToken cancellation);

    protected void Heard(PrinterStatus status)
    {
        Failures = 0;
        OnHeartbeat?.Invoke();
        SetPhase(new PrinterConnection.Phase.Online());
        OnStatus?.Invoke(status);
    }

    protected void Poll(TimeSpan delay)
    {
        _loop?.Cancel();
        var loop = _loop = new CancellationTokenSource();
        Context.Post(_ => _ = Run(delay, loop.Token), null);
    }

    private async Task Run(TimeSpan delay, CancellationToken cancellation)
    {
        try
        {
            if (delay > TimeSpan.Zero) await Task.Delay(delay, cancellation);
            while (!cancellation.IsCancellationRequested && await Ask(cancellation) is { } wait) await Task.Delay(wait, cancellation);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
    }

    /// <summary>Sends a command and reports what came of it. <paramref name="then"/>: when to look at the result.</summary>
    protected void Command(string name, Func<Task> send, TimeSpan then)
    {
        if (_phase is not PrinterConnection.Phase.Online) return;
        var config = Config;
        Context.Post(async _ =>
        {
            try
            {
                await send();
                OnAck?.Invoke(name, true, null);
            }
            catch (LinkException e) when (e.Reason == LinkException.Kind.TimedOut) { } // Still at it; the next reports show what came of it.
            catch (LinkException e) { OnAck?.Invoke(name, false, e.Message); }
            if (Config is not null && ReferenceEquals(Config, config)) Poll(then);
        }, null);
    }

    public abstract void Pause();
    public abstract void Resume();
    public abstract void StopPrint();
    /// <summary>Bambu Lab's speed profiles aren't offered for other printers.</summary>
    public void SetSpeed(SpeedLevel level) { }
    public virtual void SetChamberLight(bool on) { }
}

/// <summary>Reading loose JSON: numbers may come as text, objects as JSON in a string.</summary>
internal static class Loose
{
    public static double? Number(object? value) => value switch
    {
        string s => double.TryParse(s, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var d) && double.IsFinite(d) ? d : null,
        _ => Json.Cast.AsDouble(value) is { } d && double.IsFinite(d) ? d : null,
    };

    public static int? Int(object? value) => Number(value) is { } d && Math.Abs(d) < int.MaxValue ? (int)d : null;
    public static long? Long(object? value) => Number(value) is { } d && Math.Abs(d) < 1e15 ? (long)d : null;
    public static string Text(object? value) => (Json.Cast.Describe(value) ?? "").Trim();
    public static List<object?> List(object? value) => value as List<object?> ?? [];

    public static Dictionary<string, object?> Object(object? value) => value switch
    {
        Dictionary<string, object?> d => d,
        string s => Json.PlainJson.ParseObject(System.Text.Encoding.UTF8.GetBytes(s)) ?? [],
        _ => [],
    };

    public static object? Field(this Dictionary<string, object?> d, string key) => d.GetValueOrDefault(key);

    /// <summary>"parts/Benchy_PLA.gcode" → "Benchy_PLA".</summary>
    public static string JobName(string file)
    {
        var name = file[(file.LastIndexOf('/') + 1)..];
        return name.EndsWith(".gcode", StringComparison.OrdinalIgnoreCase) ? name[..^6] : name;
    }
}
