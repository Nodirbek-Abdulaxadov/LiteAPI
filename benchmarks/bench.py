#!/usr/bin/env python3
"""LiteAPI vs ASP.NET Core HTTP benchmark.

Publishes the apps in this folder, then for each round starts one server at a
time, checks every endpoint answers what the others answer, warms it up and
measures every endpoint with bombardier. Rounds are interleaved (round 2
starts after every framework finished round 1, in a rotated order), and the
reported number per framework and endpoint is the median round by 2xx/s.

    python3 benchmarks/bench.py                      # everything, defaults
    python3 benchmarks/bench.py --rounds 1 --duration 5
    python3 benchmarks/bench.py --frameworks liteapi-rust,aspnet-minimal

Needs: .NET 10 SDK, bombardier (go install github.com/codesenberg/bombardier@latest),
and for liteapi-rust the native listener built
(cd LiteAPI/liteapi_rust && cargo build --release).
Writes results/<date>-<os>.md (tables) and .json (every round).
"""

import argparse
import datetime
import json
import os
import platform
import re
import shutil
import signal
import socket
import statistics
import subprocess
import sys
import tempfile
import time
import urllib.request

HERE = os.path.dirname(os.path.abspath(__file__))
REPO = os.path.dirname(HERE)

# name -> (project folder, dll, extra args, label)
FRAMEWORKS = {
    "aspnet-controllers": ("AspNetControllers", "AspNetControllers.dll", [], "ASP.NET Core Web API (controllers)"),
    "aspnet-controllers-rust": ("AspNetControllers", "AspNetControllers.dll", ["rust"],
                                "ASP.NET Core Web API (controllers) on the Rust listener"),
    "aspnet-minimal": ("AspNetMinimal", "AspNetMinimal.dll", [], "ASP.NET Core Minimal API"),
    "aspnet-minimal-rust": ("AspNetMinimal", "AspNetMinimal.dll", ["rust"], "ASP.NET Core Minimal API on the Rust listener"),
    "aspnet-minimal-spin20": ("AspNetMinimal", "AspNetMinimal.dll", [], "ASP.NET Core Minimal API, thread-pool spin limit 20"),
    "aspnet-minimal-inline": ("AspNetMinimal", "AspNetMinimal.dll", [], "ASP.NET Core Minimal API, Kestrel inline"),
    "aspnet-minimal-rust-inline": ("AspNetMinimal", "AspNetMinimal.dll", ["rust"],
                                   "ASP.NET Core Minimal API on the Rust listener, inline"),
    "fastendpoints": ("AspNetFastEndpoints", "AspNetFastEndpoints.dll", [], "FastEndpoints"),
    "liteapi": ("LiteApiApp", "LiteApiApp.dll", ["managed"], "LiteAPI (HttpListener host)"),
    "liteapi-rust": ("LiteApiApp", "LiteApiApp.dll", ["rust"], "LiteAPI (Rust listener)"),
    "aspnet-minimal-rust-nodirect": ("AspNetMinimal", "AspNetMinimal.dll", ["rust"],
                                     "ASP.NET Core Minimal API on the Rust listener, no direct writes"),
    "aspnet-minimal-rust-direct": ("AspNetMinimal", "AspNetMinimal.dll", ["rust"],
                                   "ASP.NET Core Minimal API on the Rust listener, direct writes"),
    "aspnet-minimal-rust-spin20": ("AspNetMinimal", "AspNetMinimal.dll", ["rust"],
                                   "ASP.NET Core Minimal API on the Rust listener, spin limit 20"),
    "aspnet-controllers-rust-nodirect": ("AspNetControllers", "AspNetControllers.dll", ["rust"],
                                         "ASP.NET Core Web API (controllers) on the Rust listener, no direct writes"),
    "aspnet-controllers-rust-direct": ("AspNetControllers", "AspNetControllers.dll", ["rust"],
                                       "ASP.NET Core Web API (controllers) on the Rust listener, direct writes"),
    "liteapi-rust-nodirect": ("LiteApiApp", "LiteApiApp.dll", ["rust"], "LiteAPI (Rust listener), no direct writes"),
    "liteapi-rust-direct": ("LiteApiApp", "LiteApiApp.dll", ["rust"], "LiteAPI (Rust listener), direct writes"),
}
# Variants run only when named in --frameworks.
EXPERIMENTS = {"aspnet-minimal-spin20", "aspnet-minimal-inline", "aspnet-minimal-rust-inline",
               "aspnet-minimal-rust-nodirect", "aspnet-minimal-rust-direct", "aspnet-minimal-rust-spin20",
               "aspnet-controllers-rust-nodirect", "aspnet-controllers-rust-direct",
               "liteapi-rust-nodirect", "liteapi-rust-direct"}

