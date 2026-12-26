import importlib.util
import os
import sys
import tempfile
import uuid

from fastapi.testclient import TestClient

root = tempfile.mkdtemp()
os.environ["RUNNER_SCRIPTS_DIR"] = os.path.join(root, "apps")
here = os.path.dirname(os.path.abspath(__file__))
path = os.path.join(here, "..", "..", "src", "Automaton.Runner", "fastapi_server", "main.py")
spec = importlib.util.spec_from_file_location("runner_main", path)
module = importlib.util.module_from_spec(spec)
spec.loader.exec_module(module)
client = TestClient(module.app)

app_id, target_id = str(uuid.uuid4()), str(uuid.uuid4())
frontend = os.path.join(root, "apps", app_id, "targets", target_id, "runtime", "frontend")
os.makedirs(frontend)
with open(os.path.join(frontend, "index.html"), "w") as f:
    f.write("hi")
secret = os.path.join(root, "secret.txt")
with open(secret, "w") as f:
    f.write("secret")
os.symlink(secret, os.path.join(frontend, "link.txt"))


def read(p):
    return client.post("/api/runtime-file", json={"app_id": app_id, "deployment_target_id": target_id, "path": p})


failures = []


def check(name, ok):
    if not ok:
        failures.append(name)
    print(("ok   " if ok else "FAIL ") + name)


check("runtime file inside the app is returned", read("index.html").status_code == 200)
check("parent path is refused", read("../../../../../../secret.txt").status_code == 400)
check("link leaving the folder is refused", read("link.txt").status_code == 400)

check("unknown target answers 404", client.post("/api/runtime-file", json={"app_id": app_id, "deployment_target_id": str(uuid.uuid4())}).status_code == 404)
resolve = module._resolve_app_paths
module._resolve_app_paths = lambda *a: (_ for _ in ()).throw(RuntimeError("secret detail /srv/x"))
unexpected = read("index.html")
check("unexpected error answers a fixed text", unexpected.status_code == 500 and "secret detail" not in unexpected.text and "/srv/x" not in unexpected.text)
module._resolve_app_paths = resolve

base = f"/internal/apps/{app_id}/targets/{target_id}/api/files"
for session in ("../../etc", "xyz", "0" * 32):
    check(f"download {session!r} answers 404", client.get(f"{base}/{session}").status_code == 404)
check("upload address is gone", client.post(f"{base}/upload", files={"file": ("a.txt", b"x")}).status_code == 404)

sys.exit(1 if failures else 0)
