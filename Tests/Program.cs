using System.Text.Json;
using Shipbottle.Services;

int failures = 0;
void Check(bool ok, string name)
{
    Console.WriteLine($"{(ok ? "PASS" : "FAIL")}  {name}");
    if (!ok) failures++;
}

const ulong MiB = DiskLayout.MiB;
const ulong GB = 1_000_000_000;
const string MsrType = "{e3c9e316-0b5c-4db8-817d-f92df00215ae}";

// ---------- Password hash: expected values come from `openssl passwd -6 -salt saltstring` ----------

Check(Sha512Crypt.Hash("Hello world!", "saltstring") ==
      "$6$saltstring$svn8UoSVapNtMuq1ukKS4tPQd8iKwSMHWjl/O817G3uBnIFNjnQJuesI68u4OTLiBFdcbYEdFCoEOfaS35inz1",
      "sha512crypt matches the specification's test vector");
Check(Sha512Crypt.Hash("Pässwörd with ümlauts, élan and a tail running well past sixty-four bytes 1234567890", "saltstring") ==
      "$6$saltstring$qw62opi9Lahh2H94MjBlrYvBB.Mb3ZUxcVRFUx/Dd/Gvj2NgPQOgqwEwC5ToSjiCG3jTqjC6JHe8vArXyBD6Q1",
      "sha512crypt handles long UTF-8 passwords");
Check(Sha512Crypt.Hash("x", "saltstring") ==
      "$6$saltstring$nk7Qohr7tOmwY2mX639VRP.Lyvj3uhcgpatqHuLC867qfSHKq1LDuKa/h7Es9Nv0aL08pbF.cnQlRqhaoKT/D.",
      "sha512crypt handles one-character passwords");
var randomHash = Sha512Crypt.Hash("pw");
Check(randomHash.StartsWith("$6$") && randomHash.Split('$')[2].Length == 16 && randomHash != Sha512Crypt.Hash("pw"),
      "sha512crypt uses a fresh 16-character salt");

// ---------- Partition planning ----------

const ulong Disk = 1000 * GB;
ulong lastUsable = DiskLayout.AlignDown(Disk - MiB);
var msr = new PartitionInfo(1, MiB, 16 * MiB, MsrType, "", "");
var bigNtfs = new PartitionInfo(2, 17 * MiB, Disk - 18 * MiB, DiskLayout.BasicDataType, "NTFS", "Data");

var (empty, _) = DiskLayout.Plan(PartitionStyle.Gpt, Disk, [], 300 * MiB, 350 * GB);
Check(empty is { Shrink: null, Delete.Count: 0, InitializeGpt: false }
      && empty.EspOffset % MiB == 0 && empty.RootOffset == empty.EspOffset + empty.EspSize
      && empty.EspSize == 300 * MiB && empty.RootSize >= 350 * GB && empty.RootOffset + empty.RootSize <= lastUsable,
      "plan: empty GPT disk gets both partitions inside the usable area");

var (raw, _) = DiskLayout.Plan(PartitionStyle.Raw, Disk, [], 300 * MiB, 350 * GB);
Check(raw is { InitializeGpt: true }, "plan: a blank disk is initialized as GPT first");

var (mbr, mbrError) = DiskLayout.Plan(PartitionStyle.Mbr, Disk, [bigNtfs], 300 * MiB, 350 * GB);
Check(mbr is null && mbrError!.Contains("MBR"), "plan: an MBR disk with partitions is refused");

var (shrink, _) = DiskLayout.Plan(PartitionStyle.Gpt, Disk, [msr, bigNtfs], 300 * MiB, 350 * GB);
Check(shrink is { Shrink.Number: 2, Delete.Count: 0 }
      && shrink.Shrink.Offset + shrink.ShrinkToSize == shrink.EspOffset
      && shrink.ShrinkToSize < bigNtfs.Size
      && shrink.RootOffset + shrink.RootSize <= lastUsable,
      "plan: a full NTFS partition at the end is shrunk to make room");

var (exfat, exfatError) = DiskLayout.Plan(PartitionStyle.Gpt, Disk, [msr, bigNtfs with { FileSystem = "exFAT" }], 300 * MiB, 350 * GB);
Check(exfat is null && exfatError!.Contains("exFAT"), "plan: a full exFAT partition is not touched");