USER_BODY = '{"name":"Jane Roe","email":"jane@example.com","age":28}'

# Extra environment per framework. The "inline" variants run handlers on the
# I/O thread (Kestrel: UnsafePreferInlineScheduling + inline socket completions,
# as TechEmpower runs it; Rust listener: no hop to the thread pool).
# The LiteAPI.Native package writes a thread-pool spin limit of 20 into the
# runtimeconfig of apps that use it (not on Windows, where it costs); the
# ASP.NET apps here reference the projects, not the package, so their Rust
# variants get it from the environment, as the package would set it.
# "aspnet-minimal-spin20" is Kestrel with spin limit 20 on every OS.
SPIN20 = {"DOTNET_ThreadPool_UnfairSemaphoreSpinLimit": "20"}
SPIN = {} if sys.platform == "win32" else SPIN20
FRAMEWORK_ENV = {
    "aspnet-minimal-rust": SPIN,
    "aspnet-controllers-rust": SPIN,
    "aspnet-minimal-spin20": SPIN20,
    "aspnet-minimal-inline": {"KESTREL_INLINE": "1", "DOTNET_SYSTEM_NET_SOCKETS_INLINE_COMPLETIONS": "1"},
    "aspnet-minimal-rust-inline": {"LITEAPI_RUST_INLINE": "1", **SPIN},
    # The listener's direct writes forced off (responses written by its I/O threads,
    # as before 2.6) or on, whatever the OS default (on, except on Windows).
    "aspnet-minimal-rust-nodirect": {"LITEAPI_RUST_DIRECT_WRITE": "0", **SPIN},
    "aspnet-controllers-rust-nodirect": {"LITEAPI_RUST_DIRECT_WRITE": "0", **SPIN},
    "liteapi-rust-nodirect": {"LITEAPI_RUST_DIRECT_WRITE": "0"},
    "aspnet-minimal-rust-direct": {"LITEAPI_RUST_DIRECT_WRITE": "1", **SPIN},
    "aspnet-controllers-rust-direct": {"LITEAPI_RUST_DIRECT_WRITE": "1", **SPIN},
    "liteapi-rust-direct": {"LITEAPI_RUST_DIRECT_WRITE": "1"},
    "aspnet-minimal-rust-spin20": SPIN20,
}

# name -> (method, path, body, expected response, description)
ENDPOINTS = {
    "plaintext": ("GET", "/plaintext", None, "Hello, World!", "`GET /plaintext` — 13-byte text"),
    "json": ("GET", "/json", None, {"text": "Hello, World!"}, "`GET /json` — small JSON object"),
    "items": ("GET", "/items", None,
              [{"id": i, "name": f"Item {i}", "value": i * 10} for i in range(1, 101)],
              "`GET /items` — 100-item JSON array (3.9 KB)"),
    "route": ("GET", "/users/42", None,
              {"id": 42, "name": "John Doe", "email": "john@example.com", "age": 30},
              "`GET /users/{id}` — route parameter → int"),
    "query": ("GET", "/search?q=bench&page=2", None,
              {"query": "bench", "page": 2, "pageSize": 20, "total": 1000},
              "`GET /search?q=&page=` — two query parameters"),
    "body": ("POST", "/users", USER_BODY,
             {"id": 1, "name": "Jane Roe", "email": "jane@example.com", "age": 28},
             "`POST /users` — JSON body → object → JSON"),
}


