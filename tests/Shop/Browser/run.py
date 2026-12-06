import argparse
import functools
import http.server
from pathlib import Path
import subprocess
import tempfile
import time

parser = argparse.ArgumentParser()
parser.add_argument("site", type=Path)
parser.add_argument("browser", type=Path)
parser.add_argument("--timeout", type=int, default=1200, help="browser deadline in seconds")
args = parser.parse_args()
report = None


class Handler(http.server.SimpleHTTPRequestHandler):
    extensions_map = {**http.server.SimpleHTTPRequestHandler.extensions_map,
                      ".mjs": "text/javascript", ".js": "text/javascript", ".wasm": "application/wasm"}

    def do_POST(self):
        global report
        if self.path not in ("/result", "/progress"):
            self.send_error(404)
            return
        message = self.rfile.read(int(self.headers["Content-Length"])).decode()
        if self.path == "/result":
            report = message
        else:
            print(message, flush=True)
        self.send_response(204)
        self.end_headers()


with http.server.ThreadingHTTPServer(("127.0.0.1", 0), functools.partial(Handler, directory=args.site)) as server:
    server.timeout = 1
    url = f"http://127.0.0.1:{server.server_port}/"
    with tempfile.TemporaryDirectory(ignore_cleanup_errors=True) as profile:
        with subprocess.Popen([str(args.browser), "--headless", "--disable-gpu", "--no-first-run",
                               f"--user-data-dir={profile}", url],
                              stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL) as browser:
            try:
                deadline = time.monotonic() + args.timeout
                while report is None and time.monotonic() < deadline and browser.poll() is None:
                    server.handle_request()
            finally:
                browser.terminate()
print(report or "Browser exited or timed out before reporting the test results.")
raise SystemExit(0 if report and report.startswith("passed\n") else 1)
