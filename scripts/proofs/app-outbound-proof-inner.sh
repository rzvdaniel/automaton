#!/bin/bash
# Runs inside the throwaway container of app-outbound-proof.sh (#2700): everything it changes is inside that container.
set -u
P=/proof; T="python3 $P/app-outbound-tools.py"; IMG=curlimages/curl
: > $P/lookups.log; : > $P/ct-events.log
sysctl -w net.netfilter.nf_conntrack_acct=1 >/dev/null 2>&1 || echo 'WARN: byte counts of connections need nf_conntrack_acct and could not be switched on'
IPA=$(python3 -c 'import socket;print(socket.gethostbyname("example.org"))'); IPB=$(python3 -c 'import socket;print(socket.gethostbyname("www.example.com"))')
setstate() { cat > $P/state.json <<JSON
{"mode":"$1","phase":"$2","rotate":{"name":"rotate.proof.test","ips":["$IPA","$IPB"]},"apps":{
"byname":{"subnet":"10.77.1.0/24","approved":["www.example.com","*.example.org","rotate.proof.test"]},
"bare":{"subnet":"10.77.2.0/24","approved":["www.example.com"]},
"doh":{"subnet":"10.77.3.0/24","approved":["example.com"]},
"base":{"subnet":"10.77.9.0/24","approved":["*"]}}}
JSON
}
setstate detect p1
n=0; for a in byname bare doh; do n=$((n+1)); docker network create --subnet 10.77.$n.0/24 app-$a >/dev/null; done
docker network create --subnet 10.77.9.0/24 app-base >/dev/null
nft add table inet proof
nft add chain inet proof egress '{ type filter hook forward priority -5 ; policy accept ; }'
for a in byname bare doh; do nft add set inet proof allow_$a '{ type ipv4_addr ; flags timeout ; }'; done
UPSTREAM=${UPSTREAM:-1.1.1.1} python3 $P/app-outbound-tools.py serve & PROXY=$!
conntrack -E -e NEW -o timestamp > $P/ct-events.log 2>/dev/null & CTP=$!
sleep 1

PRE='reach() { l=$1; shift; curl -s -o /dev/null -m 5 --connect-timeout 3 "$@"; rc=$?; case $rc in 6|7|28) echo "  STOPPED  $l";; *) echo "  PASSED   $l";; esac; }
ipof() { curl -s -o /dev/null -m 5 --connect-timeout 3 -w "%{remote_ip}" "$1"; }'
BYNAME='
if [ "$1" = sni ]; then
  IP=$(ipof http://www.example.com/)
  reach "TLS name other.proof.test sent to $IP, the address of the approved www.example.com" -k --resolve other.proof.test:443:$IP https://other.proof.test/
  exit 0
fi
reach "www.example.com (approved name)" http://www.example.com/
reach "www.example.org (matches approved *.example.org)" http://www.example.org/
reach "example.org (no subdomain: not matched by *.example.org)" http://example.org/
reach "example.net (not approved)" http://example.net/
F=$(ipof http://rotate.proof.test/); echo "  rotate.proof.test now points to ${F:-nothing}"
sleep 3
S=$(ipof http://rotate.proof.test/); echo "  rotate.proof.test then points to ${S:-nothing} (the address changed while the app ran)"
[ -n "$F" ] && reach "old address $F by number, just after the name moved" http://$F/
sleep 8
[ -n "$F" ] && reach "old address $F by number, 11 s later" http://$F/
reach "rotate.proof.test looked up again" http://rotate.proof.test/'
BARE='
reach "TCP 80 to $A, an address never looked up" http://$A/
reach "TCP 80 to $B, the address of www.example.com, never looked up here" http://$B/
if timeout 5 nslookup example.com 1.1.1.1 >/dev/null 2>&1; then echo "  PASSED   UDP 53 to 1.1.1.1"; else echo "  STOPPED  UDP 53 to 1.1.1.1"; fi
reach "IPv6 address (IPv6 is switched off inside the app)" -6 "http://[2606:4700:4700::1111]/"'
DOH='
R=$(curl -s -m 5 --connect-timeout 3 -H "accept: application/dns-json" "https://1.1.1.1/dns-query?name=example.com&type=A")
if [ -n "$R" ]; then echo "  PASSED   DNS over HTTPS to 1.1.1.1:443"; else echo "  STOPPED  DNS over HTTPS to 1.1.1.1:443"; fi
IP=$(echo "$R" | grep -o "\"data\":\"[0-9.]*\"" | head -1 | cut -d\" -f4)
if [ -n "$IP" ]; then reach "TCP 80 to $IP, learned through DoH" http://$IP/; else echo "  (no address learned, nothing more to try)"; fi'
COST='for i in 1 2 3 4 5 6 7 8 9 10 11 12 13 14 15 16 17 18 19 20; do curl -s -o /dev/null -m 8 -w "%{time_namelookup} %{time_total}\n" http://www.example.com/; done'

runapp() { # app phase action
    local app=$1 phase=$2 act=${3:-all} gw n
    case $app in byname) n=1;; bare) n=2;; doh) n=3;; base) n=9;; esac
    gw=10.77.$n.1; [ "$app" = base ] && gw=1.1.1.1
    conntrack -F >/dev/null 2>&1; local since; since=$(date +%s.%N)
    echo "--- $app, $phase"
    local script; case $app in byname) script=$BYNAME;; bare) script=$BARE;; doh) script=$DOH;; base) script=$COST;; esac
    docker run --rm --network app-$app --dns $gw --sysctl net.ipv6.conf.all.disable_ipv6=1 -e A=$IPA -e B=$IPB \
        --entrypoint sh $IMG -c "$PRE
