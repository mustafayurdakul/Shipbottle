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

// What a stretch of the disk is used for, as shown in the app's disk bar.
public enum SegmentKind { Ubuntu, Efi, Storage, Free, Other }

public sealed record Segment(SegmentKind Kind, ulong Size, string Label);

// Decides where Shipbottle's two partitions go. Pure logic: it only reads the current layout and
// returns a plan; Windows-side code carries it out.
public static class DiskLayout
{
    public const ulong MiB = 1024 * 1024;
    public const string EspType = "{c12a7328-f81f-11d2-ba4b-00a0c93ec93b}";
    public const string BasicDataType = "{ebd0a0a2-b9e5-4433-87c0-68b6b72699c7}";
    public const string LinuxType = "{0fc63daf-8483-4772-8e79-3d69d8477de4}";
    public const string ReservedType = "{e3c9e316-0b5c-4db8-817d-f92df00215ae}";

    // FAT labels Shipbottle puts on its EFI partition: CIDATA while installing, SHIPBOTTLE afterwards.
    public static readonly string[] OwnLabels = ["SHIPBOTTLE", "CIDATA"];

    public static bool SameType(string a, string b) =>
        string.Equals(a.Trim('{', '}'), b.Trim('{', '}'), StringComparison.OrdinalIgnoreCase);

    public static ulong AlignUp(ulong v) => (v + MiB - 1) / MiB * MiB;
    public static ulong AlignDown(ulong v) => v / MiB * MiB;

    private static bool IsNtfs(PartitionInfo p) => string.Equals(p.FileSystem, "NTFS", StringComparison.OrdinalIgnoreCase);

    private sealed record Analysis(
        bool Initialize, List<PartitionInfo> Delete, List<PartitionInfo> Keep, List<(ulong Start, ulong End)> Gaps, ulong Start, ulong End);

    // What can be reused or must be kept, and where the free gaps are, before any size is chosen.
    private static (Analysis? Result, string? Error) Analyze(PartitionStyle style, ulong diskSize, IReadOnlyList<PartitionInfo> partitions)
    {
        ulong start = MiB;
        // Leave the last MiB free: GPT keeps its backup table at the end of the disk.
        ulong end = diskSize > 2 * MiB ? AlignDown(diskSize - MiB) : 0;

        if (style == PartitionStyle.Mbr && partitions.Count > 0)
            return (null, "This disk uses the older MBR partition style. Back up its files, convert it to GPT in Disk Management, and try again.");

        var parts = partitions.OrderBy(p => p.Offset).ToList();

        // A previous Shipbottle install: our labeled EFI partition plus the Linux partition right after it.
        // The type matters too: a plain partition labeled CIDATA is often a cloud-init seed, not ours.
        var delete = new List<PartitionInfo>();
        var own = parts.FirstOrDefault(p => SameType(p.GptType, EspType) && OwnLabels.Contains(p.Label, StringComparer.OrdinalIgnoreCase));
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

        return (new Analysis(style != PartitionStyle.Gpt, delete, keep, gaps, start, end), null);
    }

    // The partition Shipbottle would shrink to make room: the last one kept, if it is NTFS,
    // the one file system Windows can shrink while keeping its files.
    public static PartitionInfo? ShrinkCandidate(PartitionStyle style, ulong diskSize, IReadOnlyList<PartitionInfo> partitions)
    {
        var (a, _) = Analyze(style, diskSize, partitions);
        return a?.Keep.LastOrDefault() is { } last && IsNtfs(last) ? last : null;
    }

