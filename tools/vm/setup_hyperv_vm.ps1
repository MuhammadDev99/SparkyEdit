#Requires -RunAsAdministrator
<#
.SYNOPSIS
    Manage the SparkyEdit clean Windows 11 Hyper-V test VM with GPU-P (RTX 3090).

.DESCRIPTION
    Defaults to D:\HyperV\SparkyTestWin11 (avoiding C: which has limited free space).
    Module-qualifies all Hyper-V cmdlets with Hyper-V\ to avoid collisions with VMware PowerCLI.
    Supports creating a Gen 2 Windows 11 VM, attaching GPU-P + copying host NVIDIA driver files
    offline into the guest VHDX, starting + opening vmconnect, taking/reverting snapshots
    (with VHDX backup fallback if Hyper-V blocks checkpoints on a GPU-P VM), and inspecting status.

.EXAMPLE
    .\tools\vm\setup_hyperv_vm.ps1 -Action Create -IsoPath "D:\ISOs\Windows11_Client_x64_en-us_26300_9457.iso" -Start
    .\tools\vm\setup_hyperv_vm.ps1 -Action ConfigureGpuP -Start
    .\tools\vm\setup_hyperv_vm.ps1 -Action Start
    .\tools\vm\setup_hyperv_vm.ps1 -Action Snapshot -SnapshotName CleanWin11 -UseVhdxBackup
    .\tools\vm\setup_hyperv_vm.ps1 -Action Revert -SnapshotName CleanWin11 -UseVhdxBackup
    .\tools\vm\setup_hyperv_vm.ps1 -Action Status
#>

