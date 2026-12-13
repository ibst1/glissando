#!/bin/sh
# Installs glissando-pi as a system service. Run on the Raspberry Pi (or any Debian-based Linux) from this folder:
#     sudo ./install.sh          this machine as one more screen of a Glissando PC
#     sudo ./install.sh hid      this machine's mouse and keyboard also drive a computer beside it (a Chromebook,
#                                a Mac, a PC, a tablet) that it reaches as a Bluetooth keyboard and mouse
set -e
mode=${1:-screen}
[ "$(id -u)" -eq 0 ] || { echo "Run with sudo: sudo ./install.sh"; exit 1; }
here=$(cd "$(dirname "$0")" && pwd)

apt-get install -y python3 python3-cryptography python3-evdev python3-dbus-next bluez || {
    echo "Some packages are missing from apt; installing them with pip instead."
    apt-get install -y python3 python3-pip bluez
    pip3 install --break-system-packages cryptography evdev dbus-next 2>/dev/null || pip3 install cryptography evdev dbus-next
}

echo uinput > /etc/modules-load.d/glissando-pi.conf
modprobe uinput || true

mkdir -p /opt/glissando-pi
rm -rf /opt/glissando-pi/glissando_pi
cp -r "$here/glissando_pi" /opt/glissando-pi/

if [ "$mode" = hid ]; then
    if [ ! -f /etc/glissando-hid.conf ]; then
        pass=$(sed -n 's/^passphrase *= *//p' /etc/glissando-pi.conf 2>/dev/null | head -1)
        if [ -z "$pass" ]; then
            printf "Passphrase of your Glissando PCs (Enter if no Windows PC takes part): "
            read -r pass
        fi
        cat > /etc/glissando-hid.conf <<CONF
# glissando-hid settings. After a change: sudo systemctl restart glissando-hid
passphrase = $pass
# side = right          # where the Bluetooth computer (Chromebook) stands: left right up down
#                       #   (default: opposite the PC, else right)
# pc_side = left        # where the PC stands (default: learnt from the PC's Screens tab)
other_width = 1920      # the Bluetooth computer's screen as it shows it (Chromebook: Settings,
other_height = 1080     #   Device, Displays, Display size "looks like")
# pointer = absolute    # relative if the pointer does not move on the other computer (then pair again)
# speed = 1.0           # this machine's pointer speed
# other_speed = 1.0     # the pointer speed on the Bluetooth computer
# accel = 1.0           # pointer acceleration, 0 for none
# switch_key = scrolllock
# name = $(hostname)
CONF
        chmod 600 /etc/glissando-hid.conf
    fi
    # glissando-hid includes the screen satellite: the two must not both offer it.
    systemctl disable --now glissando-pi 2>/dev/null || true
    cp "$here/glissando-hid.service" /etc/systemd/system/
    systemctl daemon-reload
    systemctl enable glissando-hid
    systemctl restart glissando-hid
    sleep 3
    systemctl --no-pager status glissando-hid | head -15
    echo
    echo "Done. Now pair: on the other computer open Bluetooth settings and add '$(hostname)'."
    echo "Settings: /etc/glissando-hid.conf   Log: journalctl -u glissando-hid -f"
    exit 0
fi

if [ ! -f /etc/glissando-pi.conf ]; then
    printf "Passphrase (the one shown in Glissando's settings on the PC): "
    read -r pass
    cat > /etc/glissando-pi.conf <<CONF
# glissando-pi settings. After a change: sudo systemctl restart glissando-pi
passphrase = $pass
# name = $(hostname)
# layout = se        # the PC's keyboard layout: se fi no dk de us gb (default: this machine's)
# width = 1280       # desktop size; set both when the screen is rotated (default: read from the displays)
# height = 720
# speed = 1.0
CONF
    chmod 600 /etc/glissando-pi.conf
fi

cp "$here/glissando-pi.service" /etc/systemd/system/
systemctl daemon-reload
systemctl enable glissando-pi
systemctl restart glissando-pi
sleep 3
systemctl --no-pager status glissando-pi | head -15
echo
echo "Done. Follow the log with: journalctl -u glissando-pi -f"
