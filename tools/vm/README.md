# SparkyEdit Fresh Windows 11 VM Testing & Debugging Guide

This workflow lets **you** test SparkyEdit interactively in a clean Windows 11 VM (with a real partitioned **RTX 3090** via Hyper-V GPU-P) while **the AI assistant** can deploy installers, run CLI self-tests, and pull logs, Windows Event Viewer errors, and native `.dmp` crash dumps over SSH.

> [!IMPORTANT]
> **Do NOT use Hyper-V Quick Create's "Windows 11 development environment" image.** It comes preinstalled with Visual Studio, .NET SDKs, and VC++ runtimes, which hides missing-dependency bugs that real users hit. Use a clean Windows 11 x64 ISO instead.
>
> All VM files default to `D:\HyperV\SparkyTestWin11` so we don't fill `C:\`.

---

## One-time setup

### 1. Create the VM (Admin PowerShell on Host)

Download a clean Windows 11 x64 ISO (e.g. from Microsoft's Windows 11 download page) and save it on `D:\` or `F:\`, then run:

```powershell
.\tools\vm\setup_hyperv_vm.ps1 -Action Create -IsoPath "D:\ISOs\Win11_x64.iso"
```

1. Open **Hyper-V Manager** (`virtmgmt.msc`), connect to `SparkyTestWin11`, and start it.
2. Install Windows 11 using a **local account** (do **not** install Visual Studio, .NET SDK, or Python).
3. Once you reach the Windows 11 desktop, **shut down** the VM completely.

### 2. Attach RTX 3090 GPU-P (Admin PowerShell on Host)

With the VM **Off**, run:

```powershell
.\tools\vm\setup_hyperv_vm.ps1 -Action ConfigureGpuP
```

This configures static memory + MMIO space, attaches the GPU-P adapter, and copies your host NVIDIA driver files into the guest VHDX offline.

### 3. Prepare the Guest & Take the Clean Snapshot

1. Start `SparkyTestWin11` and sign in.
2. Open **Device Manager → Display adapters** and confirm your **RTX 3090** appears.
3. Copy `tools\vm\prep_guest.ps1` into the VM (e.g. via clipboard/Enhanced Session or shared folder) and run it in an **Administrator PowerShell**:
   ```powershell
   .\prep_guest.ps1
   ```
   This enables OpenSSH Server (`sshd`), configures Windows Error Reporting `LocalDumps` (`C:\CrashDumps`), and prints the VM's IPv4 address and username.
4. **Shut down the VM** and take your clean baseline snapshot on the host (Admin PowerShell):
   ```powershell
   .\tools\vm\setup_hyperv_vm.ps1 -Action Snapshot -SnapshotName CleanWin11 -UseVhdxBackup
   ```
   *(If Hyper-V `Checkpoint-VM` succeeds without `-UseVhdxBackup`, you can omit `-UseVhdxBackup`, though `-UseVhdxBackup` always works reliably with GPU-P.)*

### 4. Link Host Debug Helper

Start the VM, then on the **host** run:

```powershell
python tools/vm/vm_debug.py init --host <VM_IP> --user <VM_USER>
python tools/vm/vm_debug.py ping
```

---

## Collaborative Test & Debug Loop

1. **Build the installer on the host:**
   ```powershell
   python tools/build_installer.py --version 1.0.2
   ```
2. **Deploy to the VM** (and optionally upload a sample video):
   ```powershell
   python tools/vm/vm_debug.py deploy --media C:\path\to\sample.mp4
   ```
3. **Test interactively:** Double-click the installer in `C:\SparkyTest\` inside the VM and test SparkyEdit like a real user (or run `python tools/vm/vm_debug.py install --silent`).
4. **Run automated self-tests inside the VM:**
   ```powershell
   python tools/vm/vm_debug.py selftest --media C:\SparkyTest\sample.mp4
   ```
5. **If anything errors or crashes:** Tell the assistant what happened, or run:
   ```powershell
   python tools/vm/vm_debug.py collect
   ```
   This pulls `diagnostics.txt`, `eventlog.txt`, SparkyEdit's `%LOCALAPPDATA%\SparkyEdit` logs, and any `.dmp` files from `C:\CrashDumps` into `tools/vm/collected/<timestamp>/` for debugging against host `.pdb` symbols.
6. **Reset to clean OS for the next build** (Admin PowerShell on Host, VM Off):
   ```powershell
   .\tools\vm\setup_hyperv_vm.ps1 -Action Revert -SnapshotName CleanWin11 -UseVhdxBackup
   ```
