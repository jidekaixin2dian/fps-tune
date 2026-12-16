using System.Diagnostics.Eventing.Reader;
using System.IO;
using System.Management;
using FpsTune.Wpf.Core;

namespace FpsTune.Wpf.Services;

/// <summary>On-demand local data only. Do not read event message bodies or command lines.</summary>
internal static class StabilityDiagnostics
{
    internal sealed record PagingFile(string Name, uint Allocated, uint Used, uint Peak)
    {
        public double Percent => Allocated == 0 ? 0 : Math.Clamp(100d * Used / Allocated, 0, 100);
        public string Usage => Str.T("Str.HealthPageUse", Used, Allocated);
        public string HighWater => Str.T("Str.HealthPagePeak", Peak);
    }

    internal sealed record Incident(DateTime Time, string Provider, int Id, string Key, string? App)
    {
        public string When => Time.ToString("MM-dd  HH:mm:ss");
        public string Summary => Str.T(Key);
        public string Source => $"{Provider}  ·  {Id}";
    }

    internal sealed record Snapshot(MemorySnapshot? Memory, bool? Automatic, IReadOnlyList<PagingFile>? Files,
        (bool Off, string Text) Compression, IReadOnlyList<Incident> Events, bool Incomplete);

    internal static Snapshot Read(Func<MemorySnapshot> readMemory)
    {
        MemorySnapshot? memory = null;
        bool? auto = null;
        IReadOnlyList<PagingFile>? files = null;
        try { memory = readMemory(); } catch (Exception) { /* Independent partial results. */ }
        try
        {
            using var searcher = new ManagementObjectSearcher("SELECT AutomaticManagedPagefile FROM Win32_ComputerSystem");
            using var results = searcher.Get();
            foreach (ManagementObject row in results)
                using (row) auto = row["AutomaticManagedPagefile"] as bool?;
        }
        catch (Exception) { /* File usage is still meaningful without the policy. */ }
        try
        {
            using var searcher = new ManagementObjectSearcher("SELECT Name, AllocatedBaseSize, CurrentUsage, PeakUsage FROM Win32_PageFileUsage");
            using var results = searcher.Get();
            var rows = new List<PagingFile>();
            foreach (ManagementObject row in results)
                using (row) rows.Add(new((string)row["Name"], (uint)row["AllocatedBaseSize"], (uint)row["CurrentUsage"], (uint)row["PeakUsage"]));
            files = rows;
        }
        catch (Exception) { /* null = unknown, an empty list = no active file. */ }
        var events = new List<Incident>();
        var apps = ReadLog("Application", "(Provider[@Name='Application Error'] and EventID=1000) or (Provider[@Name='Application Hang'] and EventID=1002)", events);
        var system = ReadLog("System", "(Provider[@Name='Display'] and EventID=4101) or (Provider[@Name='Microsoft-Windows-Kernel-Power'] and EventID=41) or (Provider[@Name='Microsoft-Windows-WER-SystemErrorReporting'] and EventID=1001) or (Provider[@Name='Microsoft-Windows-Resource-Exhaustion-Detector'] and EventID=2004)", events);
        return new(memory, auto, files, MemoryCompression.Detect(), events, !apps || !system);
    }

    internal static Incident[] Recent(IEnumerable<Incident> events, DateTime now, int days) =>
        events.Where(e => e.Time >= now.AddDays(-days) && e.Time <= now)
            .OrderByDescending(e => e.Time).Take(24).ToArray();

    private static bool ReadLog(string log, string filter, List<Incident> events)
    {
        var path = $"*[System[TimeCreated[timediff(@SystemTime) <= 604800000] and ({filter})]]";
        try
        {
            using var reader = new EventLogReader(new EventLogQuery(log, PathType.LogName, path) { ReverseDirection = true });
            for (var i = 0; i < 24; i++)
            {
                using var record = reader.ReadEvent();
                if (record is null) break;
                if (record.TimeCreated is not DateTime time || record.ProviderName is not string provider) continue;
                var key = record.Id switch
                {
                    1000 => "Str.HealthCrash", 1002 => "Str.HealthHang", 41 => "Str.HealthPower",
                    1001 => "Str.HealthBugcheck", 4101 => "Str.HealthDisplay", 2004 => "Str.HealthLowMemory",
                    _ => null
                };
                if (key is null) continue;
                var app = log == "Application" ? Path.GetFileName(record.Properties.FirstOrDefault()?.Value as string) : null;
                events.Add(new(time, provider, record.Id, key, app));
            }
            return true;
        }
        catch (Exception ex) when (ex is EventLogException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return false;
        }
    }
}
