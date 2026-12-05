using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Bellhop.Tests.TestSupport;

// Windows rounds every timer wait up to its 15.6 ms tick, so the tests' 2 ms polling loops would run about eight times
// slower there. Windows 11 also ignores a finer resolution for a process it considers in the background, such as one
// started from a minimised terminal, unless the process opts out of that throttling first.
internal static class TimerResolution
{
    private const int _processPowerThrottling = 4;
    private const uint _ignoreTimerResolution = 0x4;

    [ModuleInitializer]
    internal static void Raise()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var state = new PowerThrottlingState { Version = 1, ControlMask = _ignoreTimerResolution, StateMask = 0 };
        _ = SetProcessInformation(GetCurrentProcess(), _processPowerThrottling, ref state, (uint)Marshal.SizeOf<PowerThrottlingState>());
        _ = TimeBeginPeriod(1);
    }

    [DllImport("winmm.dll", EntryPoint = "timeBeginPeriod")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern uint TimeBeginPeriod(uint period);

    [DllImport("kernel32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("kernel32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetProcessInformation(IntPtr process, int informationClass, ref PowerThrottlingState information, uint size);

    [StructLayout(LayoutKind.Sequential)]
    private struct PowerThrottlingState
    {
        public uint Version;
        public uint ControlMask;
        public uint StateMask;
    }
}