def log(msg):
    print(msg, flush=True)


def find_bombardier():
    for cand in (os.environ.get("BOMBARDIER"), shutil.which("bombardier"),
                 os.path.expanduser("~/go/bin/bombardier")):
        if cand and os.path.isfile(cand) and os.access(cand, os.X_OK):
            return cand
    sys.exit("bombardier not found: go install github.com/codesenberg/bombardier@latest (or set BOMBARDIER)")


def parse_cpus(spec):
    """'0-7,10' -> [0, 1, ..., 7, 10]; '' -> None."""
    if not spec:
        return None
    cpus = []
    for part in spec.split(","):
        lo, _, hi = part.partition("-")
        cpus += range(int(lo), int(hi or lo) + 1)
    return cpus


def popen_pinned(cmd, cpus, **kw):
    """Popen with the process bound to `cpus` from its first instruction (Linux, Windows)."""
    if not cpus:
        return subprocess.Popen(cmd, **kw)
    if os.name == "nt":
        import ctypes
        kw["creationflags"] = kw.get("creationflags", 0) | 0x4  # CREATE_SUSPENDED
        proc = subprocess.Popen(cmd, **kw)
        handle = ctypes.c_void_p(int(proc._handle))
        if not ctypes.windll.kernel32.SetProcessAffinityMask(handle, ctypes.c_size_t(sum(1 << c for c in cpus))):
            proc.kill()
            raise OSError(f"SetProcessAffinityMask failed for CPUs {cpus}")
        ctypes.windll.ntdll.NtResumeProcess(handle)
        return proc
    if not hasattr(os, "sched_setaffinity"):
        sys.exit("--server-cpus / --client-cpus need Linux or Windows")
    return subprocess.Popen(cmd, preexec_fn=lambda: os.sched_setaffinity(0, cpus), **kw)


def cpu_seconds(proc):
    """User + kernel CPU time the process used so far (None where unknown)."""
    try:
        if os.path.exists(f"/proc/{proc.pid}/stat"):
            fields = open(f"/proc/{proc.pid}/stat").read().rsplit(")", 1)[1].split()
            return (int(fields[11]) + int(fields[12])) / os.sysconf("SC_CLK_TCK")
        if os.name == "nt":
            import ctypes
            times = [ctypes.c_ulonglong() for _ in range(4)]
            if ctypes.windll.kernel32.GetProcessTimes(ctypes.c_void_p(int(proc._handle)), *map(ctypes.byref, times)):
                return (times[2].value + times[3].value) / 1e7
    except (OSError, ValueError):
        pass
    return None


def publish_dir(project):
    return os.path.join(HERE, project, "bin", "publish")


def publish(projects):
    for project in sorted(set(projects)):
        log(f"publish {project}")
        out = publish_dir(project)
        shutil.rmtree(out, ignore_errors=True)
        subprocess.run(["dotnet", "publish", os.path.join(HERE, project), "-c", "Release", "-o", out,
                        "--nologo", "-v", "quiet"], check=True)


def port_busy(port):
    with socket.socket() as s:
        s.settimeout(0.2)
        return s.connect_ex(("127.0.0.1", port)) == 0


def request(port, method, path, body=None, timeout=2):
    data = body.encode() if body else None
    req = urllib.request.Request(f"http://127.0.0.1:{port}{path}", data=data, method=method)
    if body:
        req.add_header("Content-Type", "application/json")
    with urllib.request.urlopen(req, timeout=timeout) as resp:
        return resp.status, resp.read().decode()


