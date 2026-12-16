<p align="center"><img src="Assets/Shipbottle.svg" width="128" alt="Shipbottle logo"></p>

# Shipbottle

Like a ship built inside a bottle: a portable Windows app that installs Ubuntu onto a chosen space on an external USB disk,
completely separate from the internal disks.

**Current state:** tested on real hardware with Ubuntu 26.04: installs (about 9 minutes without updates),
reinstalls over a previous install while keeping other partitions, and boots from the USB disk with the internal NVMe and SATA disks hidden.
Back up anything important on the USB disk before you install.

## How Install works

1. **Checks, before anything changes:** the `qemu` folder is complete, Windows Hypervisor Platform is on,
   the disk is still the USB disk you chose, QEMU can read it, the ISO is Ubuntu 24.04 or newer,
   and there is room for the two partitions.
2. **Confirmation:** a dialog lists exactly what will change on the disk. Nothing happens until you confirm.
3. **Disk preparation (Windows):** a previous Shipbottle install is removed; if needed, the NTFS partition
   at the end of the disk is shrunk (its files are kept); an EFI partition and a Linux partition are created.
   The autoinstall file is written to the EFI partition, which is labeled `CIDATA` for now.
4. **Install (QEMU):** the disk is taken offline in Windows and attached to a hidden virtual machine as its
   only disk, next to the ISO. Ubuntu's own installer runs unattended, formats only the two new partitions,
   adds `modprobe.blacklist=nvme,ahci`, and powers off. The disk is then brought back online.

Internal NVMe and SATA disks are hidden in Ubuntu by default. Under **Hide internal disks in Ubuntu** you can
uncheck some of them: at boot a small service (`shipbottle-disks`) turns the nvme and ahci drivers on and hides
again every disk except those, matched by serial number. Disks of other PCs stay hidden. IDE-mode, eMMC and
RAID-volume disks are not covered.

The internal disks are never attached to the virtual machine, and its UEFI is virtual, so the PC's own
boot entries are not touched. Nothing is written to the Windows disk.

## Logs

Every run writes a log to `data\logs` (nothing is written elsewhere).
When something goes wrong, the error message has a **Show log** button, and Advanced settings has
**Open logs folder**. Attach the newest `shipbottle-*.log` to a bug report.

The log contains the app version, the Windows version, every disk and partition Shipbottle sees
(names and sizes, not serial numbers), each check, every change it makes to the disk, the QEMU command line,
and the installer's full console output. Passwords and password hashes are never written.

## Tests

```
dotnet run --project Tests/Shipbottle.Tests.csproj
bash Tests/disks.sh
```

Checks password hashing against openssl's output, partition planning scenarios and the autoinstall file.
`Tests/disks.sh` runs on Linux or WSL: it checks which internal disks the boot script hides, on a fake `/sys`.
They run in CI before every release build.

Versions: .NET 11, Windows App SDK 2.7.0, Windows SDK BuildTools 10.0.28000.3231, System.Management 11.0.0.

## Download

Every push to `main` builds the app and publishes it on the
[Releases](https://github.com/mustafayurdakul/Shipbottle/releases) page as `Shipbottle-vX.Y.Z-win-x64.zip`.
Extract it anywhere and run `Shipbottle.exe`. Next to it is a `data` folder with the app itself and QEMU;
`Shipbottle.exe` only opens `data\Shipbottle.exe`.
Turn on acceleration once before the first install (see below).

## Development environment

- Windows 11
- .NET 11 SDK
- Visual Studio 2026 with the "WinUI application development" workload (recommended). The command line with only the .NET SDK also works.

## Build

```
dotnet publish Shipbottle.csproj -c Release -p:Platform=x64 -o out
```

The `out` folder is the portable app itself: nothing to install, and it creates no files while running.
Releases put it in a `data` folder and add a small launcher next to it (`Launcher`, built with Native AOT).

When running from Visual Studio: the app requires administrator rights, so start Visual Studio as administrator
and pick the **Shipbottle (Unpackaged)** launch profile.

## QEMU folder

The app runs QEMU from a `qemu` folder next to it; QEMU is never installed into Windows.
Releases include it (see `.github/workflows/release.yml`). For a build of your own:

1. Download the QEMU installer from https://qemu.weilnetz.de/w64/ (qemu.org → Download → Windows links here).
2. Open the installer with 7-Zip and extract its contents into a `qemu` folder next to `Shipbottle.exe`.
   If that doesn't work: install QEMU, copy the contents of `C:\Program Files\qemu` into that folder, then uninstall QEMU.
3. At minimum these must exist:

```
qemu\qemu-system-x86_64.exe
qemu\qemu-img.exe
qemu\*.dll
qemu\share\edk2-x86_64-code.fd
```

## Acceleration (once)

Run in an administrator PowerShell, then restart:

```
Enable-WindowsOptionalFeature -Online -FeatureName HypervisorPlatform
```

## Third-party software

Releases include QEMU 11.1.0 for Windows, built by Stefan Weil (https://qemu.weilnetz.de/w64/),
under the GNU General Public License v2. Source code: https://download.qemu.org/qemu-11.1.0.tar.xz

`Assets/edk2-vars.fd` is the empty UEFI variable store from QEMU 11.1.0 (`pc-bios/edk2-i386-vars.fd`),
part of EDK II; see `Assets/edk2-licenses.txt`.
