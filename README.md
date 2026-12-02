# Shipbottle

Like a ship built inside a bottle: a portable Windows app that installs Ubuntu onto a chosen space on an external USB disk,
completely separate from the internal disks.

**Current state (stage 1):** user interface and USB disk list. Nothing is written to any disk.
The Install button is not wired up yet; the install step comes next.

Versions: .NET 11, Windows App SDK 2.7.0, Windows SDK BuildTools 10.0.28000.3231, System.Management 11.0.0.

## Development environment

- Windows 11
- .NET 11 SDK
- Visual Studio 2026 with the "WinUI application development" workload (recommended). The command line with only the .NET SDK also works.

## Build

```
dotnet publish Shipbottle.csproj -c Release -p:Platform=x64 -o out
```

The `out` folder is the portable app itself: nothing to install, and it creates no files while running.

When running from Visual Studio: the app requires administrator rights, so start Visual Studio as administrator
and pick the **Shipbottle (Unpackaged)** launch profile.

## QEMU folder

The app runs QEMU from a `qemu` folder next to it; QEMU is never installed into Windows.

1. Download the latest QEMU installer from https://qemu.weilnetz.de/w64/ (qemu.org → Download → Windows links here).
2. Open the installer with 7-Zip and extract its contents into `out\qemu\`.
   If that doesn't work: install QEMU, copy the contents of `C:\Program Files\qemu` into `out\qemu\`, then uninstall QEMU.
3. At minimum these must exist:

```
out\qemu\qemu-system-x86_64.exe
out\qemu\*.dll
out\qemu\share\edk2-x86_64-code.fd
out\qemu\share\edk2-i386-vars.fd
```

## Acceleration (once)

Run in an administrator PowerShell, then restart:

```
Enable-WindowsOptionalFeature -Online -FeatureName HypervisorPlatform
```
