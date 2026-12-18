#Requires -RunAsAdministrator
<#
.SYNOPSIS
    One-time setup inside the fresh Windows 11 VM before taking the CleanWin11 snapshot.

.DESCRIPTION
    1. Logs all output to C:\SparkyTest\prep_guest.log via Start-Transcript.
    2. Enables Windows built-in OpenSSH Server (sshd), firewall rule, and installs C:\SparkyTest\host_key.pub if present.
    3. Configures Windows Error Reporting LocalDumps for SparkyEdit.exe into C:\CrashDumps.
    4. Creates C:\SparkyTest\prep_done.txt and prints connection info.
#>

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

New-Item -ItemType Directory -Path "C:\SparkyTest" -Force | Out-Null
Start-Transcript -Path "C:\SparkyTest\prep_guest.log" -Force | Out-Null

try {
    function Write-Info([string]$Msg) {
        Write-Host "[SparkyGuest] $Msg" -ForegroundColor Cyan
    }

    Write-Info "1/5 Enabling OpenSSH Server..."
    $cap = Get-WindowsCapability -Online | Where-Object { $_.Name -like "OpenSSH.Server*" }
    if ($cap -and $cap.State -ne "Installed") {
        Add-WindowsCapability -Online -Name $cap.Name | Out-Null
    }
    Start-Service sshd
    Set-Service -Name sshd -StartupType Automatic

    $fwRule = Get-NetFirewallRule -Name "OpenSSH-Server-In-TCP" -ErrorAction SilentlyContinue
    if ($fwRule) {
        Enable-NetFirewallRule -Name "OpenSSH-Server-In-TCP" | Out-Null
    } else {
        New-NetFirewallRule -Name "OpenSSH-Server-In-TCP" -DisplayName "OpenSSH Server (sshd)" `
            -Enabled True -Direction Inbound -Protocol TCP -Action Allow -LocalPort 22 | Out-Null
    }

    Write-Info "2/5 Installing host SSH public key (if staged)..."
    $hostKeyPath = "C:\SparkyTest\host_key.pub"
    if (Test-Path -LiteralPath $hostKeyPath -PathType Leaf) {
        $pubKey = (Get-Content -LiteralPath $hostKeyPath -Raw).Trim()
        if ($pubKey) {
            $authFile = "C:\ProgramData\ssh\administrators_authorized_keys"
            New-Item -ItemType Directory -Path (Split-Path $authFile) -Force | Out-Null
            $existing = if (Test-Path $authFile) { Get-Content $authFile -Raw } else { "" }
            if ($existing -notlike "*$pubKey*") {
                Add-Content -Path $authFile -Value $pubKey -Encoding utf8
            }
            & icacls.exe $authFile /inheritance:r /grant "Administrators:F" /grant "SYSTEM:F" | Out-Null
            Write-Info "Installed SSH public key into $authFile"
        }
    }

    Write-Info "3/5 Configuring Windows Error Reporting LocalDumps for SparkyEdit.exe..."
    New-Item -ItemType Directory -Path "C:\CrashDumps" -Force | Out-Null

    $dumpKey = "HKLM:\SOFTWARE\Microsoft\Windows\Windows Error Reporting\LocalDumps\SparkyEdit.exe"
    New-Item -Path $dumpKey -Force | Out-Null
    New-ItemProperty -Path $dumpKey -Name "DumpFolder" -Value "C:\CrashDumps" -PropertyType ExpandString -Force | Out-Null
    New-ItemProperty -Path $dumpKey -Name "DumpType" -Value 2 -PropertyType DWord -Force | Out-Null
    New-ItemProperty -Path $dumpKey -Name "DumpCount" -Value 10 -PropertyType DWord -Force | Out-Null

    Write-Info "4/5 Setting PowerShell execution policy (RemoteSigned)..."
    try {
        Set-ExecutionPolicy -ExecutionPolicy RemoteSigned -Scope LocalMachine -Force -ErrorAction SilentlyContinue
    } catch {
        Write-Host "  (Skipped execution policy update: $($_.Exception.Message))" -ForegroundColor Yellow
    }

    Write-Info "5/5 Gathering VM connection info..."
    $ips = @(Get-NetIPAddress -AddressFamily IPv4 -ErrorAction SilentlyContinue |
        Where-Object { $_.IPAddress -ne "127.0.0.1" -and $_.IPAddress -notlike "169.254.*" } |
        Select-Object -ExpandProperty IPAddress)

    $gpus = @(Get-CimInstance Win32_VideoController | Select-Object -ExpandProperty Name)
    $primaryIp = if ($ips.Count -gt 0) { $ips[0] } else { "<VM_IP>" }

    $summary = @"
Timestamp: $(Get-Date -Format o)
Username : $env:USERNAME
IPv4(s)  : $($ips -join ', ')
GPU(s)   : $($gpus -join ', ')
"@
    Set-Content -Path "C:\SparkyTest\prep_done.txt" -Value $summary -Encoding utf8

    Write-Host ""
    Write-Host "=== Guest Prep Complete ===" -ForegroundColor Green
    Write-Host $summary
    Write-Host "Run this on your HOST machine to link tools/vm/vm_debug.py:" -ForegroundColor Yellow
    Write-Host "  python tools/vm/vm_debug.py init --host $primaryIp --user $env:USERNAME"
}
finally {
    Stop-Transcript | Out-Null
}
