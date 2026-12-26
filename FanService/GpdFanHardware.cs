using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.Win32;

namespace OriginalTaskbar.Fan;

// Fan EC and CPU temperature of the GPD Win Max 2 (G1619-04), through PawnIO's signed modules.
// The only EC locations ever written are the manual-mode switch (0 or 1) and the speed (25..184).
internal sealed class GpdFanHardware : IFanHardware, IDisposable
{
    private const ushort ManualAddress = 0x0275;
    private const ushort SpeedAddress = 0x1809;
    private const ushort RpmAddress = 0x0218;
    private const uint SmnCurrentTemperature = 0x00059800;

    private readonly PawnModule _lpc;
    private readonly PawnModule _amd;
    // System-wide names shared by hardware monitoring tools so they don't interleave accesses.
    private readonly Mutex _isaMutex;
    private readonly Mutex _pciMutex;

    public GpdFanHardware(string moduleDirectory)
    {
        // These addresses mean something else on any other machine.
        using (var bios = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\BIOS"))
        {
            if (bios?.GetValue("SystemManufacturer") as string != "GPD" ||
                bios.GetValue("SystemProductName") as string != "G1619-04")
                throw new PlatformNotSupportedException("This is not a GPD Win Max 2 (G1619-04).");
        }

        _isaMutex = OpenMutex(@"Global\Access_ISABUS.HTP.Method");
        _pciMutex = OpenMutex(@"Global\Access_PCI");
        _lpc = new PawnModule(Path.Combine(moduleDirectory, "LpcIO.bin"));
        try
        {
            _amd = new PawnModule(Path.Combine(moduleDirectory, "AMDFamily17.bin"));
            _lpc.Execute("ioctl_select_slot", 0, 1); // ports 0x4E/0x4F
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public double ReadTemperature()
    {
        var raw = Locked(_pciMutex, false, () => (uint)_amd.Execute("ioctl_read_smn", 1, SmnCurrentTemperature));
        var temp = ((raw >> 21) & 0x7FF) / 8.0;
        return (raw & 0x80000) != 0 ? temp - 49 : temp;
    }

    public int ReadRpm() => (Read(RpmAddress) << 8) | Read(RpmAddress + 1);
    public int ReadSpeed() => Read(SpeedAddress);
    public bool ReadManual() => Read(ManualAddress) != 0;
    public void SetManual(bool manual) => Write(ManualAddress, manual ? (byte)1 : (byte)0, false);

    public void SetSpeed(int speed)
    {
        if (speed is < FanController.MinSpeed or > FanController.MaxSpeed)
            throw new ArgumentOutOfRangeException(nameof(speed));
        Write(SpeedAddress, (byte)speed, false);
    }

    // For the watchdog: goes ahead even if someone (such as our own hung thread) never lets go of
    // the mutex, because a fan stuck in manual mode is worse than a possible bus collision.
    public bool ForceAuto()
    {
        for (var attempt = 0; attempt < 5; attempt++)
        {
            try
            {
                Write(ManualAddress, 0, true);
                if (Locked(_isaMutex, true, () => { Select(ManualAddress); return _lpc.Execute("ioctl_superio_inb", 1, 0x2F); }) == 0)
                    return true;
            }
            catch
            {
                // Try again; there is nothing better to do here.
            }
        }
        return false;
    }

    private byte Read(int address) => Locked(_isaMutex, false, () =>
    {
        Select(address);
        return (byte)_lpc.Execute("ioctl_superio_inb", 1, 0x2F);
    });

    private void Write(ushort address, byte value, bool force) => Locked(_isaMutex, force, () =>
    {
        Select(address);
        _lpc.Execute("ioctl_superio_outb", 0, 0x2F, value);
        return 0;
    });

    // EC RAM is reached indirectly: pick the high and low address bytes, then the data window.
    private void Select(int address)
    {
        void Out(ulong register, ulong value) => _lpc.Execute("ioctl_superio_outb", 0, register, value);
        Out(0x2E, 0x11);
        Out(0x2F, (ulong)(address >> 8));
        Out(0x2E, 0x10);
        Out(0x2F, (ulong)(address & 0xFF));
        Out(0x2E, 0x12);
    }

    private static T Locked<T>(Mutex mutex, bool force, Func<T> action)
    {
        bool owned;
        try { owned = mutex.WaitOne(1000); }
        catch (AbandonedMutexException) { owned = true; } // previous owner died; it is ours now
        if (!owned && !force) throw new TimeoutException("The hardware bus is busy.");
        try { return action(); }
        finally { if (owned) mutex.ReleaseMutex(); }
    }

    // Only elevated programs touch this hardware, so ordinary programs get no access: otherwise
    // any of them could hold the mutex and lock us out.
    private static Mutex OpenMutex(string name)
    {
        var security = new MutexSecurity();
        foreach (var sid in new[] { WellKnownSidType.LocalSystemSid, WellKnownSidType.BuiltinAdministratorsSid })
            security.AddAccessRule(new MutexAccessRule(new SecurityIdentifier(sid, null),
                MutexRights.FullControl, AccessControlType.Allow));
        return MutexAcl.Create(false, name, out _, security);
    }

    public void Dispose()
    {
        _lpc?.Dispose();
        _amd?.Dispose();
        _isaMutex.Dispose();
        _pciMutex.Dispose();
    }

    private sealed class PawnModule : IDisposable
    {
        // Absolute path: a SYSTEM service must not pick a DLL up from the search path.
        private const string Lib = @"C:\Program Files\PawnIO\PawnIOLib.dll";

        [DllImport(Lib)] private static extern int pawnio_open(out IntPtr handle);
        [DllImport(Lib)] private static extern int pawnio_load(IntPtr handle, byte[] blob, nuint size);
        [DllImport(Lib)] private static extern int pawnio_close(IntPtr handle);
        [DllImport(Lib, CharSet = CharSet.Ansi, BestFitMapping = false)]
        private static extern int pawnio_execute(IntPtr handle, string name, ulong[] input, nuint inputCount,
            [Out] ulong[] output, nuint outputCount, out nuint returned);

        private IntPtr _handle;

        public PawnModule(string path)
        {
            var blob = File.ReadAllBytes(path);
            Check(pawnio_open(out _handle), "pawnio_open");
            try { Check(pawnio_load(_handle, blob, (nuint)blob.Length), "pawnio_load"); }
            catch { Dispose(); throw; }
        }

        public ulong Execute(string name, int outputCount, params ulong[] input)
        {
            var output = new ulong[1];
            Check(pawnio_execute(_handle, name, input, (nuint)input.Length, output, (nuint)outputCount, out var returned), name);
            if (returned < (nuint)outputCount) throw new InvalidOperationException($"{name} returned no data");
            return output[0];
        }

        private static void Check(int hr, string what)
        {
            if (hr < 0) throw new InvalidOperationException($"{what} failed: 0x{hr:X8}");
        }

        public void Dispose()
        {
            if (_handle == IntPtr.Zero) return;
            pawnio_close(_handle);
            _handle = IntPtr.Zero;
        }
    }
}
