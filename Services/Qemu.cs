using System.Diagnostics;
using System.Management;

namespace Shipbottle.Services;

public static class Qemu
{
    // QEMU runs from the "qemu" folder next to the app; it is never installed into Windows.
    public static string Folder => Path.Combine(AppContext.BaseDirectory, "qemu");
    public static string Exe => Path.Combine(Folder, "qemu-system-x86_64.exe");
    private static string ImgExe => Path.Combine(Folder, "qemu-img.exe");

    private static string FirmwareCode => Path.Combine(Folder, "share", "edk2-x86_64-code.fd");
    // Empty EFI variable store shipped with the app (from QEMU 11.1.0): newer QEMU builds no longer
    // include one, and it must match the 4 MB flash layout of edk2-x86_64-code.fd.
    private static string FirmwareVars => Path.Combine(AppContext.BaseDirectory, "Assets", "edk2-vars.fd");

    public static string? FindProblem()
    {
        foreach (var path in new[] { Exe, ImgExe, FirmwareCode, FirmwareVars })
        {
            if (!File.Exists(path)) return $"Not found: {path}";
        }
        return null;
    }

    public static bool IsHypervisorPlatformEnabled()
    {
        using var searcher = new ManagementObjectSearcher(@"root\cimv2",
            "SELECT InstallState FROM Win32_OptionalFeature WHERE Name = 'HypervisorPlatform'");
        foreach (ManagementBaseObject f in searcher.Get())
        {
            using (f) if (Convert.ToUInt32(f["InstallState"]) == 1) return true;
        }
        return false;
    }

    // Opens the disk read-only and reads its header; proves QEMU can reach the raw disk before
    // anything is changed.
    public static bool CanReadDisk(DiskInfo disk)
    {
        var psi = new ProcessStartInfo(ImgExe)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var a in new[] { "info", "-f", "raw", disk.DevicePath }) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi);
        if (p is null) return false;
        p.StandardOutput.ReadToEnd();
        p.StandardError.ReadToEnd();
        if (!p.WaitForExit(30_000)) { p.Kill(); return false; }
        return p.ExitCode == 0;
    }

    // Boots the Ubuntu installer straight from the ISO's kernel with the USB disk as the VM's only
    // disk. The internal disks are never attached, so the installer cannot see them.
    public static Process StartInstall(IsoImage iso, string isoPath, DiskInfo disk, string kernelArguments)
    {
        string sector = disk.LogicalSectorSize.ToString();
        var args = new[]
        {
            "-machine", "q35",
            "-m", "4096",
            "-smp", Math.Min(4, Environment.ProcessorCount).ToString(),
            "-accel", "whpx,kernel-irqchip=off",
            "-accel", "tcg",
            "-drive", $"if=pflash,format=raw,readonly=on,file={Escape(FirmwareCode)}",
            // EFI variables read-only too: the VM's UEFI keeps them in memory and writes no file.
            "-drive", $"if=pflash,format=raw,readonly=on,file={Escape(FirmwareVars)}",
            "-drive", $"file={Escape(disk.DevicePath)},format=raw,if=none,id=target",
            // Same sector size as the real disk, or the partition table would be read at the wrong place.
            "-device", $"virtio-blk-pci,drive=target,logical_block_size={sector},physical_block_size={sector}",
            "-drive", $"file={Escape(isoPath)},format=raw,media=cdrom,readonly=on",
            "-kernel", iso.KernelPath,
            "-initrd", iso.InitrdPath,
            "-append", kernelArguments,
            "-nic", "user,model=virtio-net-pci",
            "-display", "none",
            "-monitor", "none",
            "-serial", "stdio",
            "-no-reboot",
        };

        var psi = new ProcessStartInfo(Exe)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = Folder,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        return Process.Start(psi) ?? throw new InstallException("QEMU couldn't be started.");
    }

    // QEMU option values are comma-separated; a comma inside a path is escaped by doubling it.
    private static string Escape(string path) => path.Replace(",", ",,");
}
