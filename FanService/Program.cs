using System.Diagnostics;
using System.ServiceProcess;
using System.Text.Json;

namespace OriginalTaskbar.Fan;

internal static class Program
{
    private static int Main(string[] args)
    {
        // "--simulate" runs in a console against a fake fan: no driver, no administrator rights.
        if (args is ["--simulate"])
        {
            using var host = new FanHost(() => new SimulatedFan(), null, Console.WriteLine);
            host.Start();
            Console.WriteLine("Simulating. Press Ctrl+C to stop.");
            using var quit = new ManualResetEvent(false);
            Console.CancelKeyPress += (_, e) => { e.Cancel = true; quit.Set(); };
            quit.WaitOne();
            host.Stop();
            return 0;
        }

        ServiceBase.Run(new FanWindowsService());
        return 0;
    }
}

internal sealed class FanWindowsService : ServiceBase
{
    private readonly FanHost _host;

    public FanWindowsService()
    {
        ServiceName = "OriginalTaskbarFan";
        CanStop = true;
        CanShutdown = true;
        CanHandlePowerEvent = true;

        var dir = AppContext.BaseDirectory;
        // Kept beside the exe under Program Files: ordinary users can't write there, so they can't
        // plant a link that a SYSTEM process would then write through (they could in ProgramData).
        _host = new FanHost(() => new GpdFanHardware(Path.Combine(dir, "modules")), Path.Combine(dir, "fan.json"), Log);
    }

    private void Log(string message)
    {
        try { EventLog.WriteEntry(message, EventLogEntryType.Information); }
        catch { /* A full or broken event log must not stop fan control. */ }
    }

    protected override void OnStart(string[] args) => _host.Start();
    protected override void OnStop() => _host.Stop();
    protected override void OnShutdown() => _host.Stop();

    protected override bool OnPowerEvent(PowerBroadcastStatus status)
    {
        switch (status)
        {
            case PowerBroadcastStatus.Suspend:
                _host.Suspend();
                break;
            case PowerBroadcastStatus.ResumeAutomatic:
            case PowerBroadcastStatus.ResumeCritical:
            case PowerBroadcastStatus.ResumeSuspend:
                _host.Resume();
                break;
        }
        return true;
    }
}

// Owns the control loop, the watchdog and the pipe.
internal sealed class FanHost : IDisposable
{
    private static readonly TimeSpan TickInterval = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan ResumeDelay = TimeSpan.FromSeconds(5);
    private const int WatchdogMisses = 10; // seconds without a finished tick
    private const int OpenRetryTicks = 5;

    private readonly Func<IFanHardware> _openHardware;
    private readonly string? _settingsPath;
    private readonly Action<string> _log;
    private readonly ManualResetEvent _stop = new(false);
    private readonly CancellationTokenSource _stopPipe = new();
    private readonly Thread _loop;
    private readonly Thread _watchdog;

    private volatile FanController? _controller;
    // Separate driver handles, so a call stuck in the loop's handle can't block the watchdog.
    private volatile GpdFanHardware? _emergency;
    private volatile FanMode _mode;
    private volatile bool _asleep;
    private int _heartbeat;
    private long _resumeAt;

    public FanHost(Func<IFanHardware> openHardware, string? settingsPath, Action<string> log)
    {
        _openHardware = openHardware;
        _settingsPath = settingsPath;
        _log = log;
        _loop = new Thread(Loop) { IsBackground = true, Name = "Fan loop" };
        _watchdog = new Thread(Watch) { IsBackground = true, Name = "Fan watchdog" };
    }

    public void Start()
    {
        _mode = LoadMode();
        _loop.Start();
        _watchdog.Start();
        _ = Task.Run(() => new FanPipeServer(GetStatus, SetMode, _log).RunAsync(_stopPipe.Token));
    }

    public void Stop()
    {
        _stopPipe.Cancel();
        _stop.Set();
        // The loop returns the fan to automatic on its way out.
        if (!_loop.Join(5000)) ForceAuto("the loop did not stop");
    }

    public void Suspend()
    {
        _asleep = true;
        var suspended = Task.Run(() => _controller?.Suspend());
        if (!suspended.Wait(3000)) ForceAuto("suspend timed out");
    }

    public void Resume()
    {
        // Let the EC finish waking up before taking over again.
        Interlocked.Exchange(ref _resumeAt, Environment.TickCount64 + (long)ResumeDelay.TotalMilliseconds);
        _asleep = false;
    }

