#!/bin/bash
# Runs the boot script from Services/Autoinstall.cs (shipbottle-disks) against a fake /sys with two NVMe disks,
# two SATA disks and the USB disk, and checks which ones it hides. Linux only: the fake /sys needs symlinks.
# Usage: bash Tests/disks.sh
set -u
cd "$(dirname "$0")/.."

# The script as the template writes it: the lines between its heredoc markers, without the 14-space indent.
script=$(awk '/shipbottle-disks <<.EOF./ { on = 1; next } on && /^ *EOF$/ { exit } on { print substr($0, 15) }' Services/Autoinstall.cs)
fails=0

# Same id as Autoinstall.DiskId; Tests/Program.cs checks that the two agree.
id() { printf %s "$1" | LC_ALL=C tr -cd '[:alnum:]' | tr '[:upper:]' '[:lower:]' | sha256sum | cut -c1-16; }

# $1: ids to show. $2: serial number of the second SATA disk; empty for none.
# Prints what the script did: modules loaded, NVMe controllers let go, SATA disks deleted, ports with a udev rule.
run() {
  local T R P
  T=$(mktemp -d); R=$T/root; P=$R/sys/bus/pci
  mkdir -p "$T/bin" "$R/run" "$P/drivers/nvme"
  printf '#!/bin/sh\necho "$@" >> %s/modprobe\n' "$T" > "$T/bin/modprobe"
  printf '#!/bin/sh\n' > "$T/bin/sleep"; cp "$T/bin/sleep" "$T/bin/udevadm"; chmod +x "$T"/bin/*
  : > "$P/drivers/nvme/unbind"
  nvme() {
    local a=$P/devices/$4 c=$R/sys/class/nvme/$1
    mkdir -p "$a" "$c/$2"; echo 0x010802 > "$a/class"; : > "$a/driver_override"; ln -s "$P/drivers/nvme" "$a/driver"
    echo live > "$c/state"; printf '%-20s\n' "$3" > "$c/serial"; ln -s "$a" "$c/device"; echo "$5" > "$c/$2/eui"
  }
  nvme nvme0 nvme0c0n1 S4EWNX0R123456 0000:01:00.0 "00 25 38 84 71 b0 d3 e5"
  nvme nvme1 nvme1n1 OTHER-DISK 0000:02:00.0 "00 11 22 33 44 55 66 77"
  scsi() {
    local d=$R/sys/devices/pci0000:00/$2
    mkdir -p "$d" "$R/sys/class/scsi_device/$1"; : > "$d/delete"; ln -s "$d" "$R/sys/class/scsi_device/$1/device"
    [ -z "$3" ] || printf '\000\200\000\024%20s' "$3" > "$d/vpd_pg80"
  }
  scsi 0:0:0:0 0000:00:17.0/ata1/host0/target0:0:0/0:0:0:0 WD-WCC4N1234567
  scsi 1:0:0:0 0000:00:17.0/ata2/host1/target1:0:0/1:0:0:0 "$2"
  scsi 4:0:0:0 0000:00:14.0/usb2/2-1/2-1:1.0/host4/target4:0:0/4:0:0:0 USBROOT
  printf '%s\n' "$script" | sed -e "s#{{ShowDisksToken}}#$1#" -e "s#/sys/#$R/sys/#g" -e "s#/run/#$R/run/#g" > "$T/s.sh"
  PATH=$T/bin:$PATH sh "$T/s.sh"
  echo "load:$(cat "$T/modprobe" 2>/dev/null)" \
    "nvme:$(cat "$P/devices/0000:01:00.0/driver_override"),$(cat "$P/devices/0000:02:00.0/driver_override")" \
    "unbind:$(cat "$P/drivers/nvme/unbind")" \
    "sata:$(cat "$R/sys/class/scsi_device/0:0:0:0/device/delete"),$(cat "$R/sys/class/scsi_device/1:0:0:0/device/delete")" \
    "usb:$(cat "$R/sys/class/scsi_device/4:0:0:0/device/delete")" \
    "rules:$(echo $(grep -o '/ata[0-9]*/' "$R/run/udev/rules.d/90-shipbottle.rules" 2>/dev/null))"
  rm -rf "$T"
}

check() {
  if [ "$2" = "$3" ]; then echo "ok   $1"; else echo "FAIL $1"; echo "     got:  $2"; echo "     want: $3"; fails=$((fails + 1)); fi
}

[ -n "$script" ] || { echo "FAIL the script was not found in Services/Autoinstall.cs"; exit 1; }
sata1=S3Z1NB0K123456X
check "no disk to show: nothing is loaded or touched" \
  "$(run "" $sata1)" "load: nvme:, unbind: sata:, usb: rules:"
check "one NVMe (Windows' EUI-64 format) and one SATA disk shown; the others hidden, the SATA one for good" \
  "$(run "$(id 0025_3884_71B0_D3E5.) $(id $sata1)" $sata1)" \
  "load:-a nvme ahci nvme:,none unbind:0000:02:00.0 sata:1, usb: rules:/ata1/"
check "an NVMe disk is found by its serial number too" \
  "$(run "$(id OTHER-DISK)" $sata1)" \
  "load:-a nvme ahci nvme:none, unbind:0000:01:00.0 sata:1,1 usb: rules:/ata1/ /ata2/"
check "disks of another PC: every internal disk hidden, the USB disk kept" \
  "$(run deadbeefdeadbeef $sata1)" \
  "load:-a nvme ahci nvme:none,none unbind:0000:02:00.0 sata:1,1 usb: rules:/ata1/ /ata2/"
check "a SATA disk without a readable serial number stays hidden" \
  "$(run "$(id $sata1)" "")" \
  "load:-a nvme ahci nvme:none,none unbind:0000:02:00.0 sata:1,1 usb: rules:/ata1/ /ata2/"

[ "$fails" -eq 0 ] && echo "All boot script checks passed." || { echo "$fails boot script check(s) failed."; exit 1; }
