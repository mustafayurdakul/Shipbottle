using System.Text.RegularExpressions;

namespace Shipbottle.Services;

// The kernel, initrd and kernel arguments of the first entry in the ISO's GRUB menu.
public sealed partial record BootEntry(string Kernel, string Initrd, string Arguments)
{
    [GeneratedRegex(@"^\s*linux\s+(\S+)(.*)$", RegexOptions.Multiline)]
    private static partial Regex LinuxLine();

    [GeneratedRegex(@"^\s*initrd\s+(\S+)", RegexOptions.Multiline)]
    private static partial Regex InitrdLine();

    public static BootEntry? Parse(string grubCfg)
    {
        var linux = LinuxLine().Match(grubCfg);
        var initrd = InitrdLine().Match(grubCfg);
        if (!linux.Success || !initrd.Success) return null;
        return new BootEntry(linux.Groups[1].Value, initrd.Groups[1].Value, linux.Groups[2].Value.Trim());
    }

    // Our arguments go before "---": Ubuntu copies whatever follows it into the installed system,
    // and "autoinstall" must not end up there.
    public string InstallArguments(string extra)
    {
        int sep = Arguments.IndexOf("---", StringComparison.Ordinal);
        return sep < 0
            ? $"{extra} {Arguments}".Trim()
            : $"{Arguments[..sep].Trim()} {extra} {Arguments[sep..]}".Trim();
    }
}