[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [ValidateSet("Create", "ConfigureGpuP", "Start", "Snapshot", "Revert", "Status")]
    [string]$Action,

    [string]$VmName = "SparkyTestWin11",
    [string]$VmRoot = "D:\HyperV\SparkyTestWin11",
    [string]$IsoPath,
    [int]$MemoryGB = 8,
    [int]$CpuCount = 6,
    [int]$DiskGB = 80,
    [string]$SnapshotName = "CleanWin11",
    [switch]$Start,
    [switch]$UseVhdxBackup,
    [switch]$AllowSystemDrive
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

# Load Hyper-V explicitly and use Hyper-V\... everywhere so VMware PowerCLI cannot shadow Get-VM/New-VM/Start-VM.
Import-Module Hyper-V -Force -ErrorAction Stop

function Write-Info([string]$Msg) {
    Write-Host "[SparkyVM] $Msg" -ForegroundColor Cyan
}

function Write-Warn([string]$Msg) {
    Write-Host "[SparkyVM] WARNING: $Msg" -ForegroundColor Yellow
}

function Assert-DriveHasSpace([string]$TargetPath, [int]$RequiredFreeGB) {
    $root = [System.IO.Path]::GetPathRoot($TargetPath)
    if (-not $root) {
        throw "Could not determine drive root for path: $TargetPath"
    }
    $driveLetter = $root.TrimEnd('\', ':')
    if ($driveLetter -eq "C" -and -not $AllowSystemDrive) {
        throw "Refusing to place VM files on C:\ (use D:\ or F:\, or pass -AllowSystemDrive to override)."
    }
    $psDrive = Get-PSDrive -Name $driveLetter -PSProvider FileSystem -ErrorAction Stop
    $freeGB = [math]::Round($psDrive.Free / 1GB, 1)
    if ($freeGB -lt $RequiredFreeGB -and -not $AllowSystemDrive) {
        throw "Drive ${driveLetter}:\ only has $freeGB GB free (< $RequiredFreeGB GB). Choose a drive with more space (e.g. D:\ or F:\)."
    }
}

function Ensure-HyperVRunning {
    $svc = Get-Service -Name vmms -ErrorAction SilentlyContinue
    if (-not $svc) {
        throw "Hyper-V Virtual Machine Management service (vmms) is not installed."
    }
    if ($svc.Status -ne "Running") {
        Write-Info "Starting Hyper-V (vmms) service..."
        Start-Service -Name vmms
    }
}

function Get-PrimaryVhdxPath([string]$Name) {
    $vhd = Hyper-V\Get-VMHardDiskDrive -VMName $Name | Select-Object -First 1
    if (-not $vhd -or -not $vhd.Path) {
        throw "No VHDX attached to VM '$Name'."
    }
    return $vhd.Path
}

function Invoke-Start {
    $vm = Hyper-V\Get-VM -Name $VmName -ErrorAction Stop
    if ($vm.State -ne "Running") {
        Write-Info "Starting VM '$VmName'..."
        Hyper-V\Start-VM -Name $VmName
    } else {
        Write-Info "VM '$VmName' is already running."
    }
    Write-Info "Opening Virtual Machine Connection (vmconnect.exe)..."
    Start-Process vmconnect.exe -ArgumentList "localhost", $VmName
}

function Invoke-Create {
    if (-not $IsoPath) {
        throw "-IsoPath is required for -Action Create (use a clean Windows 11 x64 ISO, NOT Quick Create's Win11 Dev Environment)."
    }
    if (-not (Test-Path -LiteralPath $IsoPath -PathType Leaf)) {
        throw "ISO file not found: $IsoPath"
    }
    if (Hyper-V\Get-VM -Name $VmName -ErrorAction SilentlyContinue) {
        throw "VM '$VmName' already exists. Remove it first or choose a different -VmName."
    }

    Assert-DriveHasSpace -TargetPath $VmRoot -RequiredFreeGB 40

    $vhdxPath = Join-Path $VmRoot "$VmName.vhdx"
    New-Item -ItemType Directory -Path $VmRoot -Force | Out-Null

    Write-Info "Creating Gen 2 VM '$VmName' in '$VmRoot' ($CpuCount vCPUs, $MemoryGB GB static RAM, $DiskGB GB dynamic VHDX)..."
    $ramBytes = [int64]$MemoryGB * 1GB
    $diskBytes = [int64]$DiskGB * 1GB

    Hyper-V\New-VM -Name $VmName `
        -Generation 2 `
        -MemoryStartupBytes $ramBytes `
        -NewVHDPath $vhdxPath `
        -NewVHDSizeBytes $diskBytes `
        -Path $VmRoot `
        -SwitchName "Default Switch" | Out-Null

    Hyper-V\Set-VM -Name $VmName `
        -ProcessorCount $CpuCount `
        -AutomaticCheckpointsEnabled $false `
        -CheckpointType Standard

    # GPU-P requires static memory (DynamicMemoryEnabled = $false)
    Hyper-V\Set-VMMemory -VMName $VmName -DynamicMemoryEnabled $false -StartupBytes $ramBytes

    # Windows 11 requires TPM 2.0 + Secure Boot
    Hyper-V\Set-VMFirmware -VMName $VmName -EnableSecureBoot On -SecureBootTemplate "MicrosoftWindows"
    Hyper-V\Set-VMKeyProtector -VMName $VmName -NewLocalKeyProtector
    Hyper-V\Enable-VMTPM -VMName $VmName

    $dvd = Hyper-V\Add-VMDvdDrive -VMName $VmName -Path $IsoPath -Passthru
    Hyper-V\Set-VMFirmware -VMName $VmName -FirstBootDevice $dvd

    Write-Host ""
    Write-Info "VM '$VmName' created!"
    Write-Host "Next steps:" -ForegroundColor Green
    Write-Host "  1. Click inside the VM window and press any key when prompted to boot from CD/DVD."
    Write-Host "  2. Install Windows 11 (create a local account; do NOT install Visual Studio, .NET SDK, or Python)."
    Write-Host "  3. After reaching the desktop, shut down the VM completely."
    Write-Host "  4. Run: .\tools\vm\setup_hyperv_vm.ps1 -Action ConfigureGpuP -VmName $VmName -Start"

    if ($Start) {
        Invoke-Start
    }
}

function Invoke-ConfigureGpuP {
    $vm = Hyper-V\Get-VM -Name $VmName -ErrorAction Stop
    if ($vm.State -ne "Off") {
        throw "VM '$VmName' must be Off before configuring GPU-P (current state: $($vm.State)). Shut it down first."
    }

    $gpus = @(Hyper-V\Get-VMHostPartitionableGpu -ErrorAction SilentlyContinue)
    if ($gpus.Count -eq 0) {
        throw "No partitionable GPU found via Get-VMHostPartitionableGpu. Ensure GPU-P is supported and drivers are up to date."
    }
    Write-Info "Host partitionable GPU(s) detected: $($gpus.Name -join ', ')"

    Write-Info "Configuring VM memory/MMIO and GPU-P adapter..."
    Hyper-V\Set-VMMemory -VMName $VmName -DynamicMemoryEnabled $false
    Hyper-V\Set-VM -Name $VmName `
        -GuestControlledCacheTypes $true `
        -LowMemoryMappedIoSpace 1GB `
        -HighMemoryMappedIoSpace 32GB `
        -AutomaticStopAction TurnOff

    $existing = Hyper-V\Get-VMGpuPartitionAdapter -VMName $VmName -ErrorAction SilentlyContinue
    if ($existing) {
        Write-Info "Removing existing GPU-P adapter to re-apply cleanly..."
        Hyper-V\Remove-VMGpuPartitionAdapter -VMName $VmName
    }

    Hyper-V\Add-VMGpuPartitionAdapter -VMName $VmName
    Hyper-V\Set-VMGpuPartitionAdapter -VMName $VmName `
        -MinPartitionVRAM 80000000 `
        -MaxPartitionVRAM 1000000000 `
        -OptimalPartitionVRAM 100000000 `
        -MinPartitionEncode 80000000 `
        -MaxPartitionEncode 1000000000 `
        -OptimalPartitionEncode 100000000 `
        -MinPartitionDecode 80000000 `
        -MaxPartitionDecode 1000000000 `
        -OptimalPartitionDecode 100000000 `
        -MinPartitionCompute 80000000 `
        -MaxPartitionCompute 1000000000 `
        -OptimalPartitionCompute 100000000

    $vhdxPath = Get-PrimaryVhdxPath -Name $VmName
    Write-Info "Mounting VHDX offline to copy host NVIDIA driver files: $vhdxPath"
    $mounted = Hyper-V\Mount-VHD -Path $vhdxPath -PassThru
    try {
        $diskNumber = $mounted.Number
        $partitions = Get-Partition -DiskNumber $diskNumber | Where-Object { $_.DriveLetter }
        $winDrive = $null
        foreach ($p in $partitions) {
            $candidate = "$($p.DriveLetter):"
            if (Test-Path "$candidate\Windows\System32\ntoskrnl.exe") {
                $winDrive = $candidate
                break
            }
        }
        if (-not $winDrive) {
            throw "Could not find an installed Windows partition inside '$vhdxPath'. Install Windows 11 first before running ConfigureGpuP."
        }

        $guestHostDriverRepo = "$winDrive\Windows\System32\HostDriverStore\FileRepository"
        New-Item -ItemType Directory -Path $guestHostDriverRepo -Force | Out-Null

        $hostRepo = "C:\Windows\System32\DriverStore\FileRepository"
        $nvDirs = @(Get-ChildItem -Path $hostRepo -Directory | Where-Object {
            $_.Name -like "nv_dispi*" -or $_.Name -like "nv_dispig*" -or $_.Name -like "nvlt*"
        })
        if ($nvDirs.Count -eq 0) {
            Write-Warn "No NVIDIA DriverStore folders (nv_dispi* / nv_dispig* / nvlt*) found in $hostRepo."
        } else {
            foreach ($dir in $nvDirs) {
                $dest = Join-Path $guestHostDriverRepo $dir.Name
                Write-Info "Copying driver package $($dir.Name) -> $dest"
                Copy-Item -Path $dir.FullName -Destination $dest -Recurse -Force
            }
        }

        $guestSys32 = "$winDrive\Windows\System32"
        $dllPatterns = @("nvapi64.dll", "nvcuda*.dll")
        foreach ($pattern in $dllPatterns) {
            Get-ChildItem -Path "C:\Windows\System32" -Filter $pattern -File -ErrorAction SilentlyContinue | ForEach-Object {
                Write-Info "Copying $($_.Name) -> $guestSys32"
                Copy-Item -Path $_.FullName -Destination (Join-Path $guestSys32 $_.Name) -Force
            }
        }
    }
    finally {
        Write-Info "Dismounting VHDX..."
        Hyper-V\Dismount-VHD -Path $vhdxPath
    }

    Write-Host ""
    Write-Info "GPU-P configuration complete!"
    Write-Host "Next steps:" -ForegroundColor Green
    Write-Host "  1. Open Device Manager -> Display adapters inside the VM and verify your NVIDIA RTX 3090 appears."
    Write-Host "  2. Run tools\vm\prep_guest.ps1 as Administrator inside the VM."
    Write-Host "  3. Shut down the VM and take your clean baseline snapshot:"
    Write-Host "     .\tools\vm\setup_hyperv_vm.ps1 -Action Snapshot -VmName $VmName -SnapshotName CleanWin11 -UseVhdxBackup"

    if ($Start) {
        Invoke-Start
    }
}

function Get-BackupVhdxPath([string]$Name, [string]$SnapName) {
    $vhdxPath = Get-PrimaryVhdxPath -Name $Name
    $snapDir = Join-Path (Split-Path -Parent $vhdxPath) "snapshots"
    return Join-Path $snapDir "$SnapName.vhdx"
}

function Invoke-Snapshot {
    $vm = Hyper-V\Get-VM -Name $VmName -ErrorAction Stop
    if ($UseVhdxBackup) {
        if ($vm.State -ne "Off") {
            throw "VM '$VmName' must be Off for -UseVhdxBackup."
        }
        $vhdxPath = Get-PrimaryVhdxPath -Name $VmName
        $backupPath = Get-BackupVhdxPath -Name $VmName -SnapName $SnapshotName
        New-Item -ItemType Directory -Path (Split-Path -Parent $backupPath) -Force | Out-Null
        Write-Info "Backing up VHDX to $backupPath ..."
        Copy-Item -LiteralPath $vhdxPath -Destination $backupPath -Force
        Write-Info "VHDX backup snapshot '$SnapshotName' saved."
        return
    }

    if ($vm.State -ne "Off") {
        Write-Warn "VM is currently $($vm.State). Shutting down first is recommended for GPU-P checkpoints."
    }

    try {
        Hyper-V\Checkpoint-VM -Name $VmName -SnapshotName $SnapshotName -ErrorAction Stop
        Write-Info "Hyper-V checkpoint '$SnapshotName' created for '$VmName'."
    }
    catch {
        Write-Warn "Hyper-V Checkpoint-VM failed (often happens when a GPU-P adapter is attached): $($_.Exception.Message)"
        Write-Host "Re-run with -UseVhdxBackup while the VM is Off to save a clean VHDX copy instead:" -ForegroundColor Yellow
        Write-Host "  .\tools\vm\setup_hyperv_vm.ps1 -Action Snapshot -VmName $VmName -SnapshotName $SnapshotName -UseVhdxBackup"
        throw
    }
}

function Invoke-Revert {
    $vm = Hyper-V\Get-VM -Name $VmName -ErrorAction Stop
    if ($UseVhdxBackup) {
        if ($vm.State -ne "Off") {
            throw "VM '$VmName' must be Off before restoring a VHDX backup."
        }
        $vhdxPath = Get-PrimaryVhdxPath -Name $VmName
        $backupPath = Get-BackupVhdxPath -Name $VmName -SnapName $SnapshotName
        if (-not (Test-Path -LiteralPath $backupPath -PathType Leaf)) {
            throw "Backup VHDX not found: $backupPath"
        }
        Write-Info "Restoring $backupPath -> $vhdxPath ..."
        Copy-Item -LiteralPath $backupPath -Destination $vhdxPath -Force
        Write-Info "Restored '$SnapshotName' VHDX backup."
        return
    }

    $snap = Hyper-V\Get-VMSnapshot -VMName $VmName -Name $SnapshotName -ErrorAction SilentlyContinue
    if (-not $snap) {
        $backupPath = Get-BackupVhdxPath -Name $VmName -SnapName $SnapshotName
        if (Test-Path -LiteralPath $backupPath -PathType Leaf) {
            throw "No Hyper-V checkpoint '$SnapshotName' found, but a VHDX backup exists at '$backupPath'. Re-run with -UseVhdxBackup while VM is Off."
        }
        throw "Checkpoint '$SnapshotName' not found for VM '$VmName'."
    }
    Hyper-V\Restore-VMSnapshot -VMSnapshot $snap -Confirm:$false
    Write-Info "Reverted '$VmName' to checkpoint '$SnapshotName'."
}

function Invoke-Status {
    $vm = Hyper-V\Get-VM -Name $VmName -ErrorAction SilentlyContinue
    if (-not $vm) {
        Write-Warn "VM '$VmName' does not exist."
        return
    }
    $mem = Hyper-V\Get-VMMemory -VMName $VmName
    $vhd = Hyper-V\Get-VMHardDiskDrive -VMName $VmName | Select-Object -First 1
    $gpu = Hyper-V\Get-VMGpuPartitionAdapter -VMName $VmName -ErrorAction SilentlyContinue
    $snaps = @(Hyper-V\Get-VMSnapshot -VMName $VmName -ErrorAction SilentlyContinue)
    $backupDir = if ($vhd -and $vhd.Path) { Join-Path (Split-Path -Parent $vhd.Path) "snapshots" } else { $null }
    $vhdxBackups = if ($backupDir -and (Test-Path $backupDir)) { @(Get-ChildItem -Path $backupDir -Filter "*.vhdx" | Select-Object -ExpandProperty BaseName) } else { @() }

    [PSCustomObject]@{
        Name            = $vm.Name
        State           = $vm.State
        CpuCount        = $vm.ProcessorCount
        StartupMemoryGB = [math]::Round($mem.Startup / 1GB, 1)
        DynamicMemory   = $mem.DynamicMemoryEnabled
        VhdxPath        = $vhd.Path
        GpuPartition    = [bool]$gpu
        Checkpoints     = if ($snaps.Count -gt 0) { ($snaps.Name -join ", ") } else { "(none)" }
        VhdxBackups     = if ($vhdxBackups.Count -gt 0) { ($vhdxBackups -join ", ") } else { "(none)" }
    } | Format-List
}

Ensure-HyperVRunning

switch ($Action) {
    "Create"        { Invoke-Create }
    "ConfigureGpuP" { Invoke-ConfigureGpuP }
    "Start"         { Invoke-Start }
    "Snapshot"      { Invoke-Snapshot }
    "Revert"        { Invoke-Revert }
    "Status"        { Invoke-Status }
}
