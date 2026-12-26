namespace OriginalTaskbar.Fan;

internal interface IFanHardware
{
    double ReadTemperature();
    int ReadRpm();
    int ReadSpeed();
    bool ReadManual();
    void SetSpeed(int speed);
    void SetManual(bool manual);
}

// Decides who drives the fan and how fast. While the EC is in manual mode its own thermal control
// is off, so every path that isn't "all readings are fine" must end in ReleaseToAuto(). The one
// exception is FanMode.Max: nothing cools better than full speed, so it ignores the temperature
// and only gives up when the fan itself can't be driven.
internal sealed class FanController
{
    // Below 20 the fan stalls and its tachometer returns garbage (measured on a G1619-04).
    public const int MinSpeed = 25;
    public const int MaxSpeed = 184;

    private const double EmergencyEnterC = 85;
    private const double EmergencyExitC = 75;
    private const double HysteresisC = 3;
    private const int KickSpeed = 60;            // enough to get a stopped fan turning
    private const int StallTicks = 5;
    private const int StallHoldTicks = 30;
    private const int SensorHoldTicks = 3;
    private const int ConflictCheckTicks = 5;

    private static readonly (double Temp, double Speed)[] QuietCurve = { (55, 25), (65, 35), (75, 60), (80, 100) };
    private static readonly (double Temp, double Speed)[] StandardCurve = { (55, 30), (65, 45), (75, 80), (80, 130) };

    private readonly IFanHardware _hw;
    private readonly Func<bool> _otherFanAppRunning;
    private readonly Action<string> _log;
    private readonly object _gate = new();

    private FanMode _mode;
    private FanState _state = FanState.Starting;
    private bool _autoConfirmed;
    private bool _suspended;
    private bool _conflict;
    private int _tick;
    private int _holdTicks;
    private int _zeroRpmTicks;
    private double? _smoothed;
    private double? _curveTemp;
    private volatile FanStatus _status;

    public FanController(IFanHardware hw, FanMode mode, Func<bool> otherFanAppRunning, Action<string> log)
    {
        _hw = hw;
        _mode = mode;
        _otherFanAppRunning = otherFanAppRunning;
        _log = log;
        _status = new FanStatus(mode, _state, null, null, null);
        // A previous instance may have been killed while in manual mode.
        ReleaseToAuto();
    }

    public FanStatus Status => _status;

    public void SetMode(FanMode mode)
    {
        lock (_gate)
        {
            _mode = mode;
            _status = _status with { Mode = mode };
        }
        Tick();
    }

    public void Suspend()
    {
        lock (_gate)
        {
            _suspended = true;
            ReleaseToAuto();
        }
    }

    public void Resume()
    {
        lock (_gate)
        {
            // Temperatures from before the sleep say nothing about now.
            _smoothed = _curveTemp = null;
            _suspended = false;
        }
    }

    public void Tick()
    {
        lock (_gate)
        {
            if (_suspended) return;

            double? temp = null;
            int? rpm = null, speed = null;
            FanState next;
            try
            {
                try { temp = ReadPlausibleTemperature(); }
                catch when (_mode == FanMode.Max) { /* Not needed; reported as unknown. */ }
                next = Step(temp);
                rpm = _hw.ReadRpm();
                speed = _hw.ReadSpeed();
            }
            catch (Exception ex)
            {
                if (_state != FanState.Error) _log($"Fault, returning the fan to automatic: {ex.Message}");
                _holdTicks = Math.Max(_holdTicks, SensorHoldTicks);
                next = FanState.Error;
                _autoConfirmed = false;
            }

            if (next != FanState.Manual)
            {
                // Forget manual-only history so the next takeover starts clean.
                _zeroRpmTicks = 0;
                _curveTemp = null;
                if (!_autoConfirmed) ReleaseToAuto();
            }

            if (next != _state) _log($"State {_state} -> {next} (mode {_mode}, {temp:F1} C)");
            _state = next;
            _status = new FanStatus(_mode, next, temp, rpm, speed);
        }
    }

    private double ReadPlausibleTemperature()
    {
        var reading = _hw.ReadTemperature();
        return reading is >= 20 and <= 110 ? reading : throw new InvalidDataException($"implausible temperature {reading}");
    }

    // The temperature may only be missing in FanMode.Max.
    private FanState Step(double? temp)
    {
        if (temp is double t) _smoothed = _smoothed is double s ? s + (t - s) * (t > s ? 0.5 : 0.25) : t;

        if (_tick++ % ConflictCheckTicks == 0) _conflict = _otherFanAppRunning();
        if (_holdTicks > 0)
        {
            _holdTicks--;
            return FanState.Error;
        }
        if (_mode == FanMode.Auto) return FanState.Auto;
        if (_conflict) return FanState.Yielded;

        if (_mode == FanMode.Max)
        {
            _curveTemp = null;
            return DriveManually(MaxSpeed);
        }

        // Entering uses the raw reading (react at once), leaving the smoothed one.
        if (temp >= EmergencyEnterC || (_state == FanState.Emergency && _smoothed >= EmergencyExitC))
        {
            if (_hw.ReadManual()) _autoConfirmed = false;
            return FanState.Emergency;
        }


        // Follow rising temperatures immediately, falling ones only once they are 3 C lower.
        if (_curveTemp is not double c || _smoothed > c) _curveTemp = _smoothed;
        else if (_smoothed < c - HysteresisC) _curveTemp = _smoothed + HysteresisC;

        return DriveManually(SpeedFor(_mode, _curveTemp!.Value));
    }

    private FanState DriveManually(int target)
    {
        if (_hw.ReadRpm() == 0)
        {
            target = Math.Max(target, KickSpeed);
            if (++_zeroRpmTicks > StallTicks)
            {
                _holdTicks = StallHoldTicks;
                throw new InvalidOperationException("the fan is not turning");
            }
        }
        else
        {
            _zeroRpmTicks = 0;
        }

        if (!_hw.ReadManual())
        {
            _autoConfirmed = false;
            _hw.SetSpeed(target);
            _hw.SetManual(true);
            // The EC's own loop shares the speed register and may have overwritten it in between.
            _hw.SetSpeed(target);
            if (!_hw.ReadManual()) throw new InvalidOperationException("the EC refused manual mode");
        }
        else
        {
            _autoConfirmed = false;
            if (_hw.ReadSpeed() != target) _hw.SetSpeed(target);
        }
        return FanState.Manual;
    }

    internal static int SpeedFor(FanMode mode, double temp)
    {
        var curve = mode == FanMode.Quiet ? QuietCurve : StandardCurve;
        if (temp <= curve[0].Temp) return (int)curve[0].Speed;
        for (var i = 1; i < curve.Length; i++)
        {
            if (temp > curve[i].Temp) continue;
            var (t0, s0) = curve[i - 1];
            var (t1, s1) = curve[i];
            return Math.Clamp((int)Math.Round(s0 + (s1 - s0) * (temp - t0) / (t1 - t0)), MinSpeed, MaxSpeed);
        }
        return (int)curve[^1].Speed;
    }

    // Leaves _autoConfirmed false on failure, which makes every following tick try again.
    private void ReleaseToAuto()
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                _hw.SetManual(false);
                if (!_hw.ReadManual())
                {
                    _autoConfirmed = true;
                    return;
                }
            }
            catch (Exception ex)
            {
                _log($"Could not return the fan to automatic: {ex.Message}");
            }
        }
        _autoConfirmed = false;
    }
}
