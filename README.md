<p align="center"><img src="Assets/Shipbottle.svg" width="128" alt="Shipbottle logo"></p>

<h1 align="center">Shipbottle</h1>

<p align="center">
Like a ship built inside a bottle: a portable Windows app that installs Ubuntu onto a chosen space<br>
on an external USB disk, completely separate from the internal disks.
</p>

<p align="center">
  <a href="https://github.com/mustafayurdakul/Shipbottle/releases/latest"><b>Download</b></a> ·
  <a href="#quick-start">Quick start</a> ·
  <a href="#how-install-works">How Install works</a> ·
  <a href="#for-developers">For developers</a>
</p>

<p align="center"><img src="docs/screenshot.png" width="440" alt="Shipbottle's window: Ubuntu ISO, target USB disk, space for Ubuntu with a partition bar and size slider, and the user"></p>

> [!NOTE]
> Tested on real hardware with Ubuntu 26.04: installs in about 9 minutes without updates, reinstalls over a
> previous install while keeping other partitions, and boots from the USB disk with the internal NVMe and SATA disks hidden.

> [!WARNING]
> Back up anything important on the USB disk before you install.

## Why Shipbottle

- **The install never touches the Windows disk.** Ubuntu's installer runs in a hidden virtual machine that sees only the USB disk and the ISO.
- **Other partitions on the USB disk stay.** An NTFS partition at the end of the disk is shrunk, and its files are kept.
- **Internal disks are hidden in Ubuntu.** Ubuntu on the USB disk can't see or change the PC's own disks.
- **Portable.** Nothing is installed into Windows. Logs are the only files it writes, in its own folder.

## Quick start

You need Windows with Windows Hypervisor Platform, administrator rights, an Ubuntu Desktop ISO (24.04 or newer)
and a USB disk.

1. **Turn on acceleration (once).** Run this in an administrator PowerShell, then restart:

   ```
   Enable-WindowsOptionalFeature -Online -FeatureName HypervisorPlatform
   ```

2. **Download.** Get `Shipbottle-vX.Y.Z-win-x64.zip` from [Releases](https://github.com/mustafayurdakul/Shipbottle/releases),
   extract it anywhere and run `Shipbottle.exe`.

3. **Fill in the steps.**

   | Step | What to choose |
   | --- | --- |
   | Ubuntu ISO | An Ubuntu Desktop ISO, 24.04 or newer. |
   | Target disk | The USB disk. The Windows disk and internal disks are never listed. |
   | Space for Ubuntu | How much of the disk Ubuntu gets. |
   | User | Username and password for Ubuntu. |

4. **Install.** A dialog lists exactly what will change on the disk. Nothing happens until you confirm.
   When it is done, boot the PC from the USB disk.

5. **Drivers (optional).** The installer runs in a virtual machine that can't see your graphics card, so drivers
   such as NVIDIA's are not installed. On the first boot, connect to the internet, run this and restart:

   ```
   sudo ubuntu-drivers install
   ```

**Advanced settings** has the EFI partition size, the autoinstall file, an option to download updates during the
install (off by default: faster, and works without internet), **Additional packages** to install (such as `unzip`;
they need internet during the install, so updates are downloaded too; a name Ubuntu doesn't know stops the install),
and **Open logs folder**.

## How Install works

1. **Checks, before anything changes:** the `qemu` folder is complete, Windows Hypervisor Platform is on,
   the disk is still the USB disk you chose, neither the ISO nor Shipbottle is on it, QEMU can read it,
   the ISO is Ubuntu 24.04 or newer, and there is room for the two partitions.
2. **Confirmation:** a dialog lists exactly what will change on the disk. Nothing happens until you confirm.
3. **Disk preparation (Windows):** a previous Shipbottle install is removed; if needed, the NTFS partition
   at the end of the disk is shrunk (its files are kept); an EFI partition and a Linux partition are created.
   The autoinstall file is written to the EFI partition, which is labeled `CIDATA` for now.
4. **Install (QEMU):** the disk is taken offline in Windows and attached to a hidden virtual machine as its
   only disk, next to the ISO. Ubuntu's own installer runs unattended, formats only the two new partitions,
   installs any additional packages, adds `modprobe.blacklist=nvme,ahci`, and powers off. The disk is then brought back online.

The internal disks are never attached to the virtual machine, and its UEFI is virtual, so the PC's own
boot entries are not touched.

## Hiding internal disks

Ubuntu starts with the `nvme` and `ahci` drivers off, so internal NVMe and SATA disks are always hidden.

Not covered: disks with the BIOS in IDE mode and eMMC disks may stay visible in Ubuntu.

> [!WARNING]
> This setting is added at the very end of the install. If the install fails, for example because an additional
> package isn't found, don't boot from the USB disk: that Ubuntu may see the internal disks. Run Install again.

## Logs

Every run writes a log to `data\logs`. When something goes wrong, the error message has a **Show log** button.
Attach the newest `shipbottle-*.log` to a bug report.

The log has the app and Windows versions, every disk and partition Shipbottle sees (names and sizes, not serial
numbers), each check, every change it makes to the disk, the QEMU command line and the installer's full console
output. Passwords and password hashes are never written.

## For developers

### Development environment

- Windows 11
- .NET 11 SDK
- Visual Studio 2026 with the "WinUI application development" workload (recommended). The command line with only the .NET SDK also works.

Versions: .NET 11, Windows App SDK 2.7.0, Windows SDK BuildTools 10.0.28000.3231, System.Management 11.0.0.

### Build

```
dotnet publish Shipbottle.csproj -c Release -p:Platform=x64 -o out
```

The `out` folder is the portable app itself: nothing to install, and it creates no files while running.

The app requires administrator rights. To run it from Visual Studio, start Visual Studio as administrator
and pick the **Shipbottle (Unpackaged)** launch profile.

### QEMU folder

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

### Tests

```
dotnet run --project Tests/Shipbottle.Tests.csproj
```

Checks password hashing against openssl's output, partition planning, the autoinstall file and log redaction.
They run in CI before every release build.

### Releases

Every push to `main` runs the tests, builds the app and publishes it on the
[Releases](https://github.com/mustafayurdakul/Shipbottle/releases) page as `Shipbottle-vX.Y.Z-win-x64.zip`.
The zip has `Shipbottle.exe` and a `data` folder with the app itself and QEMU. `Shipbottle.exe` is a small
launcher (`Launcher`, built with Native AOT) that only opens `data\Shipbottle.exe`.

## Third-party software

Releases include QEMU 11.1.0 for Windows, built by Stefan Weil (https://qemu.weilnetz.de/w64/),
under the GNU General Public License v2. Source code: https://download.qemu.org/qemu-11.1.0.tar.xz

`Assets/edk2-vars.fd` is the empty UEFI variable store from QEMU 11.1.0 (`pc-bios/edk2-i386-vars.fd`),
part of EDK II; see `Assets/edk2-licenses.txt`.
