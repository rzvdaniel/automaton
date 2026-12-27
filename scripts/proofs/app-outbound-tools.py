#!/usr/bin/env python3
"""Helpers of app-outbound-proof.sh (#2700): a name-lookup proxy that notes and limits lookups, and the per-app report."""
import fnmatch, ipaddress, json, os, re, socket, struct, subprocess, sys, threading, time

DIR = '/proof'
STATE, LOOKUPS, EVENTS = f'{DIR}/state.json', f'{DIR}/lookups.log', f'{DIR}/ct-events.log'
GRACE = 5


def read_name(b, o):
    labels, end = [], None
    while True:
        n = b[o]
        if n == 0:
            o += 1
            break
        if n & 0xC0 == 0xC0:
            if end is None:
                end = o + 2
            o = ((n & 0x3F) << 8) | b[o + 1]
            continue
        labels.append(b[o + 1:o + 1 + n].decode('ascii', 'replace'))
        o += 1 + n
    return '.'.join(labels).lower(), (end if end is not None else o)


def parse_query(b):
    name, o = read_name(b, 12)
    qtype = struct.unpack('!H', b[o:o + 2])[0]
    return name, qtype, o + 4


def parse_answers(b):
    qd, an = struct.unpack('!HH', b[4:8])
    o = 12
    for _ in range(qd):
        _, o = read_name(b, o)
        o += 4
    out = []
    for _ in range(an):
        _, o = read_name(b, o)
        t, _c, ttl, rl = struct.unpack('!HHIH', b[o:o + 10])
        o += 10
        if t == 1 and rl == 4:
            out.append((socket.inet_ntoa(b[o:o + 4]), ttl))
        o += rl
    return out


def reply(q, qend, rcode, answers=(), ttl=0):
    body = q[12:qend]
    for ip in answers:
        body += b'\xc0\x0c' + struct.pack('!HHIH', 1, 1, ttl, 4) + socket.inet_aton(ip)
    return q[:2] + struct.pack('!HHHHH', 0x8180 | rcode, 1, len(answers), 0, 0) + body


def app_of(st, client):
    for app, cfg in st['apps'].items():
        if ipaddress.ip_address(client) in ipaddress.ip_network(cfg['subnet']):
            return app
    return None


def allow(app, ip, ttl):
    subprocess.run(['nft', 'add', 'element', 'inet', 'proof', f'allow_{app}', '{ %s timeout %ds }' % (ip, max(ttl, 2) + GRACE)], check=False)


def handle(sock, q, addr, counts):
    st = json.load(open(STATE))
    app = app_of(st, addr[0])
    if app is None:
        return
    name, qtype, qend = parse_query(q)
    limit = st['mode'] == 'limit'
    approved = any(fnmatch.fnmatchcase(name, p) for p in st['apps'][app]['approved'])
    ips = []
    if qtype != 1:
        resp, verdict = reply(q, qend, 0), 'empty answer (apps are IPv4 only)'
    elif limit and not approved:
        resp, verdict = reply(q, qend, 3), 'refused (NXDOMAIN)'
    else:
        verdict = 'answered'
        if name == st['rotate']['name']:
            key = (addr[0], st['phase'])
            n = counts.get(key, 0)
            counts[key] = n + 1
            ips = [(st['rotate']['ips'][min(n, 1)], 2)]
            resp = reply(q, qend, 0, [ips[0][0]], 2)
        else:
            up = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
            up.settimeout(3)
            try:
                up.sendto(q, (os.environ.get('UPSTREAM', '1.1.1.1'), 53))
                resp = up.recv(4096)
                ips = parse_answers(resp)
            except OSError:
                resp, verdict = reply(q, qend, 2), 'upstream failed'
            finally:
                up.close()
        if limit:
            for ip, ttl in ips:
                allow(app, ip, ttl)
    sock.sendto(resp, addr)
    with open(LOOKUPS, 'a') as f:
        f.write(json.dumps({'t': time.time(), 'app': app, 'name': name, 'type': 'A' if qtype == 1 else qtype,
                            'verdict': verdict, 'ips': [i for i, _ in ips]}) + '\n')


def serve():
    s = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
    s.bind(('0.0.0.0', 53))
    counts = {}
    while True:
        q, addr = s.recvfrom(4096)
        threading.Thread(target=handle, args=(s, q, addr, counts), daemon=True).start()


def report(app, phase, since):
    st = json.load(open(STATE))
    net = ipaddress.ip_network(st['apps'][app]['subnet'])
    gw = str(next(net.hosts()))
    when = {}
    for line in open(EVENTS):
        m = re.match(r'\[(\d+\.\d+)\]\s+\[NEW\]\s+(\w+)\s+\d+\s+\d+\s+(?:[A-Z_]+\s+)?src=(\S+) dst=(\S+) sport=(\d+) dport=(\d+)', line)
        if m:
            when[(m[2], m[3], m[4], m[5], m[6])] = float(m[1])
    names, lookups = {}, []
    for line in open(LOOKUPS):
        r = json.loads(line)
        if r['app'] == app and r['t'] >= since:
            lookups.append(r)
            for ip in r['ips']:
                names.setdefault(ip, [])
                if r['name'] not in names[ip]:
                    names[ip].append(r['name'])
    conns, skipped = [], 0
    out = subprocess.run(['conntrack', '-L'], capture_output=True, text=True).stdout
    for line in out.splitlines():
        m = re.match(r'(tcp|udp)\s+\d+\s+\d+\s+(?:[A-Z_]+\s+)?src=(\S+) dst=(\S+) sport=(\d+) dport=(\d+)(?:\s+packets=(\d+) bytes=(\d+))?', line)
        if not m or ipaddress.ip_address(m[2]) not in net or ipaddress.ip_address(m[3]) in net:
            continue
        if m[3] == gw:
            skipped += 1
            continue
        conns.append((when.get((m[1], m[2], m[3], m[4], m[5]), 0.0), m[1].upper(), m[3], m[5], m[7] or '?', m[6] or '?'))
    conns.sort()
    print(f'  CONTACTED (watched connections, {len(conns)}; lookups sent to the Automaton resolver at {gw} not listed: {skipped})')
    print('    time (UTC)      proto  address:port                    packets  bytes sent  name from lookups')
    for t, proto, dst, port, byt, pk in conns:
        ts = time.strftime('%H:%M:%S', time.gmtime(t)) + f'.{int((t % 1) * 1000):03d}' if t else '?'
        print(f'    {ts:<15} {proto:<6} {dst + ":" + port:<31} {pk:>7}  {byt:>10}  {", ".join(names.get(dst, [])) or "- (no lookup seen)"}')
    print(f'  DETECTED (name lookups answered on this app\'s network, {len(lookups)})')
    for r in lookups:
        print(f'    {r["name"]:<26} {r["type"]:<4} {", ".join(r["ips"]) or "-":<34} {r["verdict"]}')
    unnamed = [c for c in conns if c[2] not in names]
    print(f'  MATCH {len(conns) - len(unnamed)} of {len(conns)} connections have a name from a lookup; {len(unnamed)} were contacted without any lookup the proxy saw')


if __name__ == '__main__':
    if sys.argv[1] == 'serve':
        serve()
    elif sys.argv[1] == 'report':
        report(sys.argv[2], sys.argv[3], float(sys.argv[4]))
