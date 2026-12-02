using System.Management;

namespace UsbUbuntuInstaller.Services;

public sealed record DiskInfo(
    uint Number,
    string FriendlyName,
    string SerialNumber,
    ulong Size,
    ushort BusType,
    bool IsBoot,
    bool IsSystem,
    string UniqueId)
{
    // MSFT_Disk.BusType values: 7 = USB, 17 = NVMe.
    public const ushort BusTypeUsb = 7;

    // Only USB-connected disks that Windows neither boots from nor keeps system files on.
    public bool IsEligible => BusType == BusTypeUsb && !IsBoot && !IsSystem;

    public double SizeGb => Size / 1e9;

    public string DevicePath => $@"\\.\PhysicalDrive{Number}";

    public override string ToString() => $"{FriendlyName} · {SizeGb:0} GB · USB";
}

public static class DiskService
{
    private const string Scope = @"root\Microsoft\Windows\Storage";
    private const string Query =
        "SELECT Number, FriendlyName, SerialNumber, Size, BusType, IsBoot, IsSystem, UniqueId FROM MSFT_Disk";

    public static IReadOnlyList<DiskInfo> GetAll()
    {
        using var searcher = new ManagementObjectSearcher(Scope, Query);
        using var results = searcher.Get();
        var disks = new List<DiskInfo>();
        foreach (ManagementBaseObject d in results)
        {
            using (d)
            {
                disks.Add(new DiskInfo(
                    Number: Convert.ToUInt32(d["Number"]),
                    FriendlyName: (d["FriendlyName"] as string)?.Trim() ?? "Unknown disk",
                    SerialNumber: (d["SerialNumber"] as string)?.Trim() ?? "",
                    Size: Convert.ToUInt64(d["Size"]),
                    BusType: Convert.ToUInt16(d["BusType"]),
                    IsBoot: d["IsBoot"] is true,
                    IsSystem: d["IsSystem"] is true,
                    UniqueId: d["UniqueId"] as string ?? ""));
            }
        }
        return disks;
    }

    public static IReadOnlyList<DiskInfo> GetEligible() =>
        GetAll().Where(d => d.IsEligible).OrderBy(d => d.Number).ToList();

    // Disk numbers can change after a replug. Right before any operation, find the disk again by
    // UniqueId and confirm it is still eligible; otherwise return null and do nothing.
    public static DiskInfo? Revalidate(DiskInfo chosen)
    {
        if (string.IsNullOrEmpty(chosen.UniqueId)) return null;
        var matches = GetAll().Where(d => d.UniqueId == chosen.UniqueId).ToList();
        return matches.Count == 1 && matches[0].IsEligible ? matches[0] : null;
    }
}
