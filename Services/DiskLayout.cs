namespace Shipbottle.Services;

public enum PartitionStyle { Raw = 0, Mbr = 1, Gpt = 2 }

public sealed record PartitionInfo(uint Number, ulong Offset, ulong Size, string GptType, string FileSystem, string Label)
{
    public ulong End => Offset + Size;
}

public sealed record LayoutPlan(
    bool InitializeGpt,
    IReadOnlyList<PartitionInfo> Delete,
    PartitionInfo? Shrink,
    ulong ShrinkToSize,
    ulong EspOffset,
    ulong EspSize,
    ulong RootOffset,
    ulong RootSize);

// Decides where Shipbottle's two partitions go. Pure logic: it only reads the current layout and
// returns a plan; Windows-side code carries it out.
public static class DiskLayout
{
    public const ulong MiB = 1024 * 1024;
    public const string EspType = "{c12a7328-f81f-11d2-ba4b-00a0c93ec93b}";
    public const string BasicDataType = "{ebd0a0a2-b9e5-4433-87c0-68b6b72699c7}";
    public const string LinuxType = "{0fc63daf-8483-4772-8e79-3d69d8477de4}";

    // FAT labels Shipbottle puts on its EFI partition: CIDATA while installing, SHIPBOTTLE afterwards.
    public static readonly string[] OwnLabels = ["SHIPBOTTLE", "CIDATA"];

    public static bool SameType(string a, string b) =>
        string.Equals(a.Trim('{', '}'), b.Trim('{', '}'), StringComparison.OrdinalIgnoreCase);

    public static ulong AlignUp(ulong v) => (v + MiB - 1) / MiB * MiB;
    public static ulong AlignDown(ulong v) => v / MiB * MiB;

    public static (LayoutPlan? Plan, string? Error) Plan(
        PartitionStyle style, ulong diskSize, IReadOnlyList<PartitionInfo> partitions, ulong espBytes, ulong rootBytes)
    {
        ulong espSize = AlignUp(espBytes);
        ulong rootSize = AlignUp(rootBytes);
        ulong need = espSize + rootSize;
        ulong start = MiB;
        // Leave the last MiB free: GPT keeps its backup table at the end of the disk.
        ulong end = diskSize > 2 * MiB ? AlignDown(diskSize - MiB) : 0;

        bool initialize = false;
        if (style == PartitionStyle.Mbr && partitions.Count > 0)
            return (null, "This disk uses the older MBR partition style. Back up its files, convert it to GPT in Disk Management, and try again.");
        if (style != PartitionStyle.Gpt) initialize = true;

        var parts = partitions.OrderBy(p => p.Offset).ToList();

        // A previous Shipbottle install: our labeled EFI partition plus the Linux partition right after it.
        var delete = new List<PartitionInfo>();
        var own = parts.FirstOrDefault(p => OwnLabels.Contains(p.Label, StringComparer.OrdinalIgnoreCase));
        if (own is not null)
        {
            delete.Add(own);
            var next = parts.FirstOrDefault(p => p.Offset >= own.End && p.Offset - own.End < MiB && SameType(p.GptType, LinuxType));
            if (next is not null) delete.Add(next);
        }

        var keep = parts.Except(delete).ToList();
        if (keep.Any(p => SameType(p.GptType, EspType)))
            return (null, "This disk already has an EFI partition that Shipbottle didn't create. Two EFI partitions on one disk confuse the boot menu, so remove it in Disk Management first.");

        // Free gaps between the partitions we keep, aligned to 1 MiB.
        var gaps = new List<(ulong Start, ulong End)>();
        ulong cursor = start;
        foreach (var p in keep)
        {
            ulong gs = AlignUp(cursor), ge = AlignDown(Math.Min(p.Offset, end));
            if (ge > gs) gaps.Add((gs, ge));
            cursor = Math.Max(cursor, p.End);
        }
        if (end > AlignUp(cursor)) gaps.Add((AlignUp(cursor), end));

        // Prefer the gap nearest the end of the disk, so existing data stays at the front.
        for (int i = gaps.Count - 1; i >= 0; i--)
        {
            if (gaps[i].End - gaps[i].Start >= need)
                return (new LayoutPlan(initialize, delete, null, 0, gaps[i].Start, espSize, gaps[i].Start + espSize, rootSize), null);
        }

        // Not enough free space: make room by shrinking the last partition, but only if it is NTFS,
        // the one file system Windows can shrink while keeping its files.
        var last = keep.LastOrDefault();
        if (last is null || need > end - start)
            return (null, $"The disk is too small. Shipbottle needs {need / 1_000_000_000.0:0.#} GB.");
        if (!string.Equals(last.FileSystem, "NTFS", StringComparison.OrdinalIgnoreCase))
        {
            string fs = string.IsNullOrEmpty(last.FileSystem) ? "not NTFS" : last.FileSystem;
            return (null, $"Not enough free space for Ubuntu. Shipbottle can make room only by shrinking an NTFS partition at the end of the disk, and this one is {fs}, which Windows can't shrink. Back up its files and format the disk as NTFS, or leave free space at the end of the disk, then try again.");
        }

        ulong espOffset = end - need;
        if (espOffset <= last.Offset + MiB)
            return (null, "Not enough space even after shrinking the last partition. Choose a smaller size for Ubuntu.");
        ulong newSize = espOffset - last.Offset;
        return (new LayoutPlan(initialize, delete, last, newSize, espOffset, espSize, espOffset + espSize, rootSize), null);
    }
}
