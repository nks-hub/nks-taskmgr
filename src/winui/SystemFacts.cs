namespace NksTaskMgr.WinUI;

/// <summary>Windows edition, version and run time for Sestava and the CPU page; the registry values do not change while the system runs.</summary>
internal static class SystemFacts
{
    private static Dictionary<string, string>? fixedFacts;

    /// <summary>Time since Windows started, as days:hours:minutes:seconds like Task Manager.</summary>
    internal static string Uptime() => Uptime(TimeSpan.FromMilliseconds(Environment.TickCount64));

    internal static string Uptime(TimeSpan time) => $"{(int)time.TotalDays}:{time.Hours:00}:{time.Minutes:00}:{time.Seconds:00}";

    /// <summary>ProductName still says Windows 10 on Windows 11; build 22000 is the first Windows 11 release.</summary>
    internal static string ProductName(string product, string build) =>
        int.TryParse(build, out int number) && number >= 22000 && product.StartsWith("Windows 10", StringComparison.Ordinal) ? "Windows 11" + product[10..] : product;

    internal static void Check()
    {
        static void Require(bool value, string message) { if (!value) throw new InvalidOperationException(message); }
        Require(Uptime(new TimeSpan(2, 3, 4, 5)) == "2:03:04:05" && Uptime(TimeSpan.FromMinutes(59)) == "0:00:59:00" && Uptime(TimeSpan.FromDays(100)) == "100:00:00:00",
            "The uptime was not formatted as days:hours:minutes:seconds.");
        Require(ProductName("Windows 10 Pro", "22631") == "Windows 11 Pro" && ProductName("Windows 10 Pro", "19045") == "Windows 10 Pro"
            && ProductName("Windows 10 Pro", "22000") == "Windows 11 Pro" && ProductName("Windows 10 Pro", "21999") == "Windows 10 Pro"
            && ProductName("Windows Server 2022", "22631") == "Windows Server 2022" && ProductName("Windows 10 Pro", "") == "Windows 10 Pro",
            "The Windows 10 product name was not mapped to Windows 11 from build 22000.");
    }

    internal static Dictionary<string, string> Read()
    {
        fixedFacts ??= ReadFixed();
        var facts = new Dictionary<string, string>(fixedFacts) {
            ["Spuštěno"] = DateTime.Now.AddMilliseconds(-Environment.TickCount64).ToString("g", Loc.Culture),
            ["Doba provozu"] = Uptime()
        };
        return facts;
    }

    private static Dictionary<string, string> ReadFixed()
    {
        var facts = new Dictionary<string, string>();
        try {
            using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion");
            string product = key?.GetValue("ProductName") as string ?? "", build = key?.GetValue("CurrentBuildNumber") as string ?? "";
            product = ProductName(product, build);
            if (product.Length > 0) facts["Windows"] = product;
            if ((key?.GetValue("DisplayVersion") ?? key?.GetValue("ReleaseId")) is string version) facts["Verze"] = version;
            if (build.Length > 0) facts["Sestavení"] = key?.GetValue("UBR") is int revision ? build + "." + revision : build;
            if (key?.GetValue("InstallDate") is int installed && installed > 0)
                facts["Nainstalováno"] = DateTimeOffset.FromUnixTimeSeconds((uint)installed).LocalDateTime.ToString("d", Loc.Culture);
        } catch (Exception error) when (error is System.Security.SecurityException or UnauthorizedAccessException or IOException) { }
        facts["Architektura"] = System.Runtime.InteropServices.RuntimeInformation.OSArchitecture.ToString().ToLowerInvariant();
        facts["Název počítače"] = Environment.MachineName;
        return facts;
    }
}
