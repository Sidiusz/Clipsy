using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Clipsy.Services;

internal static class RecordingFile
{
    // Readers (e.g. media indexers) can open the copy between File.Copy and
    // File.Move. Retry just the rename so a large recording isn't copied twice.
    internal static async Task FinalizeAsync(string source, string destination, int timeoutMs = 5000)
    {
        var timer = Stopwatch.StartNew();
        int attempts = 0;
        while (true)
        {
            try
            {
                File.Move(source, destination, overwrite: true);
                if (attempts > 0)
                    Diagnostics.Log($"Recording rename succeeded after {attempts} retries, {timer.ElapsedMilliseconds}ms: {destination}");
                return;
            }
            catch (IOException ex) when (ex.HResult is unchecked((int)0x80070020) or unchecked((int)0x80070021))
            {
                if (attempts == 0)
                {
                    Diagnostics.Log($"Recording rename locked: '{source}' -> '{destination}', HRESULT 0x{ex.HResult:X8}");
                    _ = Task.Run(() => LogOwners(source, destination));
                }
                if (timer.ElapsedMilliseconds >= timeoutMs) throw;
                attempts++;
                await Task.Delay(Math.Min(250, attempts * 50)).ConfigureAwait(false);
            }
        }
    }

    // Windows Restart Manager query only. Never stop or restart a file owner.
    private static void LogOwners(string source, string destination)
    {
        try
        {
            if (RmStartSession(out uint session, 0, Guid.NewGuid().ToString("N")) != 0) return;
            try
            {
                string[] paths = File.Exists(destination) ? [source, destination] : [source];
                if (RmRegisterResources(session, (uint)paths.Length, paths, 0, 0, 0, 0) != 0) return;
                uint count = 16, reason = 0;
                var owners = new Owner[count];
                int result = RmGetList(session, out uint needed, ref count, owners, ref reason);
                string detail = result == 0 && count > 0
                    ? string.Join(", ", owners.Take((int)count).Select(o => $"{o.Name} (PID {o.Pid})"))
                    : $"none identified (status={result}, required={needed})";
                Diagnostics.Log($"Recording file owners: {detail}");
            }
            finally { RmEndSession(session); }
        }
        catch (Exception ex) { Diagnostics.Log("Recording file owner lookup", ex); }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct Owner
    {
        public uint Pid;
        public System.Runtime.InteropServices.ComTypes.FILETIME Started;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string Name;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string Service;
        public uint Type, Status, Session, Restartable;
    }

    [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int RmStartSession(out uint session, uint flags, string key);
    [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int RmRegisterResources(uint session, uint count, string[] files,
        uint appCount, nint apps, uint serviceCount, nint services);
    [DllImport("rstrtmgr.dll")]
    private static extern int RmGetList(uint session, out uint needed, ref uint count, [Out] Owner[] owners, ref uint reason);
    [DllImport("rstrtmgr.dll")]
    private static extern int RmEndSession(uint session);
}