class Server:
    def __init__(self, name, port, log_dir, cpus=None):
        project, dll, extra, _ = FRAMEWORKS[name]
        self.name, self.port = name, port
        cwd = publish_dir(project)
        if not os.path.isfile(os.path.join(cwd, dll)):
            raise RuntimeError(f"{dll} not published (run without --no-build)")
        if "rust" in extra and not any(f.startswith("libliteapi_rust") or f == "liteapi_rust.dll"
                                              for f in os.listdir(cwd)):
            raise RuntimeError("Rust listener not built: (cd LiteAPI/liteapi_rust && cargo build --release)")
        env = dict(os.environ, PORT=str(port), **FRAMEWORK_ENV.get(name, {}))
        self.log_path = os.path.join(log_dir, f"{name}.log")
        self.log_file = open(self.log_path, "w")
        self.proc = popen_pinned(["dotnet", dll, *extra], cpus, cwd=cwd, env=env, stdout=self.log_file,
                                 stderr=subprocess.STDOUT, start_new_session=True)

    def wait_ready(self, timeout=30):
        deadline = time.time() + timeout
        while time.time() < deadline:
            if self.proc.poll() is not None:
                break
            try:
                if request(self.port, "GET", "/plaintext", timeout=1)[0] == 200:
                    return
            except OSError:
                pass
            time.sleep(0.2)
        raise RuntimeError(f"{self.name} did not start, see {self.log_path}")

    def stop(self):
        if self.proc.poll() is None:
            if os.name == "nt":
                self.proc.terminate()
                try:
                    self.proc.wait(5)
                except subprocess.TimeoutExpired:
                    self.proc.kill()
                    self.proc.wait()
            else:
                os.killpg(self.proc.pid, signal.SIGTERM)
                try:
                    self.proc.wait(5)
                except subprocess.TimeoutExpired:
                    os.killpg(self.proc.pid, signal.SIGKILL)
                    self.proc.wait()
        self.log_file.close()
        for _ in range(50):
            if not port_busy(self.port):
                return
            time.sleep(0.1)


def verify(name, port, endpoints):
    """Every framework must return the same status and body, or the numbers mean nothing."""
    for ep in endpoints:
        method, path, body, expected, _ = ENDPOINTS[ep]
        status, text = request(port, method, path, body)
        got = text if isinstance(expected, str) else json.loads(text)
        if status != 200 or got != expected:
            raise RuntimeError(f"{name} {method} {path}: status {status}, body {text[:200]!r}")


def bombard(bomb, port, ep, connections, duration, quiet=False, cpus=None):
    method, path, body, _, _ = ENDPOINTS[ep]
    cmd = [bomb, "-c", str(connections), "-d", f"{duration}s", "-t", "5s", "-l", "-p", "r", "-o", "json"]
    if body:
        cmd += ["-m", method, "-H", "Content-Type: application/json", "-b", body]
    cmd.append(f"http://127.0.0.1:{port}{path}")
    proc = popen_pinned(cmd, cpus, stdout=subprocess.PIPE, stderr=subprocess.PIPE, text=True)
    out, err = proc.communicate()
    if proc.returncode:
        raise subprocess.CalledProcessError(proc.returncode, cmd, out, err)
    if quiet:
        return None
    line = [l for l in out.splitlines() if l.startswith("{")][-1]
    r = json.loads(line)["result"]
    pct = r["latency"]["percentiles"]
    return {
        "ok_per_sec": r["req2xx"] / r["timeTakenSeconds"],
        "req2xx": r["req2xx"],
        "non2xx": r["req1xx"] + r["req3xx"] + r["req4xx"] + r["req5xx"],
        "errors": r["others"],
        "error_kinds": {e["description"]: e["count"] for e in r.get("errors") or []},
        "p50_ms": pct["50"] / 1000, "p90_ms": pct["90"] / 1000, "p99_ms": pct["99"] / 1000,
    }


