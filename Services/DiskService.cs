using System.ComponentModel;
using System.Management;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Shipbottle.Services;

public sealed record DiskInfo(
    uint Number,
    string FriendlyName,
    string SerialNumber,
    ulong Size,
    ushort BusType,
    bool IsBoot,
    bool IsSystem,
    string UniqueId,
    uint LogicalSectorSize,
    PartitionStyle PartitionStyle)
{
    // MSFT_Disk.BusType values: 7 = USB, 11 = SATA, 17 = NVMe.
    public const ushort BusTypeUsb = 7;
    public const ushort BusTypeSata = 11;
    public const ushort BusTypeNvme = 17;

    // Only USB-connected disks that Windows neither boots from nor keeps system files on.
    public bool IsEligible => BusType == BusTypeUsb && !IsBoot && !IsSystem;

    // Internal disks: Ubuntu hides them unless the user unchecks them (a disk in a USB enclosure reports USB).
    // shortcut: only NVMe and SATA disks are listed. IDE-mode and eMMC disks may stay visible in Ubuntu; RAID-mode disks
    // (Intel RST and similar) stay hidden but cannot be shown. Add their drivers when a user needs them.
    public bool IsInternal => BusType is BusTypeNvme or BusTypeSata;

    public double SizeGb => Size / 1e9;

    public string DevicePath => $@"\\.\PhysicalDrive{Number}";

    public override string ToString() => $"{FriendlyName} · {SizeGb:0} GB · USB";
}

// Reads and changes disks through the Windows Storage Management API (WMI), in process,
// so no helper tools run and nothing is written to the Windows disk.
// Every change first re-checks that the disk is still the one the user chose.
public static class DiskService
{
    public const string Scope = @"root\Microsoft\Windows\Storage";

    public static IReadOnlyList<DiskInfo> GetAll()
    {
        var disks = new List<DiskInfo>();
        foreach (ManagementObject d in Query("SELECT * FROM MSFT_Disk"))
        {
            using (d) disks.Add(ToDiskInfo(d));
        }
        return disks;
    }

    public static IReadOnlyList<DiskInfo> GetEligible()
    {
        var all = GetAll();
        // Every disk goes in the log, so "my disk isn't listed" can be explained later.
        foreach (var d in all)
            Log.Info($"Disk {d.Number}: {d.FriendlyName}, {DiskLayout.Gb(d.Size)}, bus {d.BusType}, boot={d.IsBoot}, system={d.IsSystem}, style={d.PartitionStyle}, sector={d.LogicalSectorSize}, eligible={d.IsEligible}");
        return all.Where(d => d.IsEligible).OrderBy(d => d.Number).ToList();
    }

    public static IReadOnlyList<DiskInfo> GetInternal() => GetAll().Where(d => d.IsInternal).OrderBy(d => d.Number).ToList();

    // Disk numbers can change after a replug. Find the disk again by UniqueId and confirm it is
    // still eligible; otherwise return null and do nothing.
    public static DiskInfo? Revalidate(DiskInfo chosen)
    {
        if (string.IsNullOrEmpty(chosen.UniqueId)) return null;
        var matches = GetAll().Where(d => d.UniqueId == chosen.UniqueId).ToList();
        return matches.Count == 1 && matches[0].IsEligible ? matches[0] : null;
    }

    public static IReadOnlyList<PartitionInfo> GetPartitions(uint diskNumber)
    {
        var list = new List<PartitionInfo>();
        foreach (ManagementObject p in Query($"SELECT * FROM MSFT_Partition WHERE DiskNumber = {diskNumber}"))
        {
            using (p)
            {
                string fs = "", label = "";
                foreach (ManagementObject v in p.GetRelated("MSFT_Volume"))
                {
                    using (v)
                    {
                        fs = v["FileSystem"] as string ?? "";
                        label = v["FileSystemLabel"] as string ?? "";
                    }
                }
                list.Add(new PartitionInfo(
                    Convert.ToUInt32(p["PartitionNumber"]),
                    Convert.ToUInt64(p["Offset"]),
                    Convert.ToUInt64(p["Size"]),
                    p["GptType"] as string ?? "",
                    fs,
                    label));
            }
        }
        return list.OrderBy(p => p.Offset).ToList();
    }