    private FanStatus GetStatus() =>
        _controller?.Status ?? new FanStatus(_mode, FanState.Error, null, null, null);

    private void SetMode(FanMode mode)
    {
        _mode = mode;
        _controller?.SetMode(mode);
        SaveMode(mode);
    }

    private void Loop()
    {
        var ticks = 0;
        string? lastOpenError = null;
        try
        {
            do
            {
                if (_controller is null)
                {
                    // The driver may not be up yet right after boot.
                    if (ticks++ % OpenRetryTicks == 0)
                    {
                        try { OpenHardware(); }
                        catch (Exception ex)
                        {
                            if (ex.Message != lastOpenError) _log($"Cannot access the fan (will keep trying): {ex.Message}");
                            lastOpenError = ex.Message;
                        }
                    }
                }
                else if (!_asleep)
                {
                    var resumeAt = Interlocked.Read(ref _resumeAt);
                    if (resumeAt != 0 && Environment.TickCount64 >= resumeAt)
                    {
                        Interlocked.CompareExchange(ref _resumeAt, 0, resumeAt);
                        _controller.Resume();
                    }
                    _controller.Tick();
                }
                Interlocked.Increment(ref _heartbeat);
            } while (!_stop.WaitOne(TickInterval));
        }
        finally
        {
            _controller?.Suspend();
        }
    }

    private void OpenHardware()
    {
        var hardware = _openHardware();
        if (hardware is GpdFanHardware)
            _emergency ??= (GpdFanHardware)_openHardware();
        var controller = new FanController(hardware, _mode, OtherFanAppRunning, _log);
        _controller = controller;
        // The mode may have been changed through the pipe while we were opening.
        controller.SetMode(_mode);
        _log($"Fan control ready (mode {_mode}).");
    }

    // Counts its own one-second steps instead of comparing clocks: those keep running during
    // sleep, which would make every wake-up look like a hang.
    private void Watch()
    {
        var last = -1;
        var misses = 0;
        while (!_stop.WaitOne(1000))
        {
            var beat = Volatile.Read(ref _heartbeat);
            misses = beat == last ? misses + 1 : 0;
            last = beat;
            if (misses < WatchdogMisses) continue;

            ForceAuto("the control loop is stuck");
            // Die without reporting "stopped", so Windows' service recovery starts a fresh one.
            Environment.FailFast("Fan control loop is stuck.");
        }
    }

    private void ForceAuto(string reason)
    {
        var result = _emergency?.ForceAuto();
        _log($"Forced the fan to automatic because {reason}: {(result == true ? "confirmed" : "NOT confirmed")}");
    }

    private static bool OtherFanAppRunning()
    {
        var found = Process.GetProcessesByName("FanControl");
        foreach (var process in found) process.Dispose();
        return found.Length > 0;
    }

    private FanMode LoadMode()
    {
        try
        {
            if (_settingsPath is not null && File.Exists(_settingsPath))
            {
                var mode = JsonSerializer.Deserialize<FanMode>(File.ReadAllText(_settingsPath));
                if (Enum.IsDefined(mode)) return mode;
            }
        }
        catch (Exception ex)
        {
            _log($"Could not read the saved mode, using automatic: {ex.Message}");
        }
        return FanMode.Auto;
    }

    private void SaveMode(FanMode mode)
    {
        // Full speed is for the moment: a restart goes back to the mode chosen before it.
        if (_settingsPath is null || mode == FanMode.Max) return;
        try { File.WriteAllText(_settingsPath, JsonSerializer.Serialize(mode)); }
        catch (Exception ex) { _log($"Could not save the mode: {ex.Message}"); }
    }

    public void Dispose()
    {
        _stop.Dispose();
        _stopPipe.Dispose();
    }
}

// Rough stand-in for the real fan, using the speed/rpm relation measured on the device.
internal sealed class SimulatedFan : IFanHardware
{
    private bool _manual;
    private int _speed = 90;

    public double ReadTemperature() => 60 + 12 * Math.Sin(Environment.TickCount64 / 20000.0);
    public int ReadRpm() => Math.Max(0, 44 * _speed - 480);
    public int ReadSpeed() => _speed;
    public bool ReadManual() => _manual;
    public void SetSpeed(int speed) => _speed = speed;

    public void SetManual(bool manual)
    {
        _manual = manual;
        if (!manual) _speed = 90;
    }
}
