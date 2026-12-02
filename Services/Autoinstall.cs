using System.Text.RegularExpressions;

namespace UsbUbuntuInstaller.Services;

public static partial class Autoinstall
{
    // Username format Ubuntu accepts. It goes into the autoinstall file, so nothing else is allowed.
    [GeneratedRegex("^[a-z_][a-z0-9_-]{0,31}$")]
    private static partial Regex UserPattern();

    public static bool IsValidUser(string user) => UserPattern().IsMatch(user);

    // Preview only: the password hash and the disk layout are filled in when Install runs.
    public static string Preview(string user, int efiMb, int linuxGb) => $$"""
        autoinstall:
          version: 1
          identity:
            hostname: ubuntu-usb
            username: {{user}}
            password: "<generated from the password on install>"
          storage:
            # filled in on install from the selected disk: EFI {{efiMb}} MB, Ubuntu {{linuxGb}} GB
          late-commands:
            - |
              cat > /target/etc/default/grub.d/99-no-nvme.cfg <<'EOF'
              GRUB_CMDLINE_LINUX_DEFAULT="$GRUB_CMDLINE_LINUX_DEFAULT modprobe.blacklist=nvme"
              EOF
            - curtin in-target -- update-grub
            - grep -q modprobe.blacklist=nvme /target/boot/grub/grub.cfg
            - test -f /target/boot/efi/EFI/BOOT/BOOTX64.EFI
          shutdown: poweroff
        """;

    // TextBox turns line endings into \r; normalize before comparing or using the text.
    public static string Normalize(string text) => text.Replace("\r\n", "\n").Replace('\r', '\n');
}
