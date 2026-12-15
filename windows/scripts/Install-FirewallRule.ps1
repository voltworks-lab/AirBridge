<#
.SYNOPSIS
    Adds Inbound and Outbound Windows Defender Firewall allow rules for AirBridge.exe.
.PARAMETER ExePath
    Full path to AirBridge.exe. Auto-detects release/publish/bin paths if omitted.
#>
param(
    [string]$ExePath = ""
)

if ([string]::IsNullOrWhiteSpace($ExePath)) {
    $candidates = @(
        (Join-Path $PSScriptRoot "..\..\release\AirBridge.exe"),
        (Join-Path $PSScriptRoot "..\publish\AirBridge.exe"),
        (Join-Path $PSScriptRoot "..\release_build\AirBridge.exe"),
        (Join-Path $PSScriptRoot "..\AirBridge.Windows\bin\Release\net8.0-windows\win-x64\AirBridge.exe"),
        (Join-Path $PSScriptRoot "..\AirBridge.Windows\bin\Release\net8.0-windows\AirBridge.exe")
    )
    $ExePath = $candidates | Where-Object { Test-Path $_ } | Select-Object -First 1
}

if ([string]::IsNullOrWhiteSpace($ExePath) -or -not (Test-Path $ExePath)) {
    throw "Could not locate AirBridge.exe. Pass -ExePath <full-path-to-AirBridge.exe>."
}

$resolved = (Resolve-Path $ExePath -ErrorAction Stop).Path
netsh advfirewall firewall delete rule name="AirBridge Inbound" | Out-Null
netsh advfirewall firewall delete rule name="AirBridge Outbound" | Out-Null
netsh advfirewall firewall add rule name="AirBridge Inbound" dir=in action=allow program="$resolved" enable=yes profile=private,public remoteip=LocalSubnet
netsh advfirewall firewall add rule name="AirBridge Outbound" dir=out action=allow program="$resolved" enable=yes profile=private,public remoteip=LocalSubnet
Write-Host "AirBridge firewall rules added for: $resolved"
