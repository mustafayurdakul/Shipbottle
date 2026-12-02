using System.Diagnostics;
using System.Text.RegularExpressions;

namespace Shipbottle.Services;

public sealed record InstallRequest(string IsoPath, DiskInfo Disk, string UserDataTemplate, string Password, ulong EspBytes, ulong RootBytes);

public sealed class PreparedInstall(InstallRequest request, DiskInfo disk, IsoImage iso, LayoutPlan plan) : IDisposable
{
    public InstallRequest Request { get; } = request;
    public DiskInfo Disk { get; } = disk;
    public IsoImage Iso { get; } = iso;
    public LayoutPlan Plan { get; } = plan;
    public void Dispose() => Iso.Dispose();
}

public static partial class Installer
{
    // Kernel arguments for the installer: run unattended, read the autoinstall file from the
    // partition labeled CIDATA, and copy console output to the serial port the app reads.
    private const string KernelArguments = "autoinstall ds=nocloud console=tty0 console=ttyS0,115200";

    private static readonly Lock RunningLock = new();
    private static (Process Qemu, DiskInfo Disk)? _running;

    [GeneratedRegex(@"\x1B\[[0-9;?]*[ -/]*[@-~]|[\x00-\x08\x0B-\x1F\x7F]")]
    private static partial Regex ControlSequences();

    // Every check that can fail runs here, before anything on the disk is changed.
    public static PreparedInstall Prepare(InstallRequest request)
    {
        if (Qemu.FindProblem() is { } missing)
            throw new InstallException($"QEMU isn't ready. {missing}");
        if (!Qemu.IsHypervisorPlatformEnabled())
            throw new InstallException("Windows Hypervisor Platform is off. Turn it on with \"Enable-WindowsOptionalFeature -Online -FeatureName HypervisorPlatform\" in an administrator PowerShell, restart, and try again.");

        var disk = DiskService.Revalidate(request.Disk)
            ?? throw new InstallException("The selected disk changed or was disconnected. Refresh the list and choose it again.");
        if (!Qemu.CanReadDisk(disk))
            throw new InstallException("QEMU can't read the selected disk. Nothing was changed.");

        var (plan, error) = DiskLayout.Plan(disk.PartitionStyle, disk.Size, DiskService.GetPartitions(disk.Number),
            request.EspBytes, request.RootBytes);
        if (plan is null) throw new InstallException(error!);

        return new PreparedInstall(request, disk, IsoImage.Open(request.IsoPath), plan);
    }

    public static async Task ExecuteAsync(PreparedInstall prepared, IProgress<string> progress, CancellationToken cancel)
    {
        var disk = DiskService.Revalidate(prepared.Disk)
            ?? throw new InstallException("The selected disk changed or was disconnected. Nothing was changed.");

        progress.Report("Preparing the disk…");
        disk = await Task.Run(() => PrepareDisk(prepared, disk), cancel);

        cancel.ThrowIfCancellationRequested();
        progress.Report("Starting Ubuntu's installer…");
        DiskService.SetOffline(disk, true);
        try
        {
            await RunInstallerAsync(prepared, disk, progress, cancel);
        }
        finally
        {
            DiskService.SetOffline(disk, false);
        }
    }

    // Called when the window closes mid-install: stop the VM and give the disk back to Windows.
    public static void EmergencyStop()
    {
        lock (RunningLock)
        {
            if (_running is not { } run) return;
            TryKill(run.Qemu);
            try { DiskService.SetOffline(run.Disk, false); } catch { /* Best effort while closing. */ }
        }
    }

