#!/usr/bin/env bash
# Run at every boot by videoloop-fan-selftest.service, just before the player starts: spins the fan at full speed
# for a few seconds so whoever is in front of the Pi can see or hear that it works.
#
#   bash /opt/videoloop/fan-selftest.sh [payload folder]      (default: /boot/firmware/videoloop)
#
# The gpio-fan overlay in config.txt hands the pin to the kernel's gpio-fan driver, which registers a thermal
# cooling device (/sys/class/thermal/cooling_deviceN, type "gpio-fan"). Its cur_state is set to max_state and back
# to 0. While the Pi is below the fan temperature the thermal governor would switch the fan straight off again, so
# the thermal zone the fan is bound to is disabled for the test and always put back afterwards.
#
# Opt out: videoloop/no-fan-self-test.txt on the boot partition (the imager's FanSelfTest=false writes it).
# Never fails the boot: no "set -e", every write tolerates failure, always exit 0. Output goes to the journal
# (journalctl -u videoloop-fan-selftest).
set -uo pipefail
HERE="${1:-/boot/firmware/videoloop}"
# A variable so the script can be tried against a fake tree (VIDEOLOOP_THERMAL=/tmp/x).
THERMAL="${VIDEOLOOP_THERMAL:-/sys/class/thermal}"

# Long enough to notice the fan from across the room, short enough not to hold up the video much.
SPIN_SECONDS=5

if [ -e "$HERE/no-fan-self-test.txt" ]; then
  echo "Fan self-test: off ($HERE/no-fan-self-test.txt is present)."
  exit 0
fi

# The gpio-fan driver's cooling device; there is at most one fan.
fan=""
for device in "$THERMAL"/cooling_device*; do
  if [ "$(cat "$device/type" 2>/dev/null || true)" = gpio-fan ]; then
    fan="$device"
    break
  fi
done

if [ -z "$fan" ]; then
  echo "Fan self-test: no gpio-fan, skipping."
  exit 0
fi

max_state="$(cat "$fan/max_state" 2>/dev/null || true)"
if [ -z "$max_state" ] || [ "$max_state" = 0 ]; then
  echo "Fan self-test: $fan reports no max_state, skipping."
  exit 0
fi

# The zone the fan is bound to: a thermal_zoneN/cdevK link pointing at the fan's cooling device. The overlay binds
# it to the CPU zone, which is thermal_zone0 on a Pi, so that is the fallback.
zone=""
for link in "$THERMAL"/thermal_zone*/cdev*; do
  # cdevK is the link itself; cdevK_trip_point and cdevK_weight sit next to it.
  if [ -L "$link" ] && [ "$(readlink -f "$link" 2>/dev/null || true)" = "$(readlink -f "$fan")" ]; then
    zone="$(dirname "$link")"
    break
  fi
done

if [ -z "$zone" ] && [ -e "$THERMAL/thermal_zone0" ]; then
  zone="$THERMAL/thermal_zone0"
fi

zone_mode=""
if [ -n "$zone" ]; then
  zone_mode="$(cat "$zone/mode" 2>/dev/null || true)"
fi

# Always runs, also on a signal or timeout: fan back to off, zone back to how it was, so the governor takes over.
# Only called from the EXIT trap, which shellcheck cannot follow.
# shellcheck disable=SC2317
restore() {
  echo 0 2>/dev/null > "$fan/cur_state" || true
  if [ -n "$zone_mode" ]; then
    echo "$zone_mode" 2>/dev/null > "$zone/mode" || echo "Fan self-test: WARNING: could not set $zone/mode back to $zone_mode."
  fi
}
trap restore EXIT
trap 'exit 0' INT TERM

if [ -n "$zone_mode" ]; then
  echo disabled 2>/dev/null > "$zone/mode" || echo "Fan self-test: could not disable $zone; the governor may switch the fan off early."
fi

if echo "$max_state" 2>/dev/null > "$fan/cur_state"; then
  echo "Fan self-test: fan on for $SPIN_SECONDS s ($fan, state $max_state of $max_state; zone ${zone:-none}, mode ${zone_mode:-unknown})."
  sleep "$SPIN_SECONDS"
  echo "Fan self-test: done; the fan now follows the temperature again."
else
  echo "Fan self-test: WARNING: could not write $fan/cur_state."
fi

exit 0