def run(args):
    bomb = find_bombardier()
    frameworks = args.frameworks.split(",") if args.frameworks else [n for n in FRAMEWORKS if n not in EXPERIMENTS]
    endpoints = args.endpoints.split(",") if args.endpoints else list(ENDPOINTS)
    for n in frameworks:
        if n not in FRAMEWORKS:
            sys.exit(f"unknown framework {n}; known: {', '.join(FRAMEWORKS)}")
    for e in endpoints:
        if e not in ENDPOINTS:
            sys.exit(f"unknown endpoint {e}; known: {', '.join(ENDPOINTS)}")
    if port_busy(args.port):
        sys.exit(f"port {args.port} is in use (pick another with --port)")
    if not args.no_build:
        publish(FRAMEWORKS[n][0] for n in frameworks)
    server_cpus, client_cpus = parse_cpus(args.server_cpus), parse_cpus(args.client_cpus)

    log_dir = tempfile.mkdtemp(prefix="liteapi-bench-")
    rounds = {n: {e: [] for e in endpoints} for n in frameworks}
    failed = {}
    for r in range(args.rounds):
        order = frameworks[r % len(frameworks):] + frameworks[:r % len(frameworks)]
        for name in order:
            if name in failed:
                continue
            log(f"round {r + 1}/{args.rounds}  {name}")
            server = Server(name, args.port, log_dir, server_cpus)
            try:
                server.wait_ready()
                verify(name, args.port, endpoints)
                for ep in endpoints:
                    bombard(bomb, args.port, ep, min(64, args.connections), args.warmup, quiet=True, cpus=client_cpus)
                for ep in endpoints:
                    before = cpu_seconds(server.proc)
                    res = bombard(bomb, args.port, ep, args.connections, args.duration, cpus=client_cpus)
                    after = cpu_seconds(server.proc)
                    served = res["req2xx"] + res["non2xx"]
                    res["cpu_us_per_req"] = (after - before) / served * 1e6 if None not in (before, after) and served else None
                    rounds[name][ep].append(res)
                    cpu = f"   CPU {res['cpu_us_per_req']:.2f} us/req" if res["cpu_us_per_req"] is not None else ""
                    log(f"  {ep:<10} {res['ok_per_sec']:>12,.0f} 2xx/s   p50 {res['p50_ms']:.2f} ms   "
                        f"p99 {res['p99_ms']:.2f} ms{cpu}" + (f"   non-2xx {res['non2xx']} errors {res['errors']}"
                                                              if res["non2xx"] or res["errors"] else ""))
            except (RuntimeError, OSError, subprocess.CalledProcessError) as ex:
                failed[name] = str(ex)
                log(f"  FAILED: {ex}")
            finally:
                server.stop()
    return frameworks, endpoints, rounds, failed