var data = new PartitionInfo(2, 17 * MiB, 600 * GB, DiskLayout.BasicDataType, "NTFS", "Data");
ulong oldEspOffset = DiskLayout.AlignUp(data.End);
var oldEsp = new PartitionInfo(3, oldEspOffset, 300 * MiB, DiskLayout.EspType, "FAT32", "SHIPBOTTLE");
var oldRoot = new PartitionInfo(4, oldEsp.End, 350 * GB, DiskLayout.LinuxType, "", "");
var (again, _) = DiskLayout.Plan(PartitionStyle.Gpt, Disk, [msr, data, oldEsp, oldRoot], 300 * MiB, 350 * GB);
Check(again is { Shrink: null, Delete.Count: 2 } && again.Delete.Contains(oldEsp) && again.Delete.Contains(oldRoot)
      && again.EspOffset == oldEspOffset,
      "plan: a previous Shipbottle install is replaced, other partitions kept");

// A real disk after a 0.1.9 install (the installer had retyped the MSR as Linux), plus NTFS added later.
const ulong RealDisk = 500107862016;
var realMsr = new PartitionInfo(1, 17408, 16759808, DiskLayout.LinuxType, "", "");
var realEsp = new PartitionInfo(3, 16777216, 314572800, DiskLayout.EspType, "FAT32", "SHIPBOTTLE");
var realRoot = new PartitionInfo(2, 331350016, 300000739328, DiskLayout.LinuxType, "", "");
var realData = new PartitionInfo(4, DiskLayout.AlignUp(realRoot.End), 150 * GB, DiskLayout.BasicDataType, "NTFS", "Data");
var (real, _) = DiskLayout.Plan(PartitionStyle.Gpt, RealDisk, [realMsr, realEsp, realRoot, realData], 300 * MiB, 300 * GB);
Check(real is { Shrink: null, InitializeGpt: false, Delete.Count: 2 } && real.Delete.Contains(realEsp) && real.Delete.Contains(realRoot)
      && real.EspOffset == 16 * MiB && real.RootOffset + real.RootSize <= realData.Offset,
      "plan: reinstall on a real disk removes only the old EFI and Ubuntu partitions");

// Same disk later: NTFS that Windows can't shrink (volume errors), so shrinkMin is its whole size.
var errMsr = new PartitionInfo(1, 17408, 16759808, MsrType, "", "");
var errEsp = new PartitionInfo(4, 16777216, 536870912, DiskLayout.EspType, "FAT32", "SHIPBOTTLE");
var errRoot = new PartitionInfo(2, 553648128, 280000200704, DiskLayout.LinuxType, "", "");
var errNtfs = new PartitionInfo(3, 284822601728, 215284187136, DiskLayout.BasicDataType, "NTFS", "");
IReadOnlyList<PartitionInfo> errDisk = [errMsr, errEsp, errRoot, errNtfs];
var (errPlan, _) = DiskLayout.Plan(PartitionStyle.Gpt, RealDisk, errDisk, 300 * MiB, 280 * GB, errNtfs.Size);
ulong errMax = DiskLayout.MaxRootBytes(PartitionStyle.Gpt, RealDisk, errDisk, 300 * MiB, errNtfs.Size);
Check(errPlan is { Shrink: null, Delete.Count: 2 } && errPlan.RootOffset + errPlan.RootSize <= errNtfs.Offset
      && errMax == errNtfs.Offset - 16 * MiB - 300 * MiB,
      "plan: an NTFS partition that can't shrink is left alone; the old install's space is reused");

// A cloud-init seed partition is labeled CIDATA too, but it isn't an EFI partition.
var seed = oldEsp with { GptType = DiskLayout.BasicDataType, Label = "CIDATA" };
var (seedPlan, _) = DiskLayout.Plan(PartitionStyle.Gpt, Disk, [msr, data, seed, oldRoot], 300 * MiB, 30 * GB);
Check(seedPlan is { Delete.Count: 0 }, "plan: a CIDATA partition that isn't an EFI partition is kept");

var foreignEsp = oldEsp with { Label = "SYSTEM" };
var (foreign, foreignError) = DiskLayout.Plan(PartitionStyle.Gpt, Disk, [msr, data, foreignEsp], 300 * MiB, 350 * GB);
Check(foreign is null && foreignError!.Contains("EFI partition"), "plan: an EFI partition Shipbottle didn't create is refused");

var (tooBig, tooBigError) = DiskLayout.Plan(PartitionStyle.Gpt, 100 * GB, [], 300 * MiB, 350 * GB);
Check(tooBig is null && tooBigError is not null, "plan: a disk that is too small is refused");

// ---------- Largest size, shrink limits and the disk bar ----------

