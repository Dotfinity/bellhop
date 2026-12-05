using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;

namespace Bellhop.Acceptance.Tests.TestSupport;

/// <summary>
/// Freezes a process and lets it go on, as a long garbage-collection pause or a stalled virtual machine would: every
/// thread stops, while its connections stay open and nothing it holds is released. Through ntdll on Windows, which has
/// no signal for it, and SIGSTOP and SIGCONT elsewhere.
/// </summary>
internal static class ProcessSuspension
{
    public static Task SuspendAsync(Process process) => SignalAsync(process, suspend: true);

    public static Task ResumeAsync(Process process) => SignalAsync(process, suspend: false);

    private static async Task SignalAsync(Process process, bool suspend)
    {
        if (OperatingSystem.IsWindows())
        {
            var status = suspend ? NtSuspendProcess(process.Handle) : NtResumeProcess(process.Handle);
            if (status != 0)
            {
                throw new InvalidOperationException(string.Create(
                    CultureInfo.InvariantCulture, $"{(suspend ? "NtSuspendProcess" : "NtResumeProcess")} of process {process.Id} failed with NTSTATUS 0x{status:X8}."));
            }

            return;
        }

        await CommandLine.RunAsync("kill", [suspend ? "-STOP" : "-CONT", process.Id.ToString(CultureInfo.InvariantCulture)]);
    }

    [DllImport("ntdll.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int NtSuspendProcess(IntPtr process);

    [DllImport("ntdll.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int NtResumeProcess(IntPtr process);
}