    // Partitions plus the smallest size the partition Shipbottle would shrink can take.
    // Read-only; Windows computes the minimum from the files on the partition.
    public static (IReadOnlyList<PartitionInfo> Partitions, ulong ShrinkMin) ReadLayout(DiskInfo disk)
    {
        var partitions = GetPartitions(disk.Number);
        foreach (var p in partitions)
            Log.Info($"  Partition {p.Number}: offset {p.Offset}, size {p.Size} ({DiskLayout.Gb(p.Size)}), type {p.GptType}, fs '{p.FileSystem}', label '{p.Label}'");

        ulong shrinkMin = 0;
        if (DiskLayout.ShrinkCandidate(disk.PartitionStyle, disk.Size, partitions) is { } candidate)
        {
            using var p = OpenPartition(disk, candidate);
            try
            {
                using var sizes = Invoke(p, "GetSupportedSize", new());
                shrinkMin = Convert.ToUInt64(sizes["SizeMin"]);
                Log.Info($"  Partition {candidate.Number} can shrink to {shrinkMin} bytes ({DiskLayout.Gb(shrinkMin)})");
            }
            catch (InstallException)
            {
                // E.g. 42008: the volume has errors. Free space and a previous install can still be used.
                shrinkMin = candidate.Size;
                Log.Warn($"  Partition {candidate.Number} can't be shrunk now; only free space will be used");
            }
        }
        return (partitions, shrinkMin);
    }

    // ---------- Changes ----------

    public static void InitializeGpt(DiskInfo disk)
    {
        using var d = OpenDisk(disk);
        const ushort gpt = 2;
        // An empty RAW disk is initialized; an empty MBR disk is converted.
        if (disk.PartitionStyle == PartitionStyle.Raw) Invoke(d, "Initialize", new() { ["PartitionStyle"] = gpt });
        else Invoke(d, "ConvertStyle", new() { ["PartitionStyle"] = gpt });
    }

    public static void DeletePartition(DiskInfo disk, PartitionInfo expected)
    {
        using var p = OpenPartition(disk, expected);
        try
        {
            Invoke(p, "DeleteObject", new());
        }
        catch (InstallException) when (DiskLayout.SameType(expected.GptType, DiskLayout.EspType))
        {
            // Windows may protect EFI partitions from deletion; as a plain data partition it can go.
            Invoke(p, "SetAttributes", new() { ["GptType"] = DiskLayout.BasicDataType });
            Invoke(p, "DeleteObject", new());
        }
    }

    public static void Shrink(DiskInfo disk, PartitionInfo expected, ulong newSize)
    {
        using var p = OpenPartition(disk, expected);
        using var sizes = Invoke(p, "GetSupportedSize", new());
        ulong min = Convert.ToUInt64(sizes["SizeMin"]);
        if (newSize < min)
            throw new InstallException($"Partition {expected.Number} can only shrink to {min / 1e9:0.#} GB because of the files on it. Choose a smaller size for Ubuntu.");
        Invoke(p, "Resize", new() { ["Size"] = newSize });
    }

    public static uint CreatePartition(DiskInfo disk, ulong offset, ulong size, string gptType)
    {
        using var d = OpenDisk(disk);
        using var result = Invoke(d, "CreatePartition", new()
        {
            ["Offset"] = offset,
            ["Size"] = size,
            ["GptType"] = gptType,
            ["AssignDriveLetter"] = false,
        });
        using var created = (ManagementBaseObject)result["CreatedPartition"];
        return Convert.ToUInt32(created["PartitionNumber"]);
    }

    public static void FormatFat32(DiskInfo disk, uint partitionNumber, string label)
    {
        using var p = OpenPartition(disk, partitionNumber);
        using var v = Retry(() => p.GetRelated("MSFT_Volume").Cast<ManagementObject>().FirstOrDefault(),
            "The new partition has no volume to format.");
        Invoke(v, "Format", new()
        {
            ["FileSystem"] = "FAT32",
            ["FileSystemLabel"] = label,
            ["Full"] = false,
            ["Force"] = true,
        });
    }

    public static string AssignDriveLetter(DiskInfo disk, uint partitionNumber)
    {
        using (var p = OpenPartition(disk, partitionNumber))
            Invoke(p, "AddAccessPath", new() { ["AssignDriveLetter"] = true });
        char letter = RetryValue(() =>
        {
            using var p = OpenPartition(disk, partitionNumber);
            char c = Convert.ToChar(p["DriveLetter"] ?? '\0');
            return char.IsLetter(c) ? (char?)c : null;
        }, "Windows didn't assign a drive letter to the new partition.");
        return $@"{letter}:\";
    }

    public static void RemoveAccessPath(DiskInfo disk, uint partitionNumber, string path)
    {
        using var p = OpenPartition(disk, partitionNumber);
        Invoke(p, "RemoveAccessPath", new() { ["AccessPath"] = path });
    }

    public static void SetGptType(DiskInfo disk, uint partitionNumber, string gptType)
    {
        using var p = OpenPartition(disk, partitionNumber);
        Invoke(p, "SetAttributes", new() { ["GptType"] = gptType });
    }

