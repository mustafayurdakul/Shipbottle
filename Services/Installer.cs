using System.Diagnostics;
using System.Text.RegularExpressions;

namespace Shipbottle.Services;

public sealed record InstallRequest(
    string IsoPath, DiskInfo Disk, string UserDataTemplate, string User, string Password, ulong EspBytes, ulong RootBytes, bool DownloadUpdates,
    IReadOnlyList<string> Packages);

public sealed class PreparedInstall(InstallRequest request, DiskInfo disk, IsoImage iso, LayoutPlan plan) : IDisposable
{
    public InstallRequest Request { get; } = request;
    public DiskInfo Disk { get; } = disk;
    public IsoImage Iso { get; } = iso;
    public LayoutPlan Plan { get; } = plan;
    public void Dispose() => Iso.Dispose();
}

// The steps shown to the user, in order.
public enum InstallStage { Checking, PreparingDisk, StartingInstaller, Installing, Configuring, Finishing }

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
        Log.Info($"Install requested: ISO {request.IsoPath}, disk {request.Disk.Number} ({request.Disk.FriendlyName}), EFI {request.EspBytes} bytes, Ubuntu {request.RootBytes} bytes, user {request.User}, download updates: {request.DownloadUpdates}, packages: [{string.Join(" ", request.Packages)}]");
        Log.Block("Autoinstall template", request.UserDataTemplate);

        if (Qemu.FindProblem() is { } missing)
            throw Fail($"QEMU isn't ready. {missing}");
        Log.Info($"QEMU: {Qemu.Version()}");
        if (!Qemu.IsHypervisorPlatformEnabled())
            throw Fail("Windows Hypervisor Platform is off. Turn it on with \"Enable-WindowsOptionalFeature -Online -FeatureName HypervisorPlatform\" in an administrator PowerShell, restart, and try again.");

        var disk = DiskService.Revalidate(request.Disk)
            ?? throw Fail("The selected disk changed or was disconnected. Refresh the list and choose it again.");
        if (DiskService.IsOnDisk(request.IsoPath, disk))
            throw Fail("The ISO is on the selected USB disk, which Windows lets go of during the install. Copy the ISO to another disk and select it there.");
        if (DiskService.IsOnDisk(AppContext.BaseDirectory, disk))
            throw Fail("Shipbottle runs from the selected USB disk, which Windows lets go of during the install. Run Shipbottle from another disk.");
        if (!Qemu.CanReadDisk(disk))
            throw Fail("QEMU can't read the selected disk. Nothing was changed.");

        var (partitions, shrinkMin) = DiskService.ReadLayout(disk);
        var (plan, error) = DiskLayout.Plan(disk.PartitionStyle, disk.Size, partitions, request.EspBytes, request.RootBytes, shrinkMin);
        if (plan is null) throw Fail(error!);
        Log.Info($"Plan: {Describe(plan)}");

        return new PreparedInstall(request, disk, IsoImage.Open(request.IsoPath), plan);
    }

    public static async Task ExecuteAsync(PreparedInstall prepared, IProgress<InstallStage> stage, CancellationToken cancel)
    {
        var disk = DiskService.Revalidate(prepared.Disk)
            ?? throw Fail("The selected disk changed or was disconnected. Nothing was changed.");

        Report(stage, InstallStage.PreparingDisk);
        disk = await Task.Run(() => PrepareDisk(prepared, disk), cancel);

        cancel.ThrowIfCancellationRequested();
        Report(stage, InstallStage.StartingInstaller);
        DiskService.SetOffline(disk, true);
        try
        {
            await RunInstallerAsync(prepared, disk, stage, cancel);
        }
        finally
        {
            DiskService.Flush(disk);
            DiskService.SetOffline(disk, false);
        }
        Log.Info("Install finished; the disk is back online in Windows");
    }

    // Called when the window closes mid-install: stop the VM and give the disk back to Windows.
    public static void EmergencyStop()
    {
        lock (RunningLock)
        {
            if (_running is not { } run) return;
            Log.Warn("Window closed during the install: stopping QEMU and bringing the disk back online");
            TryKill(run.Qemu);
            try { DiskService.SetOffline(run.Disk, false); } catch (Exception ex) { Log.Error("Couldn't bring the disk back online", ex); }
        }
    }

    private static string Describe(LayoutPlan p) =>
        $"initialize GPT={p.InitializeGpt}; delete=[{string.Join(", ", p.Delete.Select(d => d.Number))}]; " +
        $"shrink={(p.Shrink is { } s ? $"partition {s.Number} from {s.Size} to {p.ShrinkToSize}" : "none")}; " +
        $"EFI at {p.EspOffset} size {p.EspSize}; Ubuntu at {p.RootOffset} size {p.RootSize}";

    private static InstallException Fail(string message)
    {
        Log.Error(message);
        return new InstallException(message);
    }

    private static void Report(IProgress<InstallStage> stage, InstallStage value)
    {
        Log.Info($"Stage: {value}");
        stage.Report(value);
    }

    private static DiskInfo PrepareDisk(PreparedInstall prepared, DiskInfo disk)
    {
        var plan = prepared.Plan;
        var request = prepared.Request;

        if (plan.InitializeGpt)
        {
            DiskService.InitializeGpt(disk);
            disk = DiskService.Revalidate(disk) ?? throw Fail("The disk disappeared after it was initialized.");
            // Windows may add a reserved partition while initializing, so plan again on the new table.
            var (partitions, shrinkMin) = DiskService.ReadLayout(disk);
            (var replanned, var error) = DiskLayout.Plan(disk.PartitionStyle, disk.Size, partitions, request.EspBytes, request.RootBytes, shrinkMin);
            plan = replanned ?? throw Fail(error!);
            Log.Info($"Plan after initializing: {Describe(plan)}");
        }

        foreach (var part in plan.Delete) DiskService.DeletePartition(disk, part);
        if (plan.Shrink is { } shrink) DiskService.Shrink(disk, shrink, plan.ShrinkToSize);

        uint root = DiskService.CreatePartition(disk, plan.RootOffset, plan.RootSize, DiskLayout.LinuxType);
        // Created as a plain data partition so Windows can format it and write the autoinstall file;
        // it becomes an EFI partition right after.
        uint esp = DiskService.CreatePartition(disk, plan.EspOffset, plan.EspSize, DiskLayout.BasicDataType);
        DiskService.FormatFat32(disk, esp, "CIDATA");

        var final = DiskService.ReadLayout(disk).Partitions;
        string storage = Autoinstall.Storage(final, esp, root);
        string userData = Autoinstall.Render(request.UserDataTemplate, request.User, Sha512Crypt.Hash(request.Password), storage, request.Packages);
        Log.Block("Autoinstall file written to the EFI partition", userData);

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

    private static async Task RunInstallerAsync(PreparedInstall prepared, DiskInfo disk, IProgress<InstallStage> stage, CancellationToken cancel)
    {
        string arguments = prepared.Iso.Boot.InstallArguments(KernelArguments);
        // Packages come from the internet; with it the installer also downloads updates.
        var request = prepared.Request;
        using var qemu = Qemu.StartInstall(prepared.Iso, request.IsoPath, disk, arguments, request.DownloadUpdates || request.Packages.Count > 0);
        lock (RunningLock) _running = (qemu, disk);

        bool succeeded = false, failed = false;
        void OnLine(string? raw)
        {
            if (raw is null) return;
            string line = ControlSequences().Replace(raw, "").Trim();
            if (line.Length == 0) return;
            Log.Vm(line);

            // EndsWith: the step log also prints the commands, e.g. "start: ...: echo SHIPBOTTLE-INSTALL-OK > /dev/ttyS0".
            if (line.EndsWith(Autoinstall.InstallingMarker)) Report(stage, InstallStage.Installing);
            else if (line.EndsWith(Autoinstall.ConfiguringMarker)) Report(stage, InstallStage.Configuring);
            else if (line.EndsWith(Autoinstall.SuccessMarker)) { succeeded = true; Report(stage, InstallStage.Finishing); }
            else if (line.EndsWith(Autoinstall.FailureMarker) && !failed)
            {
                failed = true;
                Log.Error("Ubuntu's installer reported an error; stopping the VM in 10 seconds");
                // The installer waits on its error screen; give it a moment to log, then stop the VM.
                _ = Task.Delay(TimeSpan.FromSeconds(10)).ContinueWith(_ => TryKill(qemu));
            }
        }
        qemu.OutputDataReceived += (_, e) => OnLine(e.Data);
        qemu.ErrorDataReceived += (_, e) => OnLine(e.Data);
        qemu.BeginOutputReadLine();
        qemu.BeginErrorReadLine();

        try
        {
            using (cancel.Register(() => { Log.Warn("Install cancelled: stopping QEMU"); TryKill(qemu); }))
            {
                await qemu.WaitForExitAsync(CancellationToken.None);
            }
            qemu.WaitForExit(); // let the output handlers finish
        }
        finally
        {
            lock (RunningLock) _running = null;
        }
        Log.Info($"QEMU exited with code {qemu.ExitCode}; success marker seen: {succeeded}, failure marker seen: {failed}");

        cancel.ThrowIfCancellationRequested();
        if (succeeded && !failed) return;
        throw Fail(failed
            ? "Ubuntu's installer reported an error."
            : $"The installer stopped before finishing (QEMU exit code {qemu.ExitCode}).");
    }

    private static void TryKill(Process p)
    {
        try { if (!p.HasExited) p.Kill(); } catch { /* Already gone. */ }
    }
}
