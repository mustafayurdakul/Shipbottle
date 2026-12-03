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
        uint state = 0;
        foreach (ManagementBaseObject f in searcher.Get())
        {
            using (f) state = Convert.ToUInt32(f["InstallState"]);
        }
        Log.Info($"Windows Hypervisor Platform install state: {state} (1 = enabled)");
        return state == 1;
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
        var stderr = p.StandardError.ReadToEndAsync();
        string stdout = p.StandardOutput.ReadToEnd();
        if (!p.WaitForExit(30_000)) { p.Kill(); Log.Error("qemu-img info timed out"); return false; }
        Log.Block($"qemu-img info {disk.DevicePath} exited with {p.ExitCode}", (stdout + stderr.Result).Trim());
        return p.ExitCode == 0;
    }

    // First line of "qemu-system-x86_64 --version", for the log.
    public static string Version()
    {
        try
        {
            var psi = new ProcessStartInfo(Exe, "--version")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
            };
            using var p = Process.Start(psi);
            string text = p?.StandardOutput.ReadToEnd() ?? "";
            p?.WaitForExit(10_000);
            return text.Split('\n')[0].Trim();
        }
        catch (Exception ex)
        {
            return $"unknown ({ex.Message})";
        }
    }

    // Boots the Ubuntu installer straight from the ISO's kernel with the USB disk as the VM's only
    // disk. The internal disks are never attached, so the installer cannot see them.
    public static Process StartInstall(IsoImage iso, string isoPath, DiskInfo disk, string kernelArguments, bool network)
    {
        string sector = disk.LogicalSectorSize.ToString();
        // Half the PC, within 4–8 GB and 2–8 CPUs. Measured on a 16-CPU PC, together with cache=unsafe and
        // no network: about 8.5 min in total, against 18.5 min with 4 GB / 4 CPUs.
        long memoryMiB = Math.Clamp(GC.GetGCMemoryInfo().TotalAvailableMemoryBytes / 2 / (1024 * 1024), 4096, 8192);
        int cpus = Math.Clamp(Environment.ProcessorCount / 2, 2, 8);
        var args = new[]
        {
            "-machine", "q35",
            "-m", memoryMiB.ToString(),
            "-smp", cpus.ToString(),
            "-accel", "whpx,kernel-irqchip=off",
            "-accel", "tcg",
            "-drive", $"if=pflash,format=raw,readonly=on,file={Escape(FirmwareCode)}",
            // EFI variables read-only too: the VM's UEFI keeps them in memory and writes no file.
            "-drive", $"if=pflash,format=raw,readonly=on,file={Escape(FirmwareVars)}",
            // cache=unsafe: the guest's many flushes (one per package file) don't each wait for the USB disk.
            // The app flushes the disk once after the VM has shut down.
            "-drive", $"file={Escape(disk.DevicePath)},format=raw,if=none,id=target,cache=unsafe",
            // Same sector size as the real disk, or the partition table would be read at the wrong place.
            "-device", $"virtio-blk-pci,drive=target,logical_block_size={sector},physical_block_size={sector}",
            "-drive", $"file={Escape(isoPath)},format=raw,media=cdrom,readonly=on",
            "-kernel", iso.KernelPath,
            "-initrd", iso.InitrdPath,
            "-append", kernelArguments,
            // Without a network card the installer works offline and skips downloading updates.
            "-nic", network ? "user,model=virtio-net-pci" : "none",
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
        Log.Info($"Starting QEMU: \"{Exe}\" {string.Join(" ", args.Select(a => a.Contains(' ') ? $"\"{a}\"" : a))}");
        var process = Process.Start(psi) ?? throw new InstallException("QEMU couldn't be started.");
        Log.Info($"QEMU started, process {process.Id}");
        return process;
    }

    // QEMU option values are comma-separated; a comma inside a path is escaped by doubling it.
    private static string Escape(string path) => path.Replace(",", ",,");
}
