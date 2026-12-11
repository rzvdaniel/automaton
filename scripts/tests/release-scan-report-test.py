import json, os, subprocess, sys, tempfile
here = os.path.dirname(os.path.abspath(__file__))
script = os.path.join(here, "..", "ci", "scan-report.py")
d = tempfile.mkdtemp()
def run(alerts, nmap="", allow="", name="t", extra=()):
    z = os.path.join(d, "z.json"); json.dump({"site": [{"@name": "s", "alerts": alerts}]}, open(z, "w"))
    a = os.path.join(d, "a.txt"); open(a, "w").write(allow)
    n = os.path.join(d, "n.gnmap"); open(n, "w").write(nmap)
    r = subprocess.run([sys.executable, "-I", script, "--allowlist", a, "--zap", f"{name}={z}", "--nmap", n, *extra], capture_output=True, text=True)
    return r.returncode, r.stdout
csp = {"pluginid": "10038", "alert": "CSP Header Not Set", "riskcode": "2", "instances": [{"uri": "https://x/store"}]}
med = {"pluginid": "90001", "alert": "Some medium", "riskcode": "2", "instances": [{"uri": "https://x/"}]}
ok = "Host: 1.2.3.4 ()\tPorts: 22/open/tcp//ssh///, 443/open/tcp//https///"
assert run([], ok)[0] == 0
assert run([med], ok)[0] == 0
rc, out = run([csp], ok); assert rc == 1 and "CSP Header Not Set" in out
assert run([csp], ok, "10038 /store accepted for now\n")[0] == 0
assert run([], ok + ", 5432/open/tcp//postgresql///")[0] == 1
assert run([{"pluginid": "1", "alert": "h", "riskcode": "3", "instances": []}], ok)[0] == 1
leak = {"pluginid": "90022", "alert": "Application Error Disclosure", "riskcode": "2", "instances": [{"uri": "https://x/api/apps/1"}]}
assert run([leak], ok)[0] == 0  # unsigned baseline: only a medium
rc, out = run([leak], ok, name="api-spec"); assert rc == 1 and "Application Error Disclosure" in out
fj = os.path.join(d, "f.json")
z = os.path.join(d, "z.json"); json.dump({"site": [{"@name": "s", "alerts": [csp, med]}]}, open(z, "w"))
a = os.path.join(d, "a.txt"); open(a, "w").write("")
subprocess.run([sys.executable, "-I", script, "--allowlist", a, "--zap", f"t={z}", "--failing-json", fj], capture_output=True, text=True)
assert [f["id"] for f in json.load(open(fj))] == ["10038"]  # only the failing finding, not the medium
sqli_uris = [f"https://x/api/endpoint-{i}" for i in range(6)]
sqli = {"pluginid": "40018", "alert": "SQL Injection", "riskcode": "3", "instances": [{"uri": u} for u in sqli_uris]}
rc, out = run([sqli], ok, name="api-spec", extra=("--warn-rule", "40018"))
assert rc == 0 and "0 finding(s) fail the check." in out
for u in sqli_uris:
    assert f"- **warning**: SQL Injection [40018] on {u} (api-spec)" in out