ulong esp300 = 300 * MiB;
ulong emptyMax = DiskLayout.MaxRootBytes(PartitionStyle.Gpt, Disk, [], esp300);
ulong emptyMaxGb = (emptyMax - MiB) / GB;
Check(DiskLayout.Plan(PartitionStyle.Gpt, Disk, [], esp300, emptyMaxGb * GB).Plan is not null
      && DiskLayout.Plan(PartitionStyle.Gpt, Disk, [], esp300, (emptyMaxGb + 1) * GB).Plan is null,
      "max size: the slider's largest value fits and one more GB doesn't (empty disk)");

ulong shrinkMin = 100 * GB;
ulong ntfsMax = DiskLayout.MaxRootBytes(PartitionStyle.Gpt, Disk, [msr, bigNtfs], esp300, shrinkMin);
ulong ntfsMaxGb = (ntfsMax - MiB) / GB;
var (fitsShrunk, _) = DiskLayout.Plan(PartitionStyle.Gpt, Disk, [msr, bigNtfs], esp300, ntfsMaxGb * GB, shrinkMin);
var (tooMuch, tooMuchError) = DiskLayout.Plan(PartitionStyle.Gpt, Disk, [msr, bigNtfs], esp300, (ntfsMaxGb + 1) * GB, shrinkMin);
Check(fitsShrunk is { Shrink.Number: 2 } && fitsShrunk.ShrinkToSize >= shrinkMin && tooMuch is null && tooMuchError!.Contains("files"),
      "max size: shrinking stops at the smallest size Windows allows");

Check(DiskLayout.ShrinkCandidate(PartitionStyle.Gpt, Disk, [msr, bigNtfs]) == bigNtfs
      && DiskLayout.ShrinkCandidate(PartitionStyle.Gpt, Disk, [msr, bigNtfs with { FileSystem = "exFAT" }]) is null
      && DiskLayout.ShrinkCandidate(PartitionStyle.Gpt, Disk, [msr, data, oldEsp, oldRoot]) == data,
      "shrink candidate: the last kept partition, only if it is NTFS");

var emptySegments = DiskLayout.Segments(Disk, [], empty);
Check(emptySegments.Select(s => s.Kind).SequenceEqual([SegmentKind.Efi, SegmentKind.Ubuntu, SegmentKind.Free]),
      "bar: an empty disk shows EFI, Ubuntu and the free rest");
var shrinkSegments = DiskLayout.Segments(Disk, [msr, bigNtfs], shrink);
Check(shrinkSegments.Select(s => s.Kind).SequenceEqual([SegmentKind.Other, SegmentKind.Storage, SegmentKind.Efi, SegmentKind.Ubuntu])
      && shrinkSegments[1].Size == shrink!.ShrinkToSize && shrinkSegments[1].Label == "Data (NTFS)",
      "bar: a shrunk partition is drawn at its new size, followed by EFI and Ubuntu");
var againSegments = DiskLayout.Segments(Disk, [msr, data, oldEsp, oldRoot], again);
Check(againSegments.Count(s => s.Kind == SegmentKind.Efi) == 1 && againSegments.Count(s => s.Kind == SegmentKind.Ubuntu) == 1
      && !againSegments.Any(s => s.Label == "Linux"),
      "bar: a replaced install isn't drawn twice");
var currentSegments = DiskLayout.Segments(Disk, [msr, data], null);
Check(currentSegments.Select(s => s.Kind).SequenceEqual([SegmentKind.Other, SegmentKind.Storage, SegmentKind.Free]),
      "bar: without a plan the disk is drawn as it is now");
ulong total = shrinkSegments.Aggregate(0UL, (sum, s) => sum + s.Size);
Check(total <= Disk && Disk - total < 32 * MiB, "bar: segments add up to the disk size, minus alignment slivers");

// ---------- Autoinstall file ----------

