using System.Security.Cryptography;
using System.Text;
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
    // The internal disks the user unchecked: DiskId values separated by spaces. Empty hides all of them.
    public const string ShowDisksToken = "${SHOW_DISKS}";

    // Written to the serial port by the commands below; the app reads them to know how the install ended.
    public const string SuccessMarker = "SHIPBOTTLE-INSTALL-OK";
    public const string FailureMarker = "SHIPBOTTLE-INSTALL-FAILED";
    // Stage markers for the progress display: the install has started; the final settings are running.
    public const string InstallingMarker = "SHIPBOTTLE-STAGE-INSTALL";
    public const string ConfiguringMarker = "SHIPBOTTLE-STAGE-CONFIGURE";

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
              cat > /target/etc/default/grub.d/99-hide-disks.cfg <<'EOF'
              GRUB_CMDLINE_LINUX_DEFAULT="$GRUB_CMDLINE_LINUX_DEFAULT modprobe.blacklist=nvme,ahci"
              EOF
            - curtin in-target -- update-grub
            - grep -q modprobe.blacklist=nvme,ahci /target/boot/grub/grub.cfg
            - |
              cat > /target/usr/local/sbin/shipbottle-disks <<'EOF'
              #!/bin/sh
              # Written by Shipbottle. Ubuntu starts with the nvme and ahci drivers off (modprobe.blacklist=nvme,ahci),
              # so every internal NVMe and SATA disk is hidden. This turns the drivers on and hides again every disk
              # except the ones unchecked in Shipbottle, so disks of other PCs stay hidden too. A disk is listed by the
              # first 16 hex digits of the SHA-256 of its serial number, EUI-64 or NGUID (letters and digits only, lowercase).
              show=" {{ShowDisksToken}} "
              [ "$show" = "  " ] && exit 0
              export LC_ALL=C
              hashid() { tr -cd '[:alnum:]' | tr '[:upper:]' '[:lower:]' | sha256sum | cut -c1-16; }
              # Reads an id from stdin; true when it is one of the disks to show.
              shown() { case "$show" in *" $(hashid) "*) return 0 ;; esac; return 1; }
              modprobe -a nvme ahci || exit 1
              # SATA: modprobe returns once the ports are probed. Each disk goes on its own, as its controller
              # may also hold disks to show. vpd_pg80 is a 4-byte header, then the serial number.
              # Deleting is not for good: libata adds the disk again after a resume or a link reset, so a udev
              # rule deletes whatever shows up on that port again.
              mkdir -p /run/udev/rules.d
              for s in /sys/class/scsi_device/*/device; do
                p=$(readlink -f "$s")
                case "$p" in */ata[0-9]*) ;; *) continue ;; esac
                tail -c +5 "$s/vpd_pg80" 2>/dev/null | shown && continue
                printf 'ACTION=="add", SUBSYSTEM=="scsi", ENV{DEVTYPE}=="scsi_device", DEVPATH=="*%s*", ATTR{delete}="1"\n' \
                  "$(echo "$p" | grep -o '/ata[0-9]*/')" >> /run/udev/rules.d/90-shipbottle.rules
                echo 1 > "$s/delete"
              done
              udevadm control --reload 2>/dev/null
              # NVMe controllers start in the background: wait up to 10 s until each is live and lists its disks.
              want=$(grep -lx 0x010802 /sys/bus/pci/devices/*/class | wc -l)
              i=0
              while [ $i -lt 50 ]; do
                ready=0
                for c in /sys/class/nvme/nvme*; do
                  [ "$(cat "$c/state" 2>/dev/null)" = live ] && ls -d "$c"/nvme*n* >/dev/null 2>&1 && ready=$((ready + 1))
                done
                [ $ready -ge "$want" ] && break
                sleep 0.2
                i=$((i + 1))
              done
              for c in /sys/class/nvme/nvme*; do
                [ -e "$c/serial" ] || continue
                keep=no
                for f in "$c/serial" "$c"/nvme*n*/eui "$c"/nvme*n*/nguid; do
                  [ -r "$f" ] && shown < "$f" && keep=yes
                done
                [ $keep = yes ] && continue
                # driver_override keeps nvme from taking the controller again until the next boot.
                d=$(readlink -f "$c/device")
                [ -e "$d/driver" ] || continue
                echo none > "$d/driver_override"
                basename "$d" > "$d/driver/unbind"
              done
              EOF
              chmod 755 /target/usr/local/sbin/shipbottle-disks
              cat > /target/etc/systemd/system/shipbottle-disks.service <<'EOF'
              [Unit]
              Description=Show the internal disks chosen in Shipbottle
              DefaultDependencies=no
              After=systemd-udevd.service
              Before=local-fs-pre.target
              [Service]
              Type=oneshot
              ExecStart=/usr/local/sbin/shipbottle-disks
              [Install]
              WantedBy=sysinit.target
              EOF
            - curtin in-target -- systemctl enable shipbottle-disks.service
            - test -f /target/boot/efi/EFI/BOOT/BOOTX64.EFI
            - echo {{SuccessMarker}} > /dev/ttyS0
          error-commands:
            - echo {{FailureMarker}} > /dev/ttyS0
          shutdown: poweroff
        """;

    // user must already pass IsValidUser: it goes into the YAML as it is.
    public static string Render(string template, string user, string passwordHash, string storageJson, IEnumerable<string> shownDisks) =>
        Normalize(template).Replace(UserToken, user).Replace(PasswordToken, passwordHash).Replace(StorageToken, storageJson)
            .Replace(ShowDisksToken, string.Join(' ', shownDisks));

    // How the boot script recognizes a disk: the first 16 hex digits of the SHA-256 of its serial number,
    // letters and digits only, lowercase. Windows may report an NVMe disk's serial, EUI-64 or NGUID; the script
    // tries all three. A SATA disk is matched by its serial. Hashed so the log and the USB disk carry no serial numbers. Empty when there is no serial.
    public static string DiskId(string serial)
    {
        string id = new string(serial.Where(char.IsAsciiLetterOrDigit).ToArray()).ToLowerInvariant();
        return id.Length == 0 ? "" : Convert.ToHexStringLower(SHA256.HashData(Encoding.ASCII.GetBytes(id)))[..16];
    }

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
