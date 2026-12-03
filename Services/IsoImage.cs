using System.Management;
using System.Text.RegularExpressions;

namespace Shipbottle.Services;

// Mounts the Ubuntu ISO with Windows' built-in ISO support (read-only, nothing is copied) so QEMU can
// load the installer's kernel directly and pass it the arguments for an unattended install.
public sealed partial class IsoImage : IDisposable
{
    private readonly ManagementObject _image;
    private readonly bool _mountedByUs;

    public string Root { get; }
    public BootEntry Boot { get; }
    public string KernelPath => ToWindowsPath(Boot.Kernel);
    public string InitrdPath => ToWindowsPath(Boot.Initrd);

    private IsoImage(ManagementObject image, bool mountedByUs, string root, BootEntry boot)
    {
        _image = image;
        _mountedByUs = mountedByUs;
        Root = root;
        Boot = boot;
    }

    [GeneratedRegex(@"Ubuntu\S*\s+(\d+)\.(\d+)")]
    private static partial Regex VersionPattern();

    public static IsoImage Open(string isoPath)
    {
        string escaped = isoPath.Replace(@"\", @"\\").Replace("\"", "\\\"");
        var image = new ManagementObject(new ManagementScope(DiskService.Scope),
            new ManagementPath($"MSFT_DiskImage.ImagePath=\"{escaped}\",StorageType=1"), null);
        image.Get();

        bool mountedByUs = image["Attached"] is not true;
        Log.Info($"ISO {isoPath}: {new FileInfo(isoPath).Length} bytes, already mounted: {!mountedByUs}");
        if (mountedByUs)
        {
            // Access 3 = read-only.
            DiskService.Invoke(image, "Mount", new() { ["Access"] = (ushort)3, ["NoDriveLetter"] = false }).Dispose();
        }

        IsoImage? iso = null;
        try
        {
            string root = WaitForDriveLetter(image);
            string info = ReadText(root, @".disk\info");
            Log.Info($"ISO mounted at {root}; .disk/info: {info.Trim()}");
            var version = VersionPattern().Match(info);
            if (!version.Success)
                throw new InstallException("This ISO isn't an Ubuntu installer.");
            if (int.Parse(version.Groups[1].Value) * 100 + int.Parse(version.Groups[2].Value) < 2404)
                throw new InstallException("Shipbottle needs Ubuntu 24.04 or newer; older installers can't install unattended.");

            var boot = BootEntry.Parse(ReadText(root, @"boot\grub\grub.cfg"))
                ?? throw new InstallException("The ISO's boot menu couldn't be read.");
            iso = new IsoImage(image, mountedByUs, root, boot);
            Log.Info($"Boot entry: kernel {boot.Kernel}, initrd {boot.Initrd}, arguments '{boot.Arguments}'");
            if (!File.Exists(iso.KernelPath) || !File.Exists(iso.InitrdPath))
                throw new InstallException("The installer's kernel wasn't found on the ISO.");
            return iso;
        }
        catch
        {
            if (iso is not null) iso.Dispose();
            else if (mountedByUs) TryDismount(image);
            throw;
        }
    }

    public void Dispose()
    {
        if (_mountedByUs) TryDismount(_image);
        _image.Dispose();
    }

    private string ToWindowsPath(string isoPath) => Path.Combine(Root, isoPath.TrimStart('/').Replace('/', '\\'));

    private static string ReadText(string root, string relative)
    {
        string path = Path.Combine(root, relative);
        return File.Exists(path) ? File.ReadAllText(path) : "";
    }

    private static string WaitForDriveLetter(ManagementObject image)
    {
        for (int i = 0; i < 20; i++)
        {
            foreach (ManagementObject v in image.GetRelated("MSFT_Volume"))
            {
                using (v)
                {
                    char c = Convert.ToChar(v["DriveLetter"] ?? '\0');
                    if (char.IsLetter(c)) return $@"{c}:\";
                }
            }
            Thread.Sleep(500);
        }
        throw new InstallException("Windows mounted the ISO but didn't give it a drive letter.");
    }

    private static void TryDismount(ManagementObject image)
    {
        try { DiskService.Invoke(image, "Dismount", new()).Dispose(); }
        catch { /* Leaving the ISO mounted is harmless; the user can eject it in Explorer. */ }
    }
}
