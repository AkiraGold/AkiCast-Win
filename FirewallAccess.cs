using System.Diagnostics;

namespace AkiCastWin;

/* Inbound UDP allow rule via elevated --ensure-firewall (WASAPI bind alone skips the OS prompt). */
internal static class FirewallAccess
{
    private const string RuleName = "AkiCast";
    private const string EnsureArg = "--ensure-firewall";

    public static bool HandleElevatedInstallAndEnsure()
    {
        var args = Environment.GetCommandLineArgs();
        if (args.Any(a => string.Equals(a, EnsureArg, StringComparison.OrdinalIgnoreCase)))
        {
            var ok = AddRuleForCurrentExe();
            AppLog.Write($"firewall ensure-elevated ok={ok}");
            return true;
        }

        try
        {
            EnsureRule();
        }
        catch (Exception ex)
        {
            AppLog.Write($"firewall ensure failed: {ex.Message}");
        }
        return false;
    }

    public static void EnsureRule()
    {
        var exe = Environment.ProcessPath;
        if (string.IsNullOrEmpty(exe) || !File.Exists(exe))
            return;

        if (HasAllowRule(exe))
        {
            AppLog.Write("firewall: rule already present");
            return;
        }

        AppLog.Write("firewall: requesting elevation to add rule");
        var psi = new ProcessStartInfo
        {
            FileName = exe,
            Arguments = EnsureArg,
            Verb = "runas",
            UseShellExecute = true,
        };
        try
        {
            using var p = Process.Start(psi);
            p?.WaitForExit(30_000);
        }
        catch (Exception ex)
        {
            AppLog.Write($"firewall: elevation cancelled/failed: {ex.Message}");
        }
    }

    private static bool HasAllowRule(string exePath)
    {
        var psi = new ProcessStartInfo
        {
            FileName = "powershell",
            Arguments =
                "-NoProfile -Command \"" +
                "$p='" + EscapePs(exePath) + "'; " +
                "Get-NetFirewallApplicationFilter -ErrorAction SilentlyContinue | " +
                "Where-Object { $_.Program -and ([string]$_.Program).Equals($p, 'OrdinalIgnoreCase') } | " +
                "ForEach-Object { $_ | Get-NetFirewallRule } | " +
                "Where-Object { $_.Enabled -eq $true -and $_.Direction -eq 'Inbound' -and $_.Action -eq 'Allow' } | " +
                "Measure-Object | Select-Object -ExpandProperty Count\"",
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        try
        {
            using var p = Process.Start(psi);
            if (p is null) return false;
            var output = p.StandardOutput.ReadToEnd().Trim();
            p.WaitForExit(15_000);
            return int.TryParse(output, out var n) && n > 0;
        }
        catch (Exception ex)
        {
            AppLog.Write($"firewall: has-rule check failed: {ex.Message}");
            return false;
        }
    }

    private static bool AddRuleForCurrentExe()
    {
        var exe = Environment.ProcessPath;
        if (string.IsNullOrEmpty(exe)) return false;

        RunHidden("netsh", $"advfirewall firewall delete rule name=\"{RuleName}\"");

        var psi = new ProcessStartInfo
        {
            FileName = "netsh",
            Arguments =
                $"advfirewall firewall add rule name=\"{RuleName}\" dir=in action=allow " +
                $"program=\"{exe}\" enable=yes profile=any protocol=UDP",
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        try
        {
            using var p = Process.Start(psi);
            if (p is null) return false;
            p.WaitForExit(15_000);
            AppLog.Write($"firewall: netsh add exit={p.ExitCode}");
            return p.ExitCode == 0;
        }
        catch (Exception ex)
        {
            AppLog.Write($"firewall: netsh add failed: {ex.Message}");
            return false;
        }
    }

    private static void RunHidden(string fileName, string arguments)
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo
            {
                FileName = fileName,
                Arguments = arguments,
                UseShellExecute = false,
                CreateNoWindow = true,
            });
            p?.WaitForExit(10_000);
        }
        catch { }
    }

    private static string EscapePs(string s) => s.Replace("'", "''");
}
