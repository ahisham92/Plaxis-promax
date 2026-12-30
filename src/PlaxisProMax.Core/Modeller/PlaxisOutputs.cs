using System.Diagnostics;
using System.Runtime.InteropServices;

namespace PlaxisProMax.Modeller;

/// <summary>
/// The Plaxis Output programs a run opened. Reading results opens Output beside Input, and closing Input leaves it
/// open with its own licence taken, so a run closes it as well. Only the ones this run's Input started: an Output the
/// user has open for something else is never touched.
/// </summary>
internal static class PlaxisOutputs
{
    public sealed record Entry(int Id, int Parent, string Name);

    /// <summary>The Output programs among <paramref name="all"/> that <paramref name="input"/> started, itself or through another program.</summary>
    public static IReadOnlyList<int> StartedBy(int input, IReadOnlyList<Entry> all)
    {
        var family = new HashSet<int> { input };
        for (var grew = true; grew;)
        {
            grew = false;
            foreach (var e in all)
                if (e.Id != e.Parent && family.Contains(e.Parent)) grew |= family.Add(e.Id);
        }
        family.Remove(input);
        return all.Where(e => family.Contains(e.Id) && IsOutput(e.Name)).Select(e => e.Id).ToList();
    }

    private static bool IsOutput(string name) =>
        name.StartsWith("Plaxis", StringComparison.OrdinalIgnoreCase) && name.Contains("Output", StringComparison.OrdinalIgnoreCase);

    /// <summary>Holds the run's Output programs. Call it while Input is still open: afterwards nothing says who started them.</summary>
    public static IReadOnlyList<Process> Of(Process input)
    {
        var found = new List<Process>();
        try
        {
            var started = input.StartTime;
            foreach (var id in StartedBy(input.Id, Running()))
            {
                try
                {
                    var p = Process.GetProcessById(id);
                    // Windows reuses process numbers: an Output older than this Input was not started by it.
                    if (p.StartTime >= started) found.Add(p); else p.Dispose();
                }
                catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception) { }
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
        return found;
    }

    /// <summary>Closes them: asked first, ended when they don't. Returns how many are still open.</summary>
    public static int Close(IReadOnlyList<Process> outputs, int waitMs = 10000)
    {
        var open = 0;
        foreach (var p in outputs)
        {
            try
            {
                if (!p.HasExited)
                {
                    p.CloseMainWindow();
                    if (!p.WaitForExit(waitMs)) { p.Kill(entireProcessTree: true); p.WaitForExit(5000); }
                }
                if (!p.HasExited) open++;
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { open++; }
            finally { p.Dispose(); }
        }
        return open;
    }

    private static IReadOnlyList<Entry> Running()
    {
        var all = new List<Entry>();
        if (!OperatingSystem.IsWindows()) return all;
        var snapshot = CreateToolhelp32Snapshot(2 /* TH32CS_SNAPPROCESS */, 0);
        if (snapshot == new IntPtr(-1)) return all;
        try
        {
            var e = new PROCESSENTRY32 { dwSize = (uint)Marshal.SizeOf<PROCESSENTRY32>() };
            for (var more = Process32First(snapshot, ref e); more; more = Process32Next(snapshot, ref e))
                all.Add(new Entry((int)e.th32ProcessID, (int)e.th32ParentProcessID, e.szExeFile));
        }
        finally { CloseHandle(snapshot); }
        return all;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct PROCESSENTRY32
    {
        public uint dwSize, cntUsage, th32ProcessID;
        public IntPtr th32DefaultHeapID;
        public uint th32ModuleID, cntThreads, th32ParentProcessID;
        public int pcPriClassBase;
        public uint dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string szExeFile;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr CreateToolhelp32Snapshot(uint dwFlags, uint th32ProcessID);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, EntryPoint = "Process32FirstW")]
    private static extern bool Process32First(IntPtr hSnapshot, ref PROCESSENTRY32 lppe);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, EntryPoint = "Process32NextW")]
    private static extern bool Process32Next(IntPtr hSnapshot, ref PROCESSENTRY32 lppe);

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr hObject);
}
