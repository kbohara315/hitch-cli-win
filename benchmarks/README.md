# Hitch performance benchmarks

## Linux and macOS: `run.py`

Compares one or more published executables with only the Python 3 standard library:

```sh
python3 benchmarks/run.py artifacts/old/hitch artifacts/new/hitch
python3 benchmarks/run.py --rounds 5 --idle 10 --no-throughput a/hitch b/hitch
python3 benchmarks/run.py --no-wait-cpu a/hitch   # skip the 10-second `sleep` wait test
```

Each run uses a throwaway `HOME` and `XDG_RUNTIME_DIR` under `/tmp`, so your own sessions are never touched, and stops only the processes it started. Executables are measured round-robin (interleaved) and the table shows medians of: file size, `--version` time (30 runs), session start, idle memory and CPU, keystroke echo latency, `context` time, `send-keys --wait` latency (wall time of `true`, median of 8 samples per round) and reply bytes (a proxy for agent tokens), `send-keys --wait` CPU seconds of the session host and of the waiting client during a `sleep 10` (the host figure is Linux only and shows n/a on macOS; the client is measured with `getrusage` on both), output throughput, and bytes left on disk. Only `send-keys --wait` is used, so older builds that have it can be compared. It works with any layout in which `hitch on --shell /bin/bash` starts a session, including builds that still ship a `hitch-pty` sidecar. Memory is PSS on Linux and RSS on macOS, so compare macOS only with macOS. `DOTNET_*` environment variables are forwarded to the session, to compare runtime knobs. Timings are diagnostic: run on a quiet, plugged-in machine and do not use them as CI thresholds.

## Windows: `run.ps1`

Run the end-to-end benchmark from PowerShell 5.1 in a quiet Windows session. It launches Hitch itself, controls managed shells through the same CLI and named-pipe path used by callers, and stores machine-specific results under `%LOCALAPPDATA%\Hitch\benchmarks` (not in the repository).

```powershell
.\benchmarks\run.ps1
```

The default matrix covers Windows PowerShell 5.1 and Command Prompt at 1, 5, 10, and 20 simultaneous shared sessions. It measures command startup, managed-session startup, interactive command-to-output latency, output throughput, plus idle CPU and memory. Requests are exercised one shell at a time while all sessions remain open, avoiding queued input from skewing response measurements. Workloads use harmless echo/write commands. Sessions started by the runner are stopped and cleaned up in a `finally` block; the runner refuses to start if another live Hitch session already exists.

Run a smaller smoke test or choose a particular published executable:

```powershell
.\benchmarks\run.ps1 -Concurrency 1,10 -Samples 3 -OutputLines 500
.\benchmarks\run.ps1 -HitchPath C:\path\to\hitch.exe
```

`pwsh` can be selected with `-Shells powershell,cmd,pwsh` when PowerShell 7 is installed. Keep the machine plugged into power and close unusually heavy background workloads for comparisons. Run the same matrix before and after each optimization; compare repeated-run medians and p95 latency, throughput, CPU, and memory. Timing results are diagnostic and are not suitable as CI pass/fail thresholds.
