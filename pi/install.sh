#!/bin/sh
# Installs glissando-pi as a system service. Run on the Raspberry Pi (or any Debian-based Linux) from this folder:
#     sudo ./install.sh
set -e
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