other_high = {"pluginid": "99999", "alert": "Other High", "riskcode": "3", "instances": [{"uri": "https://x/api/other"}]}
rc, out = run([sqli, other_high], ok, name="api-spec", extra=("--warn-rule", "40018"))
assert rc == 1 and "**warning**: SQL Injection [40018]" in out and "**high**: Other High [99999]" in out
rc, out = run([sqli], ok, name="api-spec")
assert rc == 1 and "**high**: SQL Injection [40018]" in out
# Exact path and parameter allowlist matching (#1916):
proj_exact = {"pluginid": "40018", "alert": "SQL Injection", "riskcode": "3", "instances": [{"uri": "https://x/api/Projects"}]}
proj_longer = {"pluginid": "40018", "alert": "SQL Injection", "riskcode": "3", "instances": [{"uri": "https://x/api/Projects/00000000-0000-0000-0000-000000000001/reactivate"}]}
assert run([proj_exact], ok, "40018 /api/Projects audited false positive\n", name="api-spec")[0] == 0
rc, out = run([proj_longer], ok, "40018 /api/Projects audited false positive\n", name="api-spec")
assert rc == 1 and "/api/Projects/00000000-0000-0000-0000-000000000001/reactivate" in out
chat_provider = {"pluginid": "40018", "alert": "SQL Injection", "riskcode": "3", "instances": [{"uri": "https://x/api/AiChatHistory/sessions/active?provider=a&resourceType=b", "param": "provider"}]}
chat_resource = {"pluginid": "40018", "alert": "SQL Injection", "riskcode": "3", "instances": [{"uri": "https://x/api/AiChatHistory/sessions/active?provider=a&resourceType=b", "param": "resourceType"}]}
chat_longer = {"pluginid": "40018", "alert": "SQL Injection", "riskcode": "3", "instances": [{"uri": "https://x/api/AiChatHistory/sessions/active/extra?provider=a", "param": "provider"}]}
allow_chat = "40018 /api/AiChatHistory/sessions/active?provider audited false positive\n"
assert run([chat_provider], ok, allow_chat, name="api-spec")[0] == 0
rc, out = run([chat_resource], ok, allow_chat, name="api-spec")
assert rc == 1 and "SQL Injection [40018]" in out
rc, out = run([chat_longer], ok, allow_chat, name="api-spec")
assert rc == 1 and "/api/AiChatHistory/sessions/active/extra" in out
pii = {"pluginid": "10062", "alert": "PII Disclosure", "riskcode": "3", "instances": [{"uri": "https://x/api/User/GetUserProfile", "evidence": "4111111111111111"}]}
rc, out = run([pii], ok, name="api-spec"); assert rc == 1 and "matched `4111111111111111`" in out
rc, out = run([pii], ok, name="api-spec", extra=("--warn-rule", "10062")); assert rc == 0 and "**warning**: PII Disclosure" in out
# Wildcard allowlist paths and the shipped 10055 lines (#2358):
def csp10055(host, path): return {"pluginid": "10055", "alert": "CSP: Wildcard Directive", "riskcode": "2", "instances": [{"uri": f"https://{host}.x{path}"}]}
shipped = open(os.path.join(here, "..", "ci", "scan-allowlist.txt"), encoding="utf-8").read()
for host, path in (("studio", "/"), ("api", "/a/appId"), ("api", "/api/public/store/front"), ("api", "/runtime-tunnel/apps/appId/targets/deploymentTargetId/path"), ("api", "/slug/media/path")):
    rc, out = run([csp10055(host, path)], ok, shipped); assert rc == 0 and f"- allowed: CSP: Wildcard Directive on https://{host}.x{path}" in out, path
for host, path in (("api", "/"), ("apps", "/a/appId"), ("studio", "/a/appId"), ("api", "/api/other"), ("api", "/a/appId/more"), ("api", "/api/x/media/y")):
    rc, out = run([csp10055(host, path)], ok, shipped); assert "- allowed" not in out and f"[10055] on https://{host}.x{path}" in out, (host, path)
for line in shipped.splitlines():
    if line.startswith("10055"):
        assert "configure.py" in line, line
# Shipped false-positive lines match only the proven rule, method, endpoint and parameter (#2367):
def hit(rule, method, path, param="", host="api"):
    return {"pluginid": rule, "alert": "Finding", "riskcode": "3", "instances": [{"uri": f"https://{host}.x{path}", "method": method, "param": param}]}
