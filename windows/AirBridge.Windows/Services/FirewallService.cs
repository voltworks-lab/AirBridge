using System.Diagnostics;
using AirBridge.Windows.Models;

namespace AirBridge.Windows.Services;

public sealed class FirewallService
{
    public const string InboundRuleName = "AirBridge Inbound";
    public const string OutboundRuleName = "AirBridge Outbound";
    public const string PortRuleName = "AirBridge Ports Inbound";
    public const string DiscoveryRuleName = "AirBridge Discovery Inbound";

    public static string GetCurrentExecutablePath()
    {
        return Environment.ProcessPath ?? Process.GetCurrentProcess().MainModule?.FileName ?? string.Empty;
    }

    public static (string InboundCommand, string OutboundCommand) BuildNetshAddCommands(string exePath)
    {
        string sanitized = exePath.Replace("\"", string.Empty);
        // remoteip=LocalSubnet keeps the rule usable on phone hotspots (often classified as
        // "Public" by Windows) while preventing non-LAN hosts from connecting.
        string inbound = $"advfirewall firewall add rule name=\"{InboundRuleName}\" dir=in action=allow program=\"{sanitized}\" enable=yes profile=private,public remoteip=LocalSubnet";
        string outbound = $"advfirewall firewall add rule name=\"{OutboundRuleName}\" dir=out action=allow program=\"{sanitized}\" enable=yes profile=private,public remoteip=LocalSubnet";
        return (inbound, outbound);
    }

    /// <summary>TCP rule for the transfer port, LAN-scoped like the program rules.</summary>
    public static string BuildPortRuleCommand(int serverPort)
    {
        int port = Math.Clamp(serverPort, 1024, 65535);
        return $"advfirewall firewall add rule name=\"{PortRuleName}\" dir=in action=allow protocol=TCP localport={port} enable=yes profile=private,public remoteip=LocalSubnet";
    }

    /// <summary>UDP rule for discovery beacons, LAN-scoped.</summary>
    public static string BuildDiscoveryRuleCommand()
    {
        return $"advfirewall firewall add rule name=\"{DiscoveryRuleName}\" dir=in action=allow protocol=UDP localport=57891 enable=yes profile=private,public remoteip=LocalSubnet";
    }

    public FirewallStatus CheckFirewallStatus(string? exePathOverride = null)
    {
        string exePath = exePathOverride ?? GetCurrentExecutablePath();
        bool inbound = DoesRuleExistForProgram(InboundRuleName, exePath);
        bool outbound = DoesRuleExistForProgram(OutboundRuleName, exePath);

        string summary = (inbound && outbound)
            ? "Windows Firewall rules active (Inbound & Outbound)"
            : !inbound && !outbound
                ? "Firewall rules missing — incoming phone transfers may be blocked"
                : !inbound
                    ? "Inbound Firewall rule missing — receiving files may be blocked"
                    : "Outbound Firewall rule missing";

        return new FirewallStatus
        {
            InboundRuleExists = inbound,
            OutboundRuleExists = outbound,
            ExePath = exePath,
            Summary = summary
        };
    }

    public async Task<bool> AddFirewallRulesElevatedAsync(string? exePathOverride = null, int serverPort = 57890)
    {
        string exePath = exePathOverride ?? GetCurrentExecutablePath();
        if (string.IsNullOrWhiteSpace(exePath))
        {
            return false;
        }

        // The elevated command is dispatched through cmd.exe. A '%' in the path would be
        // expanded as an environment variable and could break out of the quoted argument.
        if (exePath.Contains('%'))
        {
            return false;
        }

        var (inboundArgs, outboundArgs) = BuildNetshAddCommands(exePath);
        // Program rules alone are not enough: Windows can still block the port when a
        // hotspot comes up as a new "Public" network, so pin the ports explicitly.
        string script =
            $"netsh advfirewall firewall delete rule name=\"{InboundRuleName}\" >nul 2>&1 & " +
            $"netsh advfirewall firewall delete rule name=\"{OutboundRuleName}\" >nul 2>&1 & " +
            $"netsh advfirewall firewall delete rule name=\"{PortRuleName}\" >nul 2>&1 & " +
            $"netsh advfirewall firewall delete rule name=\"{DiscoveryRuleName}\" >nul 2>&1 & " +
            $"netsh {inboundArgs} & " +
            $"netsh {outboundArgs} & " +
            $"netsh {BuildPortRuleCommand(serverPort)} & " +
            $"netsh {BuildDiscoveryRuleCommand()}";

        var psi = new ProcessStartInfo
        {
            FileName = "cmd.exe",
            Arguments = $"/c {script}",
            Verb = "runas",
            UseShellExecute = true,
            WindowStyle = ProcessWindowStyle.Hidden
        };

        try
        {
            using var process = Process.Start(psi);
            if (process is null)
            {
                return false;
            }

            await process.WaitForExitAsync();
            return process.ExitCode == 0;
        }
        catch
        {
            return false;
        }
    }

    private static bool DoesRuleExistForProgram(string ruleName, string exePath)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "netsh",
                Arguments = $"advfirewall firewall show rule name=\"{ruleName}\" verbose",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };

            using var process = Process.Start(psi);
            if (process is null)
            {
                return false;
            }

            string output = process.StandardOutput.ReadToEnd();
            process.WaitForExit(3000);

            if (process.ExitCode != 0 || string.IsNullOrWhiteSpace(output))
            {
                return false;
            }

            if (string.IsNullOrWhiteSpace(exePath))
            {
                return output.Contains(ruleName, StringComparison.OrdinalIgnoreCase);
            }

            return output.Contains(exePath, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }
}
