#!/usr/bin/env bash
# Pushover alert when PuckTracker stops writing snapshots. Run every 10 minutes by
# pucktracker-watchdog.timer. It checks the data, not the process, because every outage so far
# looked healthy from systemd's side at some point: a hang at 0% CPU (2026-08-30), a process
# up but scanning empty (2026-10-18), and a 4.5-day crash loop after the Steam token
# expired (2026-11-29). Alerts once when data goes stale, again every REMIND_HOURS while it
# stays stale, and once when it recovers.
#
# Needs PUSHOVER_TOKEN and PUSHOVER_USER (from /etc/pucktracker-watchdog.env) and reads
# DATABASE_URL from the tracker's own .env.

set -uo pipefail

TRACKER_DIR=${TRACKER_DIR:-/root/PuckTracker}
STALE_MINUTES=${STALE_MINUTES:-40}
REMIND_HOURS=${REMIND_HOURS:-6}
STATE_FILE=${STATE_FILE:-/var/lib/pucktracker-watchdog/state}
UNIT=pucktracker

set -a
# shellcheck disable=SC1091
. "$TRACKER_DIR/.env"
set +a

notify() {
    local title=$1
    local message=$2
    curl -fsS --max-time 20 \
        -A "pucktracker-watchdog/1.0" \
        --form-string "token=$PUSHOVER_TOKEN" \
        --form-string "user=$PUSHOVER_USER" \
        --form-string "title=$title" \
        --form-string "message=$message" \
        https://api.pushover.net/1/messages.json > /dev/null \
        || echo "Pushover send failed" >&2
}

# A best guess at why, from systemd and the last log lines that are not the server table.
diagnose() {
    local active status
    active=$(systemctl is-active "$UNIT")
    status=$(systemctl show -p ExecMainStatus --value "$UNIT")

    if [ "$status" = "78" ]; then
        echo "Steam login needs a human (token missing or rejected). On dallas:"
        echo "cd $TRACKER_DIR && sudo systemctl stop $UNIT && ./PuckTracker --once && sudo systemctl start $UNIT"
        return
    fi

    echo "service: $active (last exit $status)"
    journalctl -u "$UNIT" --no-pager -n 400 -o cat \
        | grep -iE "\[Steam\]|\[version\]|outdated|not answering|timed out|failed|exiting|error|exception" \
        | tail -n 4
}

now=$(date +%s)
read -r state last_alert down_since 2> /dev/null < "$STATE_FILE" || state=ok

if ! age=$(psql "$DATABASE_URL" -Atc \
    "select coalesce(floor(extract(epoch from now() - max(timestamp)) / 60), -1) from psl_snapshots" 2>&1); then
    problem="The watchdog cannot query the database: $age"
elif [ "$age" -lt 0 ]; then
    problem="psl_snapshots is empty."
elif [ "$age" -gt "$STALE_MINUTES" ]; then
    problem="No snapshot for $age minutes."
else
    problem=""
fi

if [ -z "$problem" ]; then
    if [ "$state" = "down" ]; then
        gap_hours=$(( (now - down_since) / 3600 ))
        notify "PuckTracker recovered" "Snapshots are being written again. Down for about ${gap_hours}h (plus the ${STALE_MINUTES} min before the first alert)."
    fi
    echo "ok" > "$STATE_FILE"
    exit 0
fi

echo "$problem"

if [ "$state" != "down" ]; then
    notify "PuckTracker is down" "$problem
$(diagnose)"
    echo "down $now $now" > "$STATE_FILE"
elif [ $(( now - last_alert )) -ge $(( REMIND_HOURS * 3600 )) ]; then
    notify "PuckTracker still down" "$problem
$(diagnose)"
    echo "down $now $down_since" > "$STATE_FILE"
fi