    // shrinkMin: the smallest size Windows reports the shrink candidate can take (0 if unknown).
    public static (LayoutPlan? Plan, string? Error) Plan(
        PartitionStyle style, ulong diskSize, IReadOnlyList<PartitionInfo> partitions, ulong espBytes, ulong rootBytes, ulong shrinkMin = 0)
    {
        var (a, error) = Analyze(style, diskSize, partitions);
        if (a is null) return (null, error);

        ulong espSize = AlignUp(espBytes);
        ulong rootSize = AlignUp(rootBytes);
        ulong need = espSize + rootSize;

        // Prefer the gap nearest the end of the disk, so existing data stays at the front.
        for (int i = a.Gaps.Count - 1; i >= 0; i--)
        {
            var gap = a.Gaps[i];
            if (gap.End - gap.Start >= need)
                return (new LayoutPlan(a.Initialize, a.Delete, null, 0, gap.Start, espSize, gap.Start + espSize, rootSize), null);
        }

        var last = a.Keep.LastOrDefault();
        if (last is null || need > a.End - a.Start)
            return (null, $"The disk is too small. Shipbottle needs {Gb(need)}.");
        if (!IsNtfs(last))
        {
            string fs = string.IsNullOrEmpty(last.FileSystem) ? "not NTFS" : last.FileSystem;
            return (null, $"Not enough free space for Ubuntu. Shipbottle can make room only by shrinking an NTFS partition at the end of the disk, and this one is {fs}, which Windows can't shrink. Back up its files and format the disk as NTFS, or leave free space at the end of the disk, then try again.");
        }

        ulong espOffset = a.End - need;
        if (espOffset <= last.Offset + Math.Max(shrinkMin, MiB))
            return (null, "Not enough space even after shrinking the last partition, because of the files on it. Choose a smaller size for Ubuntu.");
        return (new LayoutPlan(a.Initialize, a.Delete, last, espOffset - last.Offset, espOffset, espSize, espOffset + espSize, rootSize), null);
    }

    // The largest Ubuntu partition that fits, with the given EFI size; 0 if none does.
    public static ulong MaxRootBytes(PartitionStyle style, ulong diskSize, IReadOnlyList<PartitionInfo> partitions, ulong espBytes, ulong shrinkMin = 0)
    {
        var (a, _) = Analyze(style, diskSize, partitions);
        if (a is null) return 0;
        ulong esp = AlignUp(espBytes);

        ulong best = 0;
        foreach (var (start, end) in a.Gaps)
            if (end - start > esp) best = Math.Max(best, end - start - esp);

        if (a.Keep.LastOrDefault() is { } last && IsNtfs(last))
        {
            // Mirrors Plan: the EFI partition must start after the shrunk partition's smallest size.
            ulong firstEsp = AlignUp(last.Offset + Math.Max(shrinkMin, MiB) + 1);
            if (a.End > firstEsp + esp) best = Math.Max(best, a.End - firstEsp - esp);
        }
        return AlignDown(best);
    }

    // The disk from start to end as it will look after the plan, or as it is now without one.
    public static IReadOnlyList<Segment> Segments(ulong diskSize, IReadOnlyList<PartitionInfo> partitions, LayoutPlan? plan)
    {
        var items = new List<(ulong Offset, ulong Size, SegmentKind Kind, string Label)>();
        foreach (var p in partitions)
        {
            if (plan is not null && plan.Delete.Contains(p)) continue;
            ulong size = plan?.Shrink == p ? plan.ShrinkToSize : p.Size;
            items.Add((p.Offset, size, Classify(p), Describe(p)));
        }
        if (plan is not null)
        {
            items.Add((plan.EspOffset, plan.EspSize, SegmentKind.Efi, "EFI"));
            items.Add((plan.RootOffset, plan.RootSize, SegmentKind.Ubuntu, "Ubuntu"));
        }

        var result = new List<Segment>();
        ulong cursor = 0;
        foreach (var item in items.OrderBy(i => i.Offset))
        {
            if (item.Offset > cursor) AddFree(result, item.Offset - cursor);
            result.Add(new Segment(item.Kind, item.Size, item.Label));
            cursor = Math.Max(cursor, item.Offset + item.Size);
        }
        if (diskSize > cursor) AddFree(result, diskSize - cursor);
        return result;
    }

    // Alignment slivers aren't worth showing; real free space is merged into one piece.
    private static void AddFree(List<Segment> segments, ulong size)
    {
        if (size < 16 * MiB) return;
        if (segments.Count > 0 && segments[^1].Kind == SegmentKind.Free)
            segments[^1] = segments[^1] with { Size = segments[^1].Size + size };
        else
            segments.Add(new Segment(SegmentKind.Free, size, "Free"));
    }

    private static SegmentKind Classify(PartitionInfo p) =>
        p.FileSystem.Length > 0 && !SameType(p.GptType, EspType) ? SegmentKind.Storage : SegmentKind.Other;

    private static string Describe(PartitionInfo p)
    {
        if (p.FileSystem.Length > 0) return p.Label.Length > 0 ? $"{p.Label} ({p.FileSystem})" : p.FileSystem;
        if (SameType(p.GptType, ReservedType)) return "Reserved";
        if (SameType(p.GptType, LinuxType)) return "Linux";
        return "Other";
    }

    public static string Gb(ulong bytes) =>
        bytes >= 1_000_000_000 ? $"{bytes / 1e9:0.#} GB" : $"{bytes / 1e6:0} MB";
}
