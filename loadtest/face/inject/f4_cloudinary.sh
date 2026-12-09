#!/usr/bin/env bash
# F4: make the FACE Cloudinary account slow, then unreachable, from the API host. NOT RUN, never tested; needs root, iptables and tc.
#   FROM=120 SLOW_FOR=90 DOWN_FOR=90 DELAY_MS=3000 ./f4_cloudinary.sh        (FROM seconds after the k6 start)
# Cloudinary addresses change, so the script resolves api.cloudinary.com and res.cloudinary.com at start and acts on those addresses only.
# If the API reaches Cloudinary through a proxy or another host name, change HOSTS. The injection is real only if k6 shows busy_at_frames > 0.
# The delay uses a tc netem class on the default interface filtered to those IPs; REJECT/DROP is iptables on the OUTPUT chain. Undo is in the trap.
source "$(dirname "$0")/env.sh"
HOSTS="${HOSTS:-api.cloudinary.com res.cloudinary.com}"
IFACE="${IFACE:-$(ip route show default | awk '{print $5; exit}')}"
IPS=$(for h in $HOSTS; do getent ahostsv4 "$h" | awk '{print $1}'; done | sort -u)
undo() { for ip in $IPS; do iptables -D OUTPUT -d "$ip" -j DROP 2>/dev/null; done; tc qdisc del dev "$IFACE" root 2>/dev/null; stamp "undone"; }
trap undo EXIT
sleep "${FROM:-120}"
stamp "SLOW: ${DELAY_MS:-3000} ms on $IPS"
tc qdisc add dev "$IFACE" root handle 1: prio
tc qdisc add dev "$IFACE" parent 1:3 handle 30: netem delay "${DELAY_MS:-3000}ms"
for ip in $IPS; do tc filter add dev "$IFACE" protocol ip parent 1:0 prio 3 u32 match ip dst "$ip"/32 flowid 1:3; done
sleep "${SLOW_FOR:-90}"
tc qdisc del dev "$IFACE" root
stamp "DOWN: drop packets to $IPS"
for ip in $IPS; do iptables -I OUTPUT -d "$ip" -j DROP; done
sleep "${DOWN_FOR:-90}"
undo; trap - EXIT
stamp "recovered: watch CloudinaryDeletions drain (seed/verify.sql 7)"