proven = [("40018", "GET", "/api/Apps/id"), ("40018", "PUT", "/api/Apps/id"), ("40018", "GET", "/api/Organizations/id"),
    ("40018", "DELETE", "/api/Organizations/id%27+x"), ("40018", "POST", "/api/action-schedules"),
    ("40018", "POST", "/api/action-schedules/id+x/enable"), ("40018", "POST", "/api/action-schedules/id%27+x/disable"),
    ("6", "GET", "/api/public/marketplace/apps?category=a", "category")]
for finding in proven:
    rc, out = run([hit(*finding)], ok, shipped, name="api-full"); assert rc == 0 and "- allowed" in out, finding
unproven = [("40018", "DELETE", "/api/Apps/id"), ("40018", "PUT", "/api/Organizations/id"), ("40018", "PUT", "/api/Runners/id"),
    ("40018", "PUT", "/api/action-schedules/id/enable"), ("40018", "GET", "/api/action-schedules"), ("40018", "GET", "/api/Apps/tags"),
    ("40018", "GET", "/api/Apps/identity"), ("40018", "PUT", "/api/Apps/id/runner"), ("40018", "POST", "/api/Apps/id"),
    ("40018", "GET", "/api/public/marketplace/apps?category=a", "category"), ("6", "GET", "/api/public/marketplace/apps?search=a", "search"),
    ("6", "POST", "/api/public/marketplace/apps", "category"), ("6", "GET", "/api/Apps/id"), ("40019", "PUT", "/api/Apps/id"),
    ("40018", "POST", "/api/action-schedules", "", "studio")]
for finding in unproven:
    rc, out = run([hit(*finding)], ok, shipped, name="api-full"); assert rc == 1 and "- allowed" not in out, finding
many = {"pluginid": "40018", "alert": "Finding", "riskcode": "3", "instances":
    [{"uri": f"https://api.x/api/action-schedules/id+{i}/enable", "method": "POST"} for i in range(6)] + [{"uri": "https://api.x/api/Runners/id", "method": "PUT"}]}
rc, out = run([many], ok, shipped, name="api-full"); assert rc == 1 and "**high**: Finding [40018] on https://api.x/api/Runners/id" in out
both = hit("40018", "PUT", "/api/Apps/id"); both["instances"].append({**both["instances"][0], "method": "DELETE"})
assert run([both], ok, shipped, name="api-full")[0] == 1
print("ok")

for cmd, fails in (("false", False), ("true", True)):
    hit = {"pluginid": "40018", "alert": "SQL Injection", "riskcode": "3", "instances": [{"uri": "https://x/api/q?a=1", "param": "a", "attack": "1' OR '1'='1", "method": "GET"}]}
    rc, out = run([hit], ok, name="api-spec", extra=("--recheck", cmd))
    assert (rc == 1) == fails, out
    assert ("**warning**" in out and "did not repeat" in out) == (not fails), out
sys.path.insert(0, os.path.join(here, "..", "ci"))
import importlib
rep = importlib.import_module("sqli-repeat")
rep.SLOW_SECONDS = 99
send = lambda url, m, f: (500, "") if "OR" in url else (200, "")
assert rep.repeats(send, "https://x/q?a=1", "GET", "a", "1 OR 1=1")
flaky = iter([(200, ""), (500, "")] + [(200, "")] * 9)
assert not rep.repeats(lambda *a: next(flaky), "https://x/q?a=1", "GET", "a", "1 OR 1=1")
assert not rep.repeats(lambda *a: (500, ""), "https://x/q?a=1", "GET", "a", "x")
seen = []
def post(url, m, f):
    seen.append((m, f))
    return (500, "") if f and "OR" in f["a"] else (200, "")
assert rep.repeats(post, "https://x/api/q", "PUT", "a", "1 OR 1=1") and seen[0] == ("PUT", {"a": "1"})
assert rep.repeats(lambda *a: (404, ""), "https://x/api/q", "PUT", "a", "1 OR 1=1")
assert rep.repeats(lambda *a: (500, ""), "https://x/api/q", "PUT", "", "1 OR 1=1")
print("scan report tests passed")