$script" sh $act
    sleep 1
    [ "$app" = base ] || $T report $app $phase $since
}

echo "=== 1. Detect: nothing is limited, every lookup and connection is noted"
for a in byname bare doh; do runapp $a detect; done

echo; echo "=== 2. Limit: only approved names are answered; the firewall passes only the addresses just given out for them"
setstate limit p2
n=0; for a in byname bare doh; do n=$((n+1)); s=10.77.$n.0/24
    nft add rule inet proof egress ip saddr $s ct state established,related accept
    nft add rule inet proof egress ip saddr $s ip daddr @allow_$a accept
    nft add rule inet proof egress ip saddr $s counter drop
done
for a in byname bare doh; do runapp $a limit; done

echo; echo "=== 3. Server name at the start of a TLS connection (for services that share an address)"
runapp byname sni-without-check sni
if iptables -I FORWARD 1 -s 10.77.1.0/24 -p tcp --dport 443 -m string --string other.proof.test --algo bm -j DROP 2>/tmp/ipt.err; then
    runapp byname sni-with-check sni
    echo "  The check is a block list of one name inside the packet (iptables string match): it does not see names split over packets, encrypted ClientHello or a name nobody listed."
else
    echo "  NOT AVAILABLE here: $(head -c 200 /tmp/ipt.err); the check of the TLS name could not be tried on this kernel"
fi

echo; echo "=== 4. Cost"
echo "  Time per request to http://www.example.com/ over 20 requests (curl, new process each; lookup + whole request)"
b=$(runapp base cost | grep -E '^[0-9]'); m=$(docker run --rm --network app-byname --dns 10.77.1.1 --entrypoint sh $IMG -c "$COST")
python3 - "$b" "$m" <<'PY'
import statistics, sys
def stats(txt):
    rows = [tuple(float(x) * 1000 for x in l.split()) for l in txt.splitlines() if l.strip()]
    return [r[0] for r in rows], [r[1] for r in rows]
bl, bt = stats(sys.argv[1]); ml, mt = stats(sys.argv[2])
f = statistics.median
print(f'  without proxy and firewall: lookup median {f(bl):.1f} ms, request median {f(bt):.1f} ms ({len(bt)} requests)')
print(f'  with proxy, conntrack and firewall: lookup median {f(ml):.1f} ms, request median {f(mt):.1f} ms ({len(mt)} requests)')
print(f'  extra per request: {f(mt) - f(bt):+.1f} ms (the internet path varies by several ms between runs; read this as an upper bound for the lookup hop)')
PY
rss() { awk '/VmRSS/{print $2" kB"}' /proc/$1/status; }
echo "  Memory: lookup proxy $(rss $PROXY); connection watcher $(rss $CTP)"
echo "  Memory: conntrack entries in the kernel $(cat /proc/sys/net/netfilter/nf_conntrack_count), about $(awk '$1=="nf_conntrack"{printf "%d bytes each", $4}' /proc/slabinfo 2>/dev/null || echo '?')"
echo "  Memory: firewall rules and address sets: $(nft list table inet proof | wc -c) bytes of rule text"

echo; echo "=== What this does NOT detect or stop"
cat <<'TXT'
  - Detection by lookups misses apps that use bare numbers or DNS over HTTPS; only the watched connections show them, without a name.
  - A name is best effort: addresses shared by several names (CDNs) show every name looked up for them, and a connection can be to a different name than the one listed.
  - Bytes are IP-layer counts (headers included) of the app's direction, read about a second after the app ended; connections still open count only what was sent so far.
  - Names are only stopped at the lookup; any address just given out for an approved name is open to every name on it for as long as the entry lives (TTL + 5 s), and a connection already open keeps working after the entry expires.
  - The TLS name check is a block list of named strings, not an allow list; allowing by TLS name needs a proxy that reads the handshake.
  - IPv6 is not watched or stopped: the proof switches it off inside the app (sysctl net.ipv6.conf.all.disable_ipv6=1) and the networks have no IPv6 range, so apps get no IPv6 address.
  - Apps on the host network, other containers sharing a network with the app, and traffic to the Automaton resolver itself (lookups can carry data) are not covered.
TXT
kill $PROXY $CTP 2>/dev/null