def median_run(runs):
    """The round with the median 2xx/s (the lower middle one for an even count)."""
    ordered = sorted(runs, key=lambda x: x["ok_per_sec"])
    return ordered[(len(ordered) - 1) // 2]


def cpu_name():
    if os.path.exists("/proc/cpuinfo"):
        m = re.search(r"model name\s*:\s*(.+)", open("/proc/cpuinfo").read())
        if m:
            return m.group(1).strip()
    if sys.platform == "win32":
        try:
            import winreg
            with winreg.OpenKey(winreg.HKEY_LOCAL_MACHINE, r"HARDWARE\DESCRIPTION\System\CentralProcessor\0") as key:
                return winreg.QueryValueEx(key, "ProcessorNameString")[0].strip()
        except OSError:
            pass
    if sys.platform == "darwin":
        try:
            return subprocess.run(["sysctl", "-n", "machdep.cpu.brand_string"], capture_output=True, text=True).stdout.strip() or "?"
        except OSError:
            pass
    return platform.processor() or "?"


def environment():
    def first(cmd, pattern=None):
        try:
            out = subprocess.run(cmd, capture_output=True, text=True).stdout + ""
        except OSError:
            return "?"
        if pattern:
            found = re.findall(pattern, out)
            return found[-1] if found else "?"
        return out.strip().splitlines()[0] if out.strip() else "?"

    cpu = cpu_name()
    os_name = platform.platform()
    if os.path.exists("/etc/os-release"):
        m = re.search(r'PRETTY_NAME="([^"]+)"', open("/etc/os-release").read())
        os_name = f"{m.group(1)}, kernel {platform.release()}" if m else os_name
    fe = re.search(r'Include="FastEndpoints" Version="([^"]+)"',
                   open(os.path.join(HERE, "AspNetFastEndpoints", "AspNetFastEndpoints.csproj")).read())
    lite = re.search(r"<Version>([^<]+)</Version>", open(os.path.join(REPO, "Directory.Build.props")).read())
    commit = first(["git", "-C", REPO, "rev-parse", "--short", "HEAD"])
    dirty = first(["git", "-C", REPO, "status", "--porcelain", "--", "LiteAPI", "LiteAPI.Generators"])
    return {
        "date": datetime.date.today().isoformat(),
        "cpu": f"{cpu} ({os.cpu_count()} logical cores)",
        "os": os_name,
        "dotnet": "ASP.NET Core " + first(["dotnet", "--list-runtimes"], r"Microsoft\.AspNetCore\.App (10\.[\d.]+)"),
        "fastendpoints": fe.group(1) if fe else "?",
        "liteapi": f"{lite.group(1) if lite else '?'} (repo source, {commit}{', modified' if dirty != '?' else ''})",
        "rust_env": " ".join(f"{k}={v}" for k, v in sorted(os.environ.items()) if k.startswith("LITEAPI_RUST_")),
        "bombardier": first([find_bombardier(), "--version"], r"version (v?\d[\w.]*)").replace("?", ""),
    }


def report(args, frameworks, endpoints, rounds, failed, env):
    med = {n: {e: median_run(rounds[n][e]) for e in endpoints if rounds[n][e]} for n in frameworks}
    names = [n for n in frameworks if med[n]]
    # Per endpoint, fastest first; the rating orders by average place, then by total RPS.
    ranked = {e: sorted((n for n in names if e in med[n]), key=lambda n: -med[n][e]["ok_per_sec"])
              for e in endpoints}
    places = {n: [ranked[e].index(n) + 1 for e in endpoints if n in ranked[e]] for n in names}
    total = {n: sum(d["ok_per_sec"] for d in med[n].values()) for n in names}
    order = sorted(names, key=lambda n: (statistics.mean(places[n]), -total[n]))
    best_p99 = {e: min((med[n][e]["p99_ms"] for n in ranked[e]), default=0) for e in endpoints}

    out = [f"# LiteAPI vs ASP.NET Core — {env['date']}", ""]
    out += [f"- **Machine:** {env['cpu']}, {env['os']}",
            f"- **Runtime:** {env['dotnet']} (all apps target net10.0)",
            f"- **LiteAPI:** {env['liteapi']}; **FastEndpoints:** {env['fastendpoints']}",
            f"- **Load:** bombardier {env['bombardier']}".rstrip() + f", {args.connections} connections, "
            f"{args.duration} s per endpoint after a {args.warmup} s warm-up, HTTP/1.1 keep-alive over loopback "
            "(client and server on the same machine"
            + (f"; server on CPUs {args.server_cpus}" if args.server_cpus else "")
            + (f", bombardier on CPUs {args.client_cpus}" if args.client_cpus else "") + ")",
            f"- **Rounds:** {args.rounds}, interleaved; each cell is the median round by RPS",
            *([f"- **Rust listener environment:** `{env['rust_env']}`"] if env.get("rust_env") else []),
            "- **RPS** = 2xx responses per second; **CPU** = the server's CPU time (user + kernel) per request", ""]

    out += ["## Rating (RPS)", ""]
    out.append("| # | Framework | Avg place | " + " | ".join(f"`{e}`" for e in endpoints) + " |")
    out.append("|---:|---|---:|" + "---:|" * len(endpoints))
    for i, n in enumerate(order, 1):
        cells = []
        for e in endpoints:
            if e not in med[n]:
                cells.append("—")
                continue
            s = f"{med[n][e]['ok_per_sec']:,.0f}"
            cells.append(f"**{s}**" if ranked[e][0] == n else s)
        out.append(f"| {i} | {FRAMEWORKS[n][3]} | {statistics.mean(places[n]):.1f} | " + " | ".join(cells) + " |")
    out.append("")

    out += ["## Latency (p50 / p99, ms)", ""]
    out.append("| # | Framework | " + " | ".join(f"`{e}`" for e in endpoints) + " |")
    out.append("|---:|---|" + "---:|" * len(endpoints))
    for i, n in enumerate(order, 1):
        cells = []
        for e in endpoints:
            if e not in med[n]:
                cells.append("—")
                continue
            d = med[n][e]
            p99 = f"{d['p99_ms']:.2f}"
            cells.append(f"{d['p50_ms']:.2f} / " + (f"**{p99}**" if d["p99_ms"] == best_p99[e] else p99))
        out.append(f"| {i} | {FRAMEWORKS[n][3]} | " + " | ".join(cells) + " |")
    out.append("")

    out += ["## Per endpoint", ""]
    for e in endpoints:
        out += [f"### {ENDPOINTS[e][4]}", "",
                "| # | Framework | RPS | p50 (ms) | p90 (ms) | p99 (ms) | CPU (µs/req) |",
                "|---:|---|---:|---:|---:|---:|---:|"]
        for i, n in enumerate(ranked[e], 1):
            d = med[n][e]
            cpu = f"{d['cpu_us_per_req']:.2f}" if d.get("cpu_us_per_req") is not None else "—"
            out.append(f"| {i} | {FRAMEWORKS[n][3]} | {d['ok_per_sec']:,.0f} | {d['p50_ms']:.2f} | "
                       f"{d['p90_ms']:.2f} | {d['p99_ms']:.2f} | {cpu} |")
        out.append("")

    if args.rounds > 1:
        out += ["## Spread across rounds (RPS min – max)", ""]
        out.append("| Framework | " + " | ".join(f"`{e}`" for e in endpoints) + " |")
        out.append("|---|" + "---:|" * len(endpoints))
        for n in order:
            cells = []
            for e in endpoints:
                vals = [x["ok_per_sec"] for x in rounds[n][e]]
                cells.append(f"{min(vals):,.0f} – {max(vals):,.0f}" if vals else "—")
            out.append(f"| {FRAMEWORKS[n][3]} | " + " | ".join(cells) + " |")
        out.append("")

    bad = [(n, e, x) for n in frameworks for e in endpoints for x in rounds[n][e] if x["non2xx"] or x["errors"]]
    if bad or failed:
        out += ["## Problems", ""]
        out += [f"- {FRAMEWORKS[n][3]} `{e}`: {x['non2xx']} non-2xx, {x['errors']} client errors"
                + "".join(f"; {count} × {kind}" for kind, count in x.get("error_kinds", {}).items())
                for n, e, x in bad]
        out += [f"- {FRAMEWORKS[n][3]}: {msg}" for n, msg in failed.items()]
        out.append("")
    return "\n".join(out)


def main():
    p = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    p.add_argument("--frameworks", help=f"comma list (default all but the experiments: "
                   f"{', '.join(sorted(EXPERIMENTS))}): {', '.join(FRAMEWORKS)}")
    p.add_argument("--endpoints", help=f"comma list (default all): {', '.join(ENDPOINTS)}")
    p.add_argument("--connections", type=int, default=256)
    p.add_argument("--duration", type=int, default=10, help="seconds per endpoint")
    p.add_argument("--warmup", type=int, default=3, help="seconds per endpoint before measuring")
    p.add_argument("--rounds", type=int, default=3)
    p.add_argument("--port", type=int, default=5080)
    p.add_argument("--no-build", action="store_true", help="use the existing bin/publish folders")
    p.add_argument("--server-cpus", help="pin the server to these CPUs, e.g. 0-7 (Linux, Windows)")
    p.add_argument("--client-cpus", help="pin bombardier to these CPUs, e.g. 8-15")
    p.add_argument("--out", help="results file stem (default results/<date>-<os>)")
    args = p.parse_args()

    frameworks, endpoints, rounds, failed = run(args)
    env = environment()
    md = report(args, frameworks, endpoints, rounds, failed, env)
    stem = args.out or os.path.join(HERE, "results", f"{env['date']}-{platform.system().lower()}")
    os.makedirs(os.path.dirname(os.path.abspath(stem)), exist_ok=True)
    with open(stem + ".md", "w") as f:
        f.write(md)
    with open(stem + ".json", "w") as f:
        json.dump({"environment": env, "settings": vars(args), "rounds": rounds, "failed": failed}, f, indent=1)
    log("\n" + md)
    log(f"written {stem}.md and {stem}.json")


if __name__ == "__main__":
    main()
