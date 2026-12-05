namespace PartitionTW.Core;

// Cleanup must run before saving failure records or invoking callbacks: either can fail.
internal static class WinReFinalizer
{
    public static string Finish(IRecoveryProvider recovery, bool restore, Action<string>? progress)
    {
        var details = new List<string>();
        if (restore)
        {
            var needsEnable = true;
            try { needsEnable = !WinReInfo.Parse(recovery.WinReInfo()).Enabled; }
            catch (Exception ex) { details.Add($"WinRE status query: {ex.Message}"); }
            if (needsEnable)
                try { recovery.EnableWinRe(); }
                catch (Exception ex) { details.Add($"WinRE enable: {ex.Message}"); }
        }
        string status;
        try
        {
            var raw = recovery.WinReInfo();
            var info = WinReInfo.Parse(raw);
            status = info.Enabled ? "WinRE: Enabled" : "WinRE: Disabled";
            details.Add(raw);
        }
        catch (Exception ex) { status = "WinRE: Unknown"; details.Add(ex.Message); }
        try { progress?.Invoke($"{status}{Environment.NewLine}{string.Join(Environment.NewLine, details)}"); }
        catch { /* A reporting failure must not prevent cleanup or the result. */ }
        return status;
    }
}