    // Offline: Windows lets go of the disk so the installer VM can write to it.
    public static void SetOffline(DiskInfo disk, bool offline)
    {
        using var d = OpenDisk(disk);
        Invoke(d, offline ? "Offline" : "Online", new());
    }

    // The VM ignores the guest's flushes (cache=unsafe), so the disk's own write cache is flushed once here.
    public static void Flush(DiskInfo disk)
    {
        try
        {
            using var handle = File.OpenHandle(disk.DevicePath, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite);
            if (!FlushFileBuffers(handle)) throw new Win32Exception();
            Log.Info($"Flushed {disk.DevicePath}");
        }
        catch (Exception ex)
        {
            Log.Error($"Couldn't flush {disk.DevicePath}; Windows flushes it when the disk is ejected", ex);
        }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool FlushFileBuffers(SafeFileHandle handle);

    // ---------- Helpers ----------

    private static ManagementObjectCollection Query(string wql) => new ManagementObjectSearcher(Scope, wql).Get();

    private static DiskInfo ToDiskInfo(ManagementBaseObject d) => new(
        Number: Convert.ToUInt32(d["Number"]),
        FriendlyName: (d["FriendlyName"] as string)?.Trim() ?? "Unknown disk",
        SerialNumber: (d["SerialNumber"] as string)?.Trim() ?? "",
        Size: Convert.ToUInt64(d["Size"]),
        BusType: Convert.ToUInt16(d["BusType"]),
        IsBoot: d["IsBoot"] is true,
        IsSystem: d["IsSystem"] is true,
        UniqueId: d["UniqueId"] as string ?? "",
        LogicalSectorSize: Convert.ToUInt32(d["LogicalSectorSize"]),
        PartitionStyle: (PartitionStyle)Convert.ToUInt16(d["PartitionStyle"]));

    private static ManagementObject OpenDisk(DiskInfo disk)
    {
        foreach (ManagementObject d in Query($"SELECT * FROM MSFT_Disk WHERE Number = {disk.Number}"))
        {
            var current = ToDiskInfo(d);
            if (current.UniqueId == disk.UniqueId && current.IsEligible) return d;
            d.Dispose();
        }
        throw new InstallException("The selected disk changed or was disconnected. Nothing more was changed on it.");
    }

    private static ManagementObject OpenPartition(DiskInfo disk, uint partitionNumber)
    {
        using (OpenDisk(disk)) { }
        foreach (ManagementObject p in Query($"SELECT * FROM MSFT_Partition WHERE DiskNumber = {disk.Number} AND PartitionNumber = {partitionNumber}"))
            return p;
        throw new InstallException($"Partition {partitionNumber} was not found on the selected disk.");
    }

    // Opens a partition only if it still has the offset and size the plan was made for.
    private static ManagementObject OpenPartition(DiskInfo disk, PartitionInfo expected)
    {
        var p = OpenPartition(disk, expected.Number);
        if (Convert.ToUInt64(p["Offset"]) == expected.Offset && Convert.ToUInt64(p["Size"]) == expected.Size) return p;
        p.Dispose();
        throw new InstallException($"Partition {expected.Number} changed since the check. Nothing more was changed on the disk.");
    }

    public static ManagementBaseObject Invoke(ManagementObject obj, string method, Dictionary<string, object> args)
    {
        ManagementBaseObject? inParams = null;
        if (args.Count > 0)
        {
            inParams = obj.GetMethodParameters(method);
            foreach (var (name, value) in args) inParams[name] = value;
        }
        string call = $"{obj.ClassPath.ClassName}.{method}({string.Join(", ", args.Select(a => $"{a.Key}={a.Value}"))})";
        var result = obj.InvokeMethod(method, inParams, null);
        inParams?.Dispose();
        uint code = Convert.ToUInt32(result["ReturnValue"]);
        if (code != 0)
        {
            Log.Error($"{call} returned {code}; extended status: {TryGet(result, "ExtendedStatus")}");
            throw new InstallException($"Windows couldn't complete {method} (error {code}).");
        }
        Log.Info($"{call} returned 0");
        return result;
    }

    private static object? TryGet(ManagementBaseObject obj, string property)
    {
        try { return obj[property]; } catch (ManagementException) { return null; }
    }

    // Some storage changes show up a moment later; poll briefly instead of failing at once.
    private static T Retry<T>(Func<T?> get, string error) where T : class
    {
        for (int i = 0; i < 20; i++)
        {
            if (get() is { } value) return value;
            Thread.Sleep(500);
        }
        throw new InstallException(error);
    }

    private static T RetryValue<T>(Func<T?> get, string error) where T : struct
    {
        for (int i = 0; i < 20; i++)
        {
            if (get() is { } value) return value;
            Thread.Sleep(500);
        }
        throw new InstallException(error);
    }
}

public sealed class InstallException(string message) : Exception(message);
