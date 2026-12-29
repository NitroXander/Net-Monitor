#!/usr/bin/env python3
"""Run the real Linux daemon in isolated network namespaces. Requires root."""
import argparse
import json
import os
from pathlib import Path
import shutil
import signal
import socket
import subprocess
import sys
import tempfile
import time


def run(*args, check=True, **kwargs):
    return subprocess.run(list(map(str, args)), check=check, text=True, errors="replace",
                          stdout=subprocess.PIPE, stderr=subprocess.STDOUT, **kwargs)


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("service")
    parser.add_argument("--ui-tests", help="UI test assembly to run against the real service")
    parser.add_argument("--ui-output", default="artifacts/linux-ui-service")
    args = parser.parse_args()
    service = str(Path(args.service).resolve())
    if os.geteuid() != 0:
        raise SystemExit("Run with sudo.")

    suffix = str(os.getpid())
    host = "nmh" + suffix
    peer = "nmp" + suffix
    reader = "nmread" + suffix
    admin = "nmadmin" + suffix
    outsider = "nmout" + suffix
    users = []
    created_groups = []
    processes = []
    daemon = None
    temp = Path(tempfile.mkdtemp(prefix="netmonitor-it-"))
    os.chmod(temp, 0o755)
    runtime = temp / "run"
    data = temp / "data"
    sock = runtime / "netmonitor.sock"
    log_path = temp / "daemon.log"

    def ns(namespace, *command, **kw):
        return run("ip", "netns", "exec", namespace, *command, **kw)

    def request(op, user=None, **fields):
        payload = json.dumps({"op": op, **fields}) + "\n"
        if user:
            code = (
                "import socket,sys\n"
                "s=socket.socket(socket.AF_UNIX,socket.SOCK_STREAM)\n"
                "s.settimeout(20)\n"
                "try:\n"
                " s.connect(sys.argv[1])\n"
                " s.sendall(sys.stdin.buffer.read())\n"
                " f=s.makefile('rb')\n"
                " print(f.readline().decode(),end='')\n"
                "except PermissionError:\n"
                " print('{\"ok\":false,\"error\":\"socket permission denied\"}')\n"
            )
            result = run("runuser", "-u", user, "--", sys.executable, "-c", code, sock, input=payload)
            return json.loads(result.stdout)
        with socket.socket(socket.AF_UNIX, socket.SOCK_STREAM) as s:
            s.settimeout(20)
            s.connect(str(sock))
            s.sendall(payload.encode())
            with s.makefile("rb") as f:
                return json.loads(f.readline())

    def ok(op, **fields):
        response = request(op, **fields)
        if not response.get("ok"):
            raise AssertionError(f"{op} failed: {response}")
        return response

    failures = []

    def curl(address="198.51.100.2", binary="curl"):
        result = ns(host, binary, "--noproxy", "*", "-fsS", "--max-time", "3",
                    f"http://{address}:18080/", check=False)
        success = result.returncode == 0 and result.stdout.startswith("netmonitor-test")
        if not success:
            print(f"curl {address} exited {result.returncode}: {result.stdout[:300]}", file=sys.stderr, flush=True)
        return success

    def python_client():
        code = (
            "import urllib.request\n"
            "o=urllib.request.build_opener(urllib.request.ProxyHandler({}))\n"
            "print(o.open('http://198.51.100.2:18080/',timeout=3).read().decode())\n"
        )
        result = ns(host, sys.executable, "-c", code, check=False)
        return result.returncode == 0 and "netmonitor-test" in result.stdout

    def check(condition, message, required=False):
        # Record failures and keep going so that one run reports every problem.
        if condition:
            print("PASS", message, flush=True)
        elif required:
            raise AssertionError(message)
        else:
            print("FAIL", message, flush=True)
            failures.append(message)

    try:
        run("ip", "netns", "add", host)
        run("ip", "netns", "add", peer)
        run("ip", "link", "add", "nma" + suffix, "type", "veth", "peer", "name", "nmb" + suffix)
        run("ip", "link", "set", "nma" + suffix, "netns", host)
        run("ip", "link", "set", "nmb" + suffix, "netns", peer)
        for namespace, interface, addresses in (
            (host, "nma" + suffix, ("192.168.50.1/24", "198.51.100.1/24")),
            (peer, "nmb" + suffix, ("192.168.50.2/24", "198.51.100.2/24")),
        ):
            ns(namespace, "ip", "link", "set", "lo", "up")
            for address in addresses:
                ns(namespace, "ip", "addr", "add", address, "dev", interface)
            ns(namespace, "ip", "link", "set", interface, "up")

        for group in ("netmonitor", "netmonitor-admin"):
            if run("getent", "group", group, check=False).returncode != 0:
                run("groupadd", "--system", group)
                created_groups.append(group)
        for user, groups in (
            (reader, "netmonitor"),
            (admin, "netmonitor-admin"),
            (outsider, ""),
        ):
            command = ["useradd", "--no-create-home", "--shell", "/usr/sbin/nologin"]
            if groups:
                command += ["-G", groups]
            run(*command, user)
            users.append(user)

        server_code = """
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
class H(BaseHTTPRequestHandler):
 def do_GET(self):
  body=b'netmonitor-test' + b'x'*100000
  self.send_response(200)
  self.send_header('Content-Length',str(len(body)))
  self.end_headers()
  try: self.wfile.write(body)
  except OSError: pass
 def log_message(self,*args): pass
ThreadingHTTPServer(('0.0.0.0',18080),H).serve_forever()
"""
        processes.append(subprocess.Popen(["ip", "netns", "exec", peer, sys.executable, "-c", server_code]))
        log = open(log_path, "w")
        daemon = subprocess.Popen(
            ["ip", "netns", "exec", host, service, "--data-dir", str(data), "--socket", str(sock), "--test-instance"],
            stdout=log, stderr=subprocess.STDOUT)
        for _ in range(100):
            if sock.exists():
                try:
                    if request("live").get("ok"):
                        break
                except OSError:
                    pass
            if daemon.poll() is not None:
                raise RuntimeError("Daemon exited during startup.")
            time.sleep(0.2)
        else:
            raise RuntimeError("Daemon did not start.")

        def span():
            now = int(time.time())
            return {"from": now - 600, "to": now + 60}

        def wait_for(fn, timeout=25):
            deadline = time.time() + timeout
            while time.time() < deadline:
                value = fn()
                if value:
                    return value
                time.sleep(0.5)
            return fn()

        def start_daemon():
            return subprocess.Popen(
                ["ip", "netns", "exec", host, service, "--data-dir", str(data), "--socket", str(sock), "--test-instance"],
                stdout=log, stderr=subprocess.STDOUT)

        def stop_daemon():
            # ip netns exec may remain as a parent; signal the actual daemon.
            for child in run("pgrep", "-f", service, check=False).stdout.split():
                try:
                    if os.path.realpath(f"/proc/{child}/exe") == os.path.realpath(service):
                        os.kill(int(child), signal.SIGTERM)
                except ProcessLookupError:
                    pass
            daemon.wait(timeout=15)

        check(curl(), "Unrestricted HTTP request", required=True)
        curl_path = os.path.realpath(shutil.which("curl"))
        found = wait_for(lambda: any(
            a["key"] == curl_path and a["in"] > 0
            for sample in ok("live")["live"]["samples"]
            for a in sample.get("apps", [])))
        if not found:
            # Determine whether longer connections are attributed correctly.
            ns(host, "curl", "--noproxy", "*", "-fsS", "--max-time", "5", "--limit-rate", "50k",
               "http://198.51.100.2:18080/", check=False)
            time.sleep(2)
            print("Connections after slower request:", json.dumps(ok("connections")), file=sys.stderr, flush=True)
            print("History after slower request:", json.dumps(ok("connectionHistory", **span())), file=sys.stderr, flush=True)
            print("Live traffic:", json.dumps(ok("live")), file=sys.stderr, flush=True)
            print("Applications:", json.dumps(ok("apps")), file=sys.stderr, flush=True)
            print(ns(host, "nft", "list", "ruleset", check=False).stdout, file=sys.stderr, flush=True)
        check(found, "Traffic attributed to curl", required=True)
        check(not ok("live")["live"].get("captureError"), "Packet capture active")
        check(any(a["key"] == curl_path for a in ok("apps")["apps"]), "Application list contains curl", required=True)

        initial = ok("getSettings")["settings"]
        initial["virusTotalAuto"] = False
        initial["logBlocked"] = True
        ok("setSettings", settings=initial)
        time.sleep(0.5)

        check(request("live", user=reader).get("ok"), "Reader can view monitoring data")
        check(not request("setAppMode", user=reader, appKey=curl_path, mode=1).get("ok"), "Reader cannot change firewall")
        check(not request("live", user=outsider).get("ok"), "Unauthorized user cannot read data")
        check(request("setAppMode", user=admin, appKey=curl_path, mode=1).get("ok"), "Administrator can change firewall")
        check(not curl(), "Blocked application cannot connect")
        check(python_client(), "Other application remains allowed")
        blocked = wait_for(lambda: ok("blocked", **span()).get("blocked"), 10)
        check(bool(blocked), "Blocked connection attempts recorded")

        ok("setAppMode", appKey=curl_path, mode=3)
        check(curl("192.168.50.2"), "Local-only application can reach local network")
        check(not curl("198.51.100.2"), "Local-only application cannot reach Internet address")

        ok("setAppMode", appKey=curl_path, mode=2)
        check(curl(), "Inbound block still permits outgoing connections")

        ok("setAppMode", appKey=curl_path, mode=0)
        ok("setAppMode", appKey=curl_path, mode=4, seconds=60)
        app = next(a for a in ok("apps")["apps"] if a["key"] == curl_path)
        check(app["mode"] == 4 and app["tempUntil"] > int(time.time()), "Temporary firewall rule stored")
        check(not curl(), "Temporary outbound block enforced")
        ok("setAppMode", appKey=curl_path, mode=0)

        state = ok("setFirewall", firewall={"createProfile": "Integration"})["firewall"]
        check(state["activeProfile"] == "Integration", "Firewall profile created")

        ok("setRateLimit", appKey=curl_path, flag=True, rateBits=400000)
        started = time.time()
        result = ns(host, "curl", "--noproxy", "*", "-fsS", "--max-time", "15",
                    "http://198.51.100.2:18080/", check=False)
        elapsed = time.time() - started
        check(result.returncode == 0, "Rate-limited request completes")
        check(elapsed >= 0.8, f"Download rate limit delays traffic ({elapsed:.2f}s)")
        ok("setRateLimit", appKey=curl_path, flag=True, rateBits=0)

        ok("setFirewall", firewall={"blockAll": True})
        check(not curl() and not python_client(), "Block all stops application traffic")
        ok("setFirewall", firewall={"blockAll": False})
        ok("setAppMode", appKey=curl_path, mode=1)
        ok("setFirewall", firewall={"enabled": False})
        check(curl(), "Disabling firewall restores traffic")
        ok("setFirewall", firewall={"enabled": True})
        ok("setAppMode", appKey=curl_path, mode=0)

        usage = wait_for(lambda: [u for u in ok("appUsage", **span()).get("usage", [])
                                  if u["key"] == curl_path and u["in"] > 0])
        check(bool(usage), "Historical application usage recorded")
        check(sum(p["in"] for p in ok("series", bucketSeconds=60, **span())["series"]) > 0, "Traffic series recorded")
        now = int(time.time())
        past = ok("appUsage", **{"from": now - 172800, "to": now - 86400})
        check(not past.get("usage"), "Custom date range excludes unrelated traffic")
        check(any(h["key"] == "198.51.100.2" or h.get("name") == "198.51.100.2"
                  for h in ok("hostUsage", **span())["usage"]), "Remote host usage recorded")
        connections = wait_for(lambda: [c for c in ok("connections").get("connections", [])
                                        if c["appKey"] == curl_path and c.get("in", 0) > 0], 5)
        check(bool(connections), "Recent connections listed")

        settings = ok("getSettings")["settings"]
        settings.update({"dailyLimitMb": 2048, "monthlyLimitMb": 51200,
                         "blockedDomains": ["blocked-netmonitor-test.example"]})
        ok("setSettings", settings=settings)
        saved = ok("getSettings")["settings"]
        check(saved["dailyLimitMb"] == 2048 and saved["monthlyLimitMb"] == 51200, "Data plan settings saved")
        hosts = data / "hosts"
        check(wait_for(lambda: hosts.exists() and "blocked-netmonitor-test.example" in hosts.read_text(), 10),
              "Domain blocking writes the hosts file")
        settings["blockedDomains"] = []
        ok("setSettings", settings=settings)
        check(wait_for(lambda: not hosts.exists() or "blocked-netmonitor-test.example" not in hosts.read_text(), 10),
              "Removing domain blocks clears hosts entries")
        check(ok("dataUsage")["dataUsage"]["today"] > 0, "Data plan usage recorded")

        devices = ok("devices", flag=True).get("devices")
        check(isinstance(devices, list), "Network scanner returns devices")
        for op in ("connections", "map", "alerts", "protection", "trafficTypes", "totals",
                   "networkUsage", "appStarts", "geoStatus", "firewall"):
            ok(op, bucketSeconds=60, **span())
        check(True, "Remaining monitoring queries succeed")

        ok("setPassword", text="integration-password")
        locked = request("setAppMode", appKey=curl_path, mode=1)
        check(not locked.get("ok") and locked.get("locked"), "Password protects firewall changes")
        ok("setPassword", text="", password="integration-password")
        ok("setAppMode", appKey=curl_path, mode=0)

        if args.ui_tests:
            output = str(Path(args.ui_output).resolve())
            result = subprocess.run(["dotnet", str(Path(args.ui_tests).resolve()), output, "--socket", str(sock)],
                                    text=True, errors="replace", timeout=240)
            check(result.returncode == 0, "Desktop UI works with the real Linux service")

        ok("setAppMode", appKey=curl_path, mode=1)
        stop_daemon()
        check(daemon.returncode == 0, "Daemon shuts down cleanly")

        daemon = start_daemon()

        def ready():
            if daemon.poll() is not None:
                raise RuntimeError("Daemon exited during restart.")
            try:
                return request("live").get("ok")
            except OSError:
                return False

        check(wait_for(ready, 20), "Daemon restarts", required=True)
        check(ok("getSettings")["settings"]["dailyLimitMb"] == 2048, "Settings persist after restart")
        check(not curl(), "Firewall rules persist after restart")
        check(any(u["key"] == curl_path for u in ok("appUsage", **span())["usage"]), "History persists after restart")
        # Connections move to history once they go idle or the service stops.
        history = ok("connectionHistory", **span()).get("connections", [])
        check(any(c["appKey"] == curl_path for c in history), "Connection history recorded after shutdown")

        # After a restart there is no learning period, so an unseen application raises an alert.
        ok("setAppMode", appKey=curl_path, mode=0)
        newcomer = temp / "netmonitor-newcomer"
        shutil.copy(curl_path, newcomer)
        newcomer_path = os.path.realpath(newcomer)
        check(curl(binary=newcomer), "New application can connect")
        alerted = wait_for(lambda: any(a["kind"] == "newApp" and a.get("appKey") == newcomer_path
                                       for a in ok("alerts").get("alerts") or []), 10)
        check(alerted, "New application alerts recorded")
        ok("clearAlerts")
        check(not any(a["kind"] == "newApp" for a in ok("alerts").get("alerts") or []), "Alerts can be cleared")
        stop_daemon()
        check(daemon.returncode == 0, "Restarted daemon shuts down cleanly")
        if failures:
            raise AssertionError("Failed checks: " + "; ".join(failures))
        print("Linux integration tests passed.")
    except BaseException:
        for command in (("nft", "list", "ruleset"), ("cat", "/proc/net/netfilter/nfnetlink_queue")):
            print(f"--- {' '.join(command)} ---", file=sys.stderr)
            print(ns(host, *command, check=False).stdout, file=sys.stderr)
        if log_path.exists():
            print("--- daemon log ---", file=sys.stderr)
            print(log_path.read_text(errors="replace"), file=sys.stderr)
        raise
    finally:
        if daemon is not None and daemon.poll() is None:
            for child in run("pgrep", "-f", service, check=False).stdout.split():
                try:
                    if os.path.realpath(f"/proc/{child}/exe") == os.path.realpath(service):
                        os.kill(int(child), signal.SIGTERM)
                except ProcessLookupError:
                    pass
            try:
                daemon.wait(timeout=10)
            except subprocess.TimeoutExpired:
                daemon.kill()
        for p in processes:
            p.terminate()
            try:
                p.wait(timeout=5)
            except subprocess.TimeoutExpired:
                p.kill()
        for namespace in (host, peer):
            run("ip", "netns", "del", namespace, check=False)
        for user in users:
            run("userdel", user, check=False)
        for group in created_groups:
            run("groupdel", group, check=False)
        try:
            log.close()
        except NameError:
            pass
        shutil.rmtree(temp, ignore_errors=True)


if __name__ == "__main__":
    main()