var esp = new PartitionInfo(3, oldEspOffset, 300 * MiB, DiskLayout.EspType, "FAT32", "CIDATA");
var root = new PartitionInfo(4, esp.End, 350 * GB, DiskLayout.LinuxType, "", "");
string storage = Autoinstall.Storage([root, data, esp, msr], esp.Number, root.Number);
using (var json = JsonDocument.Parse(storage))
{
    var items = json.RootElement.EnumerateArray().ToList();
    var parts = items.Where(i => i.GetProperty("type").GetString() == "partition").ToList();
    var formats = items.Where(i => i.GetProperty("type").GetString() == "format").ToList();
    Check(parts.Count == 4 && parts.All(p => p.GetProperty("preserve").GetBoolean()),
          "storage: every existing partition is preserved");
    Check(parts.Select(p => p.GetProperty("number").GetUInt32()).SequenceEqual([1u, 2u, 3u, 4u]),
          "storage: partitions are listed in order");
    var espItem = parts.Single(p => p.GetProperty("number").GetUInt32() == 3);
    Check(espItem.GetProperty("flag").GetString() == "boot" && espItem.GetProperty("grub_device").GetBoolean()
          && espItem.GetProperty("offset").GetUInt64() == esp.Offset && espItem.GetProperty("size").GetUInt64() == esp.Size,
          "storage: the EFI partition carries the boot flag and exact offset and size");
    Check(!espItem.TryGetProperty("partition_type", out _)
          && parts.Single(p => p.GetProperty("number").GetUInt32() == 2).GetProperty("partition_type").GetString() == "ebd0a0a2-b9e5-4433-87c0-68b6b72699c7"
          && parts.Single(p => p.GetProperty("number").GetUInt32() == 1).GetProperty("partition_type").GetString() == "e3c9e316-0b5c-4db8-817d-f92df00215ae",
          "storage: other partitions keep their GPT type; the EFI partition gets its type from the boot flag");
    Check(formats.Count == 2 && formats.Select(f => f.GetProperty("volume").GetString()).Order().SequenceEqual(["part3", "part4"]),
          "storage: only Shipbottle's two partitions are formatted");
}

string rendered = Autoinstall.Render(Autoinstall.Template(), "ubuntu", "$6$abc$def", storage, []);
Check(rendered.StartsWith("#cloud-config\n") && !rendered.Contains("${") && rendered.Contains("password: \"$6$abc$def\"")
      && rendered.Contains("username: ubuntu\n") && rendered.Contains("config: [{") && rendered.Contains(Autoinstall.SuccessMarker)
      && rendered.Contains(Autoinstall.InstallingMarker) && rendered.Contains(Autoinstall.ConfiguringMarker),
      "render: tokens are filled and the file is cloud-config");
Check(rendered.Contains("modprobe.blacklist=nvme,ahci"), "render: internal NVMe and SATA disks are hidden in Ubuntu");
Check(rendered.Contains("\n  packages: []\n")
      && Autoinstall.Render(Autoinstall.Template(), "u", "x", storage, ["unzip", "g++"]).Contains("\n  packages: [\"unzip\",\"g\\u002B\\u002B\"]\n"),
      "render: additional packages are listed for the installer");
Check(Autoinstall.IsValidPackage("unzip") && Autoinstall.IsValidPackage("g++") && Autoinstall.IsValidPackage("libc6.1-dev")
      && !Autoinstall.IsValidPackage("Unzip") && !Autoinstall.IsValidPackage("a") && !Autoinstall.IsValidPackage("-x")
      && !Autoinstall.IsValidPackage("x;rm") && !Autoinstall.IsValidPackage("unzip,"),
      "packages: only Debian package names are accepted");
Check(Autoinstall.HasStorage(Autoinstall.Template())
      && !Autoinstall.HasStorage("#cloud-config\nautoinstall:\n  version: 1\n  # storage:\n  #   config: []\n"),
      "render: a file without the storage token is detected, even if 'storage:' is still in it");
Check(Log.Redact("    password: \"$6$a$b\"\n    password: $6$a$b\n    username: u") == "    password: \"<redacted>\"\n    password: \"<redacted>\"\n    username: u",
      "log: password hashes are removed, quoted or not");
Check(Autoinstall.IsValidUser("ubuntu") && !Autoinstall.IsValidUser("Ubuntu") && !Autoinstall.IsValidUser("a b") && !Autoinstall.IsValidUser("x\"\n"),
      "username: only Ubuntu-valid names are accepted");

// ---------- ISO boot entry ----------

var entry = BootEntry.Parse("set timeout=30\nmenuentry \"Try or Install Ubuntu\" {\n\tset gfxpayload=keep\n\tlinux\t/casper/vmlinuz  --- quiet splash\n\tinitrd\t/casper/initrd\n}\n");
Check(entry is { Kernel: "/casper/vmlinuz", Initrd: "/casper/initrd" }
      && entry.InstallArguments("autoinstall ds=nocloud") == "autoinstall ds=nocloud --- quiet splash",
      "boot entry: kernel, initrd and arguments are read; ours go before ---");

Console.WriteLine(failures == 0 ? "All checks passed." : $"{failures} check(s) failed.");
return failures == 0 ? 0 : 1;
