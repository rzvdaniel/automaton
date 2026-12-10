#!/usr/bin/env bash
# The full scan's canary (#2348): one place for its name, port and the ZAP rule the scan must report. Sourced by release-install-check.sh
# (starts it on the throwaway scan server only) and release-full-scan.sh (checks the report); never part of the install bundle or a release.
canary_name=ci-scan-canary
canary_label=canary
canary_port=8089
canary_rule_id=40012
canary_path=/reflect

canary_host() { echo "$canary_label.$1"; }
canary_url() { echo "http://$(canary_host "$1"):$canary_port$canary_path?q=canary"; }

canary_start_script() {
    cat <<REMOTE
docker rm -f $canary_name >/dev/null 2>&1 || true
docker run -d --name $canary_name --restart no -p $canary_port:8000 python:3.12-alpine python -c '
import http.server, urllib.parse
class H(http.server.BaseHTTPRequestHandler):
    def do_GET(self):
        q = urllib.parse.parse_qs(urllib.parse.urlsplit(self.path).query).get("q", [""])[0]
        body = ("<html><body>" + q + "</body></html>").encode()
        self.send_response(200)
        self.send_header("Content-Type", "text/html")
        self.send_header("Content-Length", str(len(body)))
        self.end_headers()
        self.wfile.write(body)
http.server.HTTPServer(("", 8000), H).serve_forever()' >/dev/null
for i in \$(seq 1 30); do curl -fsS -m 3 "http://127.0.0.1:$canary_port$canary_path?q=x" >/dev/null 2>&1 && exit 0; sleep 2; done
echo 'The canary did not start' >&2; exit 1
REMOTE
}
