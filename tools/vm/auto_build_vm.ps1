#Requires -RunAsAdministrator
<#
.SYNOPSIS
    Zero-click unattended builder for the SparkyEdit Windows 11 Pro + RTX 3090 GPU-P Hyper-V VM.

.DESCRIPTION
    Two-stage boot so Windows 11 OOBE never hangs on GPU-P:
      Stage 1: Applies Windows 11 Pro via DISM /Apply-Image + bcdboot, injects Unattend.xml + prep_guest.ps1
               + host SSH public key, boots WITHOUT GPU-P, and waits for SSH + prep_done.txt.
      Stage 2: Cleanly shuts down the VM, runs setup_hyperv_vm.ps1 -Action ConfigureGpuP (attaches RTX 3090
               GPU-P + copies host NVIDIA drivers offline), boots again, verifies SSH, and saves vm_config.local.json.
#>

[CmdletBinding()]
param(
    [string]$VmName = "SparkyTestWin11",
    [string]$VmRoot = "D:\HyperV\SparkyTestWin11",
    [string]$IsoPath = "D:\ISOs\Windows11_Client_x64_en-us_26300_9457.iso",
    [int]$MemoryGB = 8,
    [int]$CpuCount = 6,
    [int]$DiskGB = 80,
    [string]$GuestUser = "sparky",
    [string]$GuestPassword = "SparkyTest123!",
    [int]$WaitTimeoutSec = 600
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

Import-Module Hyper-V -Force -ErrorAction Stop

function Write-Info([string]$Msg) {
    Write-Host "[auto_build_vm] $Msg" -ForegroundColor Cyan
}

function Wait-ForGuestSsh([string]$Name, [string]$User, [int]$TimeoutSec, [bool]$RequirePrepDone) {
    $deadline = (Get-Date).AddSeconds($TimeoutSec)
    while ((Get-Date) -lt $deadline) {
        $ips = @((Hyper-V\Get-VMNetworkAdapter -VMName $Name -ErrorAction SilentlyContinue).IPAddresses |
            Where-Object { $_ -match '^\d+\.\d+\.\d+\.\d+$' -and $_ -notlike '169.254.*' })

        foreach ($ip in $ips) {
            $tcp = New-Object System.Net.Sockets.TcpClient
            try {
                $iar = $tcp.BeginConnect($ip, 22, $null, $null)
                if ($iar.AsyncWaitHandle.WaitOne(1500, $false) -and $tcp.Connected) {
                    $tcp.EndConnect($iar)
                    $remoteCmd = if ($RequirePrepDone) { "if exist C:\SparkyTest\prep_done.txt echo READY" } else { "echo READY" }
                    $probe = & ssh.exe -o BatchMode=yes -o StrictHostKeyChecking=accept-new -o ConnectTimeout=5 "$User@$ip" $remoteCmd 2>$null
                    if ($probe -match "READY") {
                        return $ip
                    }
                }
            }
            catch {
                # Still booting / provisioning
            }
            finally {
                $tcp.Close()
            }
        }
        Start-Sleep -Seconds 10
    }
    return $null
}

if (-not (Test-Path -LiteralPath $IsoPath -PathType Leaf)) {
    throw "ISO not found: $IsoPath"
}

$prepGuestSrc = Join-Path $PSScriptRoot "prep_guest.ps1"
if (-not (Test-Path -LiteralPath $prepGuestSrc -PathType Leaf)) {
    throw "Missing prep_guest.ps1 at $prepGuestSrc"
}
$setupScript = Join-Path $PSScriptRoot "setup_hyperv_vm.ps1"
if (-not (Test-Path -LiteralPath $setupScript -PathType Leaf)) {
    throw "Missing setup_hyperv_vm.ps1 at $setupScript"
}

$vmms = Get-Service -Name vmms -ErrorAction Stop
if ($vmms.Status -ne "Running") {
    Write-Info "Starting Hyper-V (vmms) service..."
    Start-Service -Name vmms
}

# Ensure host SSH keypair exists
$sshDir = Join-Path $env:USERPROFILE ".ssh"
$privKey = Join-Path $sshDir "id_ed25519"
$pubKey = Join-Path $sshDir "id_ed25519.pub"
if (-not (Test-Path -LiteralPath $pubKey -PathType Leaf)) {
    New-Item -ItemType Directory -Path $sshDir -Force | Out-Null
    Write-Info "Generating host SSH ed25519 keypair..."
    & ssh-keygen.exe -t ed25519 -N '""' -f $privKey | Out-Null
    if ($LASTEXITCODE -ne 0 -or -not (Test-Path -LiteralPath $pubKey)) {
        throw "ssh-keygen failed to create $pubKey"
    }
}

# Tear down any existing VM with the same name
$existingVm = Hyper-V\Get-VM -Name $VmName -ErrorAction SilentlyContinue
if ($existingVm) {
    Write-Info "Removing existing VM '$VmName' (state: $($existingVm.State))..."
    if ($existingVm.State -ne "Off") {
        Hyper-V\Stop-VM -Name $VmName -TurnOff -Force
    }
    Hyper-V\Remove-VM -Name $VmName -Force
}

$vhdxPath = Join-Path $VmRoot "$VmName.vhdx"
if (Test-Path -LiteralPath $vhdxPath) {
    Write-Info "Removing old VHDX: $vhdxPath"
    Remove-Item -LiteralPath $vhdxPath -Force
}
$vmSubDir = Join-Path $VmRoot $VmName
if (Test-Path -LiteralPath $vmSubDir) {
    Remove-Item -LiteralPath $vmSubDir -Recurse -Force
}
New-Item -ItemType Directory -Path $VmRoot -Force | Out-Null

Write-Info "Creating $DiskGB GB dynamic VHDX at $vhdxPath ..."
Hyper-V\New-VHD -Path $vhdxPath -SizeBytes ([int64]$DiskGB * 1GB) -Dynamic | Out-Null

$isoMounted = $false
$vhdMounted = $false

try {
    Write-Info "Mounting ISO: $IsoPath"
    Mount-DiskImage -ImagePath $IsoPath -PassThru | Out-Null
    $isoMounted = $true
    $isoDrive = $null
    for ($i = 0; $i -lt 10; $i++) {
        $vol = Get-DiskImage -ImagePath $IsoPath | Get-Volume -ErrorAction SilentlyContinue
        if ($vol -and $vol.DriveLetter) {
            $isoDrive = "$($vol.DriveLetter):"
            break
        }
        Start-Sleep -Seconds 1
    }
    if (-not $isoDrive) {
        throw "Could not determine drive letter for mounted ISO $IsoPath"
    }

    $wimPath = Join-Path $isoDrive "sources\install.wim"
    if (-not (Test-Path -LiteralPath $wimPath -PathType Leaf)) {
        $wimPath = Join-Path $isoDrive "sources\install.esd"
    }
    if (-not (Test-Path -LiteralPath $wimPath -PathType Leaf)) {
        throw "Neither sources\install.wim nor sources\install.esd found on $isoDrive"
    }

    $images = Get-WindowsImage -ImagePath $wimPath
    $proImg = $images | Where-Object { $_.ImageName -eq "Windows 11 Pro" } | Select-Object -First 1
    if (-not $proImg) {
        $proImg = $images | Select-Object -First 1
    }
    $imgIndex = [int]$proImg.ImageIndex
    Write-Info "Selected Windows image: '$($proImg.ImageName)' (Index $imgIndex) from $wimPath"

    Write-Info "Mounting VHDX and partitioning GPT (EFI + MSR + Windows)..."
    $mountedVhd = Hyper-V\Mount-VHD -Path $vhdxPath -PassThru
    $vhdMounted = $true
    $diskNum = $mountedVhd.Number

    Initialize-Disk -Number $diskNum -PartitionStyle GPT

    $efiPart = New-Partition -DiskNumber $diskNum -Size 260MB -GptType "{c12a7328-f81f-11d2-ba4b-00a0c93ec93b}" -AssignDriveLetter
    Format-Volume -Partition $efiPart -FileSystem FAT32 -NewFileSystemLabel "System" -Confirm:$false | Out-Null
    $efiDrive = "$($efiPart.DriveLetter):"

    New-Partition -DiskNumber $diskNum -Size 16MB -GptType "{e3c9e316-0b5c-4db8-817d-f92df00215ae}" | Out-Null

    $winPart = New-Partition -DiskNumber $diskNum -UseMaximumSize -AssignDriveLetter
    Format-Volume -Partition $winPart -FileSystem NTFS -NewFileSystemLabel "Windows" -Confirm:$false | Out-Null
    $winDrive = "$($winPart.DriveLetter):"

    Write-Info "EFI=$efiDrive, Windows=$winDrive. Applying image via DISM (this takes ~1-2 minutes)..."
    & dism.exe /Apply-Image /ImageFile:"$wimPath" /Index:$imgIndex /ApplyDir:"$winDrive\"
    if ($LASTEXITCODE -ne 0) {
        throw "dism.exe /Apply-Image failed with exit code $LASTEXITCODE"
    }

    Write-Info "Writing UEFI boot files with bcdboot..."
    & bcdboot.exe "$winDrive\Windows" /s $efiDrive /f UEFI
    if ($LASTEXITCODE -ne 0) {
        throw "bcdboot.exe failed with exit code $LASTEXITCODE"
    }

    Write-Info "Injecting Unattend.xml..."
    $pantherDir = "$winDrive\Windows\Panther"
    New-Item -ItemType Directory -Path $pantherDir -Force | Out-Null
    $unattendXml = @"
<?xml version="1.0" encoding="utf-8"?>
<unattend xmlns="urn:schemas-microsoft-com:unattend">
  <settings pass="specialize">
    <component name="Microsoft-Windows-Shell-Setup" processorArchitecture="amd64" publicKeyToken="31bf3856ad364e35" language="neutral" versionScope="nonSxS" xmlns:wcm="http://schemas.microsoft.com/WMIConfig/2002/State" xmlns:xsi="http://www.w3.org/2001/XMLSchema-instance">
      <ComputerName>$VmName</ComputerName>
      <TimeZone>UTC</TimeZone>
      <RegisteredOwner>Sparky</RegisteredOwner>
      <RegisteredOrganization>SparkyEdit</RegisteredOrganization>
    </component>
  </settings>
  <settings pass="oobeSystem">
    <component name="Microsoft-Windows-International-Core" processorArchitecture="amd64" publicKeyToken="31bf3856ad364e35" language="neutral" versionScope="nonSxS" xmlns:wcm="http://schemas.microsoft.com/WMIConfig/2002/State" xmlns:xsi="http://www.w3.org/2001/XMLSchema-instance">
      <InputLocale>en-US</InputLocale>
      <SystemLocale>en-US</SystemLocale>
      <UILanguage>en-US</UILanguage>
      <UserLocale>en-US</UserLocale>
    </component>
    <component name="Microsoft-Windows-Shell-Setup" processorArchitecture="amd64" publicKeyToken="31bf3856ad364e35" language="neutral" versionScope="nonSxS" xmlns:wcm="http://schemas.microsoft.com/WMIConfig/2002/State" xmlns:xsi="http://www.w3.org/2001/XMLSchema-instance">
      <OOBE>
        <HideEULAPage>true</HideEULAPage>
        <HideLocalAccountScreen>true</HideLocalAccountScreen>
        <HideOEMRegistrationScreen>true</HideOEMRegistrationScreen>
        <HideOnlineAccountScreens>true</HideOnlineAccountScreens>
        <HideWirelessSetupInOOBE>true</HideWirelessSetupInOOBE>
        <ProtectYourPC>3</ProtectYourPC>
      </OOBE>
      <UserAccounts>
        <LocalAccounts>
          <LocalAccount wcm:action="add">
            <Name>$GuestUser</Name>
            <Group>Administrators</Group>
            <Password>
              <Value>$GuestPassword</Value>
              <PlainText>true</PlainText>
            </Password>
          </LocalAccount>
        </LocalAccounts>
      </UserAccounts>
      <AutoLogon>
        <Enabled>true</Enabled>
        <LogonCount>999</LogonCount>
        <Username>$GuestUser</Username>
        <Password>
          <Value>$GuestPassword</Value>
          <PlainText>true</PlainText>
        </Password>
      </AutoLogon>
      <FirstLogonCommands>
        <SynchronousCommand wcm:action="add">
          <Order>1</Order>
          <CommandLine>powershell.exe -NoProfile -ExecutionPolicy Bypass -File C:\SparkyTest\prep_guest.ps1</CommandLine>
          <Description>Prep SparkyEdit test guest</Description>
        </SynchronousCommand>
      </FirstLogonCommands>
    </component>
  </settings>
</unattend>
"@
    Set-Content -Path (Join-Path $pantherDir "Unattend.xml") -Value $unattendXml -Encoding utf8

    Write-Info "Staging prep_guest.ps1 and host SSH public key into $winDrive\SparkyTest\..."
    $guestStage = "$winDrive\SparkyTest"
    New-Item -ItemType Directory -Path $guestStage -Force | Out-Null
    Copy-Item -LiteralPath $prepGuestSrc -Destination (Join-Path $guestStage "prep_guest.ps1") -Force
    Copy-Item -LiteralPath $pubKey -Destination (Join-Path $guestStage "host_key.pub") -Force
}
finally {
    if ($vhdMounted) {
        Write-Info "Dismounting VHDX..."
        Hyper-V\Dismount-VHD -Path $vhdxPath -ErrorAction SilentlyContinue
    }
    if ($isoMounted) {
        Write-Info "Dismounting ISO..."
        Dismount-DiskImage -ImagePath $IsoPath -ErrorAction SilentlyContinue
    }
}

Write-Info "Stage 1: Creating Gen 2 Hyper-V VM '$VmName' (without GPU-P for clean OOBE)..."
$ramBytes = [int64]$MemoryGB * 1GB
Hyper-V\New-VM -Name $VmName `
    -Generation 2 `
    -MemoryStartupBytes $ramBytes `
    -VHDPath $vhdxPath `
    -Path $VmRoot `
    -SwitchName "Default Switch" | Out-Null

Hyper-V\Set-VM -Name $VmName `
    -ProcessorCount $CpuCount `
    -AutomaticCheckpointsEnabled $false `
    -CheckpointType Standard `
    -AutomaticStopAction TurnOff

Hyper-V\Set-VMMemory -VMName $VmName -DynamicMemoryEnabled $false -StartupBytes $ramBytes
Hyper-V\Set-VMFirmware -VMName $VmName -EnableSecureBoot On -SecureBootTemplate "MicrosoftWindows"
Hyper-V\Set-VMKeyProtector -VMName $VmName -NewLocalKeyProtector
Hyper-V\Enable-VMTPM -VMName $VmName

Write-Info "Starting VM '$VmName' for Stage 1 (waiting up to ${WaitTimeoutSec}s for OOBE + OpenSSH)..."
Hyper-V\Start-VM -Name $VmName

$readyIp = Wait-ForGuestSsh -Name $VmName -User $GuestUser -TimeoutSec $WaitTimeoutSec -RequirePrepDone $true
if (-not $readyIp) {
    throw "Stage 1 timed out after ${WaitTimeoutSec}s waiting for '$VmName' to finish first-boot provisioning and respond on SSH."
}
Write-Info "Stage 1 complete! Guest responded on SSH at $readyIp."

Write-Info "Stage 2: Shutting down VM cleanly to attach RTX 3090 GPU-P..."
Hyper-V\Stop-VM -Name $VmName -Force
$stopDeadline = (Get-Date).AddSeconds(90)
while ((Hyper-V\Get-VM -Name $VmName).State -ne "Off" -and (Get-Date) -lt $stopDeadline) {
    Start-Sleep -Seconds 2
}
if ((Hyper-V\Get-VM -Name $VmName).State -ne "Off") {
    Hyper-V\Stop-VM -Name $VmName -TurnOff -Force
}

& $setupScript -Action ConfigureGpuP -VmName $VmName

Write-Info "Starting VM '$VmName' with RTX 3090 GPU-P and waiting up to 180s for SSH..."
Hyper-V\Start-VM -Name $VmName
$readyIp = Wait-ForGuestSsh -Name $VmName -User $GuestUser -TimeoutSec 180 -RequirePrepDone $true
if (-not $readyIp) {
    throw "Stage 2 timed out waiting for '$VmName' to respond on SSH after attaching GPU-P."
}

$cfgPath = Join-Path $PSScriptRoot "vm_config.local.json"
$cfgObj = [ordered]@{
    host        = $readyIp
    user        = $GuestUser
    port        = 22
    install_dir = "C:\Program Files\SparkyEdit"
}
($cfgObj | ConvertTo-Json -Depth 2) | Set-Content -Path $cfgPath -Encoding utf8

Write-Host ""
Write-Info "VM '$VmName' is READY with RTX 3090 GPU-P! IP=$readyIp, User=$GuestUser"
Write-Info "Saved config to $cfgPath"