    private static DiskInfo PrepareDisk(PreparedInstall prepared, DiskInfo disk)
    {
        var plan = prepared.Plan;
        var request = prepared.Request;

        if (plan.InitializeGpt)
        {
            DiskService.InitializeGpt(disk);
            disk = DiskService.Revalidate(disk) ?? throw new InstallException("The disk disappeared after it was initialized.");
            // Windows may add a reserved partition while initializing, so plan again on the new table.
            (var replanned, var error) = DiskLayout.Plan(disk.PartitionStyle, disk.Size, DiskService.GetPartitions(disk.Number),
                request.EspBytes, request.RootBytes);
            plan = replanned ?? throw new InstallException(error!);
        }

        foreach (var part in plan.Delete) DiskService.DeletePartition(disk, part);
        if (plan.Shrink is { } shrink) DiskService.Shrink(disk, shrink, plan.ShrinkToSize);

        uint root = DiskService.CreatePartition(disk, plan.RootOffset, plan.RootSize, DiskLayout.LinuxType);
        // Created as a plain data partition so Windows can format it and write the autoinstall file;
        // it becomes an EFI partition right after.
        uint esp = DiskService.CreatePartition(disk, plan.EspOffset, plan.EspSize, DiskLayout.BasicDataType);
        DiskService.FormatFat32(disk, esp, "CIDATA");

        string storage = Autoinstall.Storage(DiskService.GetPartitions(disk.Number), esp, root);
        string userData = Autoinstall.Render(request.UserDataTemplate, Sha512Crypt.Hash(request.Password), storage);

        string drive = DiskService.AssignDriveLetter(disk, esp);
        try
        {
            File.WriteAllText(Path.Combine(drive, "user-data"), userData);
            File.WriteAllText(Path.Combine(drive, "meta-data"), Autoinstall.MetaData);
        }
        finally
        {
            DiskService.RemoveAccessPath(disk, esp, drive);
        }
        DiskService.SetGptType(disk, esp, DiskLayout.EspType);
        return disk;
    }

    private static async Task RunInstallerAsync(PreparedInstall prepared, DiskInfo disk, IProgress<string> progress, CancellationToken cancel)
    {
        string arguments = prepared.Iso.Boot.InstallArguments(KernelArguments);
        using var qemu = Qemu.StartInstall(prepared.Iso, prepared.Request.IsoPath, disk, arguments);
        lock (RunningLock) _running = (qemu, disk);

        bool succeeded = false, failed = false;
        var tail = new Queue<string>();
        void OnLine(string? raw)
        {
            if (raw is null) return;
            string line = ControlSequences().Replace(raw, "").Trim();
            if (line.Length == 0) return;
            if (line.Contains(Autoinstall.SuccessMarker)) succeeded = true;
            if (line.Contains(Autoinstall.FailureMarker) && !failed)
            {
                failed = true;
                // Ubuntu's installer waits on its error screen; give it a moment to log, then stop the VM.
                _ = Task.Delay(TimeSpan.FromSeconds(10)).ContinueWith(_ => TryKill(qemu));
            }
            lock (tail)
            {
                tail.Enqueue(line);
                if (tail.Count > 8) tail.Dequeue();
            }
            progress.Report(line);
        }
        qemu.OutputDataReceived += (_, e) => OnLine(e.Data);
        qemu.ErrorDataReceived += (_, e) => OnLine(e.Data);
        qemu.BeginOutputReadLine();
        qemu.BeginErrorReadLine();

        try
        {
            using (cancel.Register(() => TryKill(qemu)))
            {
                await qemu.WaitForExitAsync(CancellationToken.None);
            }
            qemu.WaitForExit(); // let the output handlers finish
        }
        finally
        {
            lock (RunningLock) _running = null;
        }

        cancel.ThrowIfCancellationRequested();
        if (succeeded && !failed) return;

        string last;
        lock (tail) last = string.Join("\n", tail);
        throw new InstallException(failed
            ? $"Ubuntu's installer reported an error. Last output:\n{last}"
            : $"The installer stopped before finishing (QEMU exit code {qemu.ExitCode}). Last output:\n{last}");
    }

    private static void TryKill(Process p)
    {
        try { if (!p.HasExited) p.Kill(); } catch { /* Already gone. */ }
    }
}
