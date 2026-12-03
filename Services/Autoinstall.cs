using System.Text.Json;
using System.Text.RegularExpressions;

namespace Shipbottle.Services;

public static partial class Autoinstall
{
    // Filled in when Install runs. Users may edit everything else in the Advanced settings.
    public const string PasswordToken = "${PASSWORD_HASH}";
    public const string StorageToken = "${STORAGE}";
    // The Username field, so it still applies after the file was edited by hand.
    public const string UserToken = "${USERNAME}";

    // Written to the serial port by the commands below; the app reads them to know how the install ended.
    public const string SuccessMarker = "SHIPBOTTLE-INSTALL-OK";
    public const string FailureMarker = "SHIPBOTTLE-INSTALL-FAILED";
    // Stage markers for the progress display: the install has started; the final settings are running.
    public const string InstallingMarker = "SHIPBOTTLE-STAGE-INSTALL";
    public const string ConfiguringMarker = "SHIPBOTTLE-STAGE-CONFIGURE";
    // On the installer's kernel command line when "Install drivers on first boot" is on.
    public const string DriversFlag = "shipbottle.drivers=1";

    public const string MetaData = "instance-id: shipbottle\n";

    // Username format Ubuntu accepts. It goes into the autoinstall file, so nothing else is allowed.
    [GeneratedRegex("^[a-z_][a-z0-9_-]{0,31}$")]
    private static partial Regex UserPattern();

    public static bool IsValidUser(string user) => UserPattern().IsMatch(user);

    public static string Template() => $$"""
        #cloud-config
        autoinstall:
          version: 1
          identity:
            hostname: shipbottle
            username: {{UserToken}}
            password: "{{PasswordToken}}"
          storage:
            config: {{StorageToken}}
          early-commands:
            - echo {{InstallingMarker}} > /dev/ttyS0
            # Installer steps to the serial port too, so Shipbottle's log shows how long each one took.
            # Its own systemd unit: a plain background process is stopped when this command ends.
            - |
              systemd-run --unit=shipbottle-steps --collect sh -c 'journalctl -f -n0 -o cat | grep --line-buffered -E "(start|finish): " | grep --line-buffered -vE "_(GET|POST|PUT)" > /dev/ttyS0'
          late-commands:
            - echo {{ConfiguringMarker}} > /dev/ttyS0
            - |
              cat > /target/etc/default/grub.d/99-no-nvme.cfg <<'EOF'
              GRUB_CMDLINE_LINUX_DEFAULT="$GRUB_CMDLINE_LINUX_DEFAULT modprobe.blacklist=nvme"
              EOF
            - curtin in-target -- update-grub
            - grep -q modprobe.blacklist=nvme /target/boot/grub/grub.cfg
            - test -f /target/boot/efi/EFI/BOOT/BOOTX64.EFI
            # Drivers are picked on the real PC: this VM has no graphics card to detect.
            # Runs at boot until it succeeds once (it needs internet); new drivers work after a restart.
            - |
              grep -qw {{DriversFlag}} /proc/cmdline || exit 0
              cat > /target/etc/systemd/system/shipbottle-drivers.service <<'EOF'
              [Unit]
              Description=Install the recommended drivers for this PC (Shipbottle)
              Wants=network-online.target
              After=network-online.target
              ConditionPathExists=!/var/lib/shipbottle/drivers-installed
              [Service]
              Type=oneshot
              ExecStart=/bin/sh -c 'apt-get update --error-on=any && ubuntu-drivers install && mkdir -p /var/lib/shipbottle && touch /var/lib/shipbottle/drivers-installed'
              Restart=on-failure
              RestartSec=5min
              [Install]
              WantedBy=multi-user.target
              EOF
              systemctl --root=/target enable shipbottle-drivers.service
            - echo {{SuccessMarker}} > /dev/ttyS0
          error-commands:
            - echo {{FailureMarker}} > /dev/ttyS0
          shutdown: poweroff
        """;

    // user must already pass IsValidUser: it goes into the YAML as it is.
    public static string Render(string template, string user, string passwordHash, string storageJson) =>
        Normalize(template).Replace(UserToken, user).Replace(PasswordToken, passwordHash).Replace(StorageToken, storageJson);

    // Without a storage section Ubuntu's installer would erase the whole disk, so it must stay.
    public static bool HasStorage(string userData) => userData.Contains("storage:", StringComparison.Ordinal);

    // Curtin storage config: every existing partition is kept as it is (preserve: true); only
    // Shipbottle's two partitions are formatted. Inside the VM the USB disk is the only disk, /dev/vda.
    // JSON is valid YAML, so this drops straight into the template.
    public static string Storage(IReadOnlyList<PartitionInfo> partitions, uint espNumber, uint rootNumber)
    {
        var items = new List<Dictionary<string, object>>
        {
            new() { ["type"] = "disk", ["id"] = "disk0", ["path"] = "/dev/vda", ["ptable"] = "gpt", ["preserve"] = true, ["grub_device"] = false },
        };
        foreach (var p in partitions.OrderBy(p => p.Number))
        {
            var item = new Dictionary<string, object>
            {
                ["type"] = "partition", ["id"] = $"part{p.Number}", ["device"] = "disk0",
                ["number"] = p.Number, ["offset"] = p.Offset, ["size"] = p.Size, ["preserve"] = true,
            };
            if (p.Number == espNumber)
            {
                item["flag"] = "boot";
                item["grub_device"] = true;
            }
            // Without this the installer rewrites every flag-less partition as "Linux filesystem":
            // seen on 26.04 with the MSR, and an NTFS data partition would vanish from Windows.
            else if (p.GptType.Length > 0) item["partition_type"] = p.GptType.Trim('{', '}');
            items.Add(item);
        }
        items.Add(new() { ["type"] = "format", ["id"] = "fs-esp", ["volume"] = $"part{espNumber}", ["fstype"] = "fat32", ["label"] = "SHIPBOTTLE", ["preserve"] = false });
        items.Add(new() { ["type"] = "format", ["id"] = "fs-root", ["volume"] = $"part{rootNumber}", ["fstype"] = "ext4", ["label"] = "shipbottle", ["preserve"] = false });
        items.Add(new() { ["type"] = "mount", ["id"] = "mount-root", ["device"] = "fs-root", ["path"] = "/" });
        items.Add(new() { ["type"] = "mount", ["id"] = "mount-esp", ["device"] = "fs-esp", ["path"] = "/boot/efi" });
        return JsonSerializer.Serialize(items);
    }

    // TextBox turns line endings into \r; normalize before comparing or using the text.
    public static string Normalize(string text) => text.Replace("\r\n", "\n").Replace('\r', '\n');
}
