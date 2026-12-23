#!/usr/bin/env python3
"""Compare Hitch executables on Linux/macOS: startup, idle memory/CPU, latency, throughput.

usage: run.py [--rounds N] [--idle SECONDS] [--no-throughput] [--no-wait-cpu] EXE [EXE ...]

Every run uses a private temporary HOME and XDG_RUNTIME_DIR, so user sessions are never
touched. Variants are interleaved (round-robin) and the table shows medians.
Memory is PSS on Linux and RSS (ps) elsewhere, summed over the hitch processes of the session.
Wait rows use `send-keys --wait`: wall time and reply bytes of `true`, and CPU seconds of the
session host (Linux only, n/a elsewhere) and the waiting client while a `sleep 10` runs.
"""
import argparse, fcntl, json, os, pty, resource, select, shutil, signal, statistics as S
import struct, subprocess, sys, tempfile, termios, time

LINUX = sys.platform.startswith("linux")


def ms(t0):
    return (time.perf_counter() - t0) * 1000


def med(values):
    """Median of the non-None values, rounded to 2 decimals; "n/a" when every run skipped the metric."""
    values = [v for v in values if v is not None]
    return round(S.median(values), 2) if values else "n/a"


class Run:
    def __init__(self, exe):
        self.exe = os.path.abspath(exe)
        self.home = tempfile.mkdtemp(prefix="hb-", dir="/tmp")
        rt = self.home + "/rt"
        os.mkdir(rt, 0o700)
        self.env = {"PATH": "/usr/bin:/bin", "HOME": self.home, "XDG_RUNTIME_DIR": rt,
                    "XDG_STATE_HOME": self.home + "/state", "TERM": "xterm-256color",
                    "SHELL": "/bin/bash", "LANG": "C.UTF-8"}
        # DOTNET_* variables are passed through so runtime knobs (e.g. DOTNET_GCgen0size) can be compared.
        self.env.update({k: v for k, v in os.environ.items() if k.startswith("DOTNET_")})
        with open(self.home + "/.bashrc", "w") as f:
            f.write("PS1='RDY$ '\n")

    def cli(self, *a):
        t = time.perf_counter()
        r = subprocess.run([self.exe, *a], env=self.env, capture_output=True, timeout=60)
        return ms(t), r

    def start(self):
        t0 = time.perf_counter()
        self.pid, self.fd = pty.fork()
        if self.pid == 0:
            os.chdir(self.home)
            os.execve(self.exe, [self.exe, "on", "--shell", "/bin/bash"], self.env)
        fcntl.ioctl(self.fd, termios.TIOCSWINSZ, struct.pack("HHHH", 40, 120, 0, 0))
        self.read(b"RDY$ ")
        return ms(t0)

    def read(self, until, timeout=60):
        buf, end = b"", time.time() + timeout
        while time.time() < end:
            if select.select([self.fd], [], [], .05)[0]:
                try:
                    buf = (buf + os.read(self.fd, 65536))[-20000:]
                except OSError:
                    break
                if until in buf:
                    return buf
        raise SystemExit(f"{self.exe}: timeout waiting for {until!r}; tail={buf[-300:]!r}")

    def procs(self):
        """{pid: (name, cpu_ticks, rss_kb)} for hitch processes below the session root."""
        out = subprocess.run(["ps", "-axo", "pid=,ppid=,comm="], capture_output=True, text=True).stdout
        rows = {}
        for line in out.splitlines():
            p = line.split(None, 2)
            if len(p) == 3:
                rows[int(p[0])] = (int(p[1]), os.path.basename(p[2]))
        keep, grew = {self.pid}, True
        while grew:
            new = {p for p, (pp, _) in rows.items() if pp in keep} - keep
            grew, keep = bool(new), keep | new
        return [p for p in keep if p in rows and rows[p][1].startswith("hitch")]

    def mem(self, key="Pss"):
        total = 0
        for p in self.procs():
            try:
                if LINUX:
                    f = "smaps_rollup" if key == "Pss" else "status"
                    total += sum(int(l.split()[1]) for l in open(f"/proc/{p}/{f}") if l.startswith(key + ":"))
                else:
                    total += int(subprocess.run(["ps", "-o", "rss=", "-p", str(p)],
                                                capture_output=True, text=True).stdout or 0)
            except OSError:
                pass
        return total / 1024

    def cpu(self):
        total, tick = 0, os.sysconf("SC_CLK_TCK")
        for p in self.procs():
            try:
                if LINUX:
                    s = open(f"/proc/{p}/stat").read()
                    f = s[s.rindex(")") + 2:].split()
                    total += (int(f[11]) + int(f[12])) / tick
                else:
                    t = subprocess.run(["ps", "-o", "cputime=", "-p", str(p)],
                                       capture_output=True, text=True).stdout.strip()
                    m, s = t.split(":")
                    total += int(m) * 60 + float(s)
            except (OSError, ValueError):
                pass
        return total

    def drain(self):
        while select.select([self.fd], [], [], .05)[0]:
            try:
                os.read(self.fd, 65536)
            except OSError:
                break

    def session_id(self):
        _, r = self.cli("status")
        if r.returncode:
            raise SystemExit(f"{self.exe}: status failed: {r.stderr.decode()[-300:]}")
        return next(l.split()[1] for l in r.stdout.decode().splitlines() if l.startswith("session:"))

    def wait_cli(self, sid, text):
        """Run `send-keys --wait` in the session; return (wall ms, reply bytes, client CPU s)."""
        before = resource.getrusage(resource.RUSAGE_CHILDREN)
        t = time.perf_counter()
        r = subprocess.run([self.exe, "send-keys", "-t", sid, "--wait", "30", text, "Enter"],
                           env=self.env, capture_output=True, timeout=60)
        wall = ms(t)
        after = resource.getrusage(resource.RUSAGE_CHILDREN)  # only this client is reaped in the window
        if r.returncode:
            raise SystemExit(f"{self.exe}: send-keys --wait failed: {r.stderr.decode()[-300:]}")
        self.drain()
        cpu = (after.ru_utime + after.ru_stime) - (before.ru_utime + before.ru_stime)
        return wall, len(r.stdout), cpu

    def measure(self, idle, throughput, wait_cpu):
        R = {"start_ms": round(self.start())}
        time.sleep(3)
        R["idle_mem_mb"] = round(self.mem(), 1)
        a = self.cpu()
        time.sleep(idle)
        R["idle_cpu_pct"] = round(100 * (self.cpu() - a) / idle, 2)
        lat = []
        for i in range(40):
            c = bytes([97 + i % 26])
            t = time.perf_counter()
            os.write(self.fd, c)
            b = b""
            while c not in b:
                b += os.read(self.fd, 4096)
            lat.append(ms(t))
            time.sleep(.03)
        os.write(self.fd, b"\x15")
        time.sleep(1.2)
        R["echo_ms_p50"] = round(S.median(lat), 2)
        R["context_ms"] = round(S.median(self.cli("context", "1")[0] for _ in range(5)), 1)
        self.drain()
        sid = self.session_id()
        waits = [self.wait_cli(sid, "true") for _ in range(8)]
        R["wait_ms_p50"] = round(S.median(w[0] for w in waits), 1)
        R["wait_reply_bytes"] = int(S.median(w[1] for w in waits))
        if wait_cpu:
            before = self.cpu() if LINUX else 0
            R["wait_client_cpu_s"] = round(self.wait_cli(sid, "sleep 10")[2], 2)
            R["wait_host_cpu_s"] = round(self.cpu() - before, 2) if LINUX else None
        if throughput:
            big = self.home + "/big"
            line = b"\x1b[32minfo\x1b[0m 2026-12-22 request served path=/api/v1/items/%06d status=200 dur=12ms\n"
            with open(big, "wb") as f:
                for i in range(int(8e6 / len(line % 1))):
                    f.write(line % i)
            size = os.path.getsize(big)
            t = time.perf_counter()
            os.write(self.fd, b'cat big; echo DO""NE\r')
            self.read(b"DONE", 300)
            R["throughput_MBps"] = round(size / 1e6 / (time.perf_counter() - t), 1)
            time.sleep(2)
            R["after_output_mem_mb"] = round(self.mem(), 1)
        logs = sum(os.path.getsize(os.path.join(d, f)) for d, _, fs in os.walk(self.home)
                   for f in fs if f.endswith((".log", ".json")))
        R["disk_kb"] = round(logs / 1e3)
        return R

    def close(self):
        try:
            self.cli("kill", "1")
            time.sleep(1)
        except Exception:
            pass
        for p in self.procs():
            try:
                os.kill(p, signal.SIGKILL)
            except OSError:
                pass
        try:
            os.kill(self.pid, signal.SIGKILL)
            os.waitpid(self.pid, 0)
        except (OSError, AttributeError):
            pass
        shutil.rmtree(self.home, ignore_errors=True)


def main():
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("exes", nargs="+")
    ap.add_argument("--rounds", type=int, default=3)
    ap.add_argument("--idle", type=int, default=10, help="seconds of idle CPU sampling")
    ap.add_argument("--version-runs", type=int, default=30)
    ap.add_argument("--no-throughput", action="store_true")
    ap.add_argument("--no-wait-cpu", action="store_true", help="skip the 10-second wait CPU test")
    a = ap.parse_args()
    names = [os.path.relpath(e) if len(os.path.relpath(e)) < len(e) else e for e in a.exes]

    ver = {e: [] for e in a.exes}
    for _ in range(a.version_runs + 1):  # first lap is a warm-up
        for e in a.exes:
            t = time.perf_counter()
            subprocess.run([os.path.abspath(e), "--version"], capture_output=True, check=True,
                           env={"PATH": "/usr/bin:/bin"})
            ver[e].append(ms(t))
    res = {e: [] for e in a.exes}
    for r in range(a.rounds):
        for e in a.exes:
            run = Run(e)
            try:
                res[e].append(run.measure(a.idle, not a.no_throughput, not a.no_wait_cpu))
            finally:
                run.close()
            print(f"round {r + 1}/{a.rounds} {e}: {json.dumps(res[e][-1])}", file=sys.stderr)

    rows = {"size_kb": lambda e: os.path.getsize(e) // 1024,
            "version_ms": lambda e: round(S.median(ver[e][1:]), 1)}
    for k in res[a.exes[0]][0]:
        rows[k] = lambda e, k=k: med(x[k] for x in res[e])
    w = max(len(n) for n in names) + 2
    print(f"{'metric':<22}" + "".join(f"{n:>{w}}" for n in names))
    for k, f in rows.items():
        print(f"{k:<22}" + "".join(f"{f(e):>{w}}" for e in a.exes))


if __name__ == "__main__":
    main()
