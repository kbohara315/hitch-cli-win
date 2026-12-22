using Hitch.Protocol;
using Hitch.Terminals;

namespace Hitch.Sessions;

/// <summary>Runs one shared session: shell in a pty mirrored to the user's terminal, answering agents over the control channel.</summary>
internal sealed class SessionHost(SessionStore store, Func<ShellLaunch, IManagedTerminal>? startTerminal = null, string? hostExecutable = null)
{
    private readonly Func<ShellLaunch, IManagedTerminal> _start = startTerminal ?? ManagedTerminal.Start;
    private volatile bool _stopRequested;
    private volatile byte _lastOutputByte = (byte)'\n';

    /// <summary>Blocks until the session ends. Returns the shell's exit code, or 0 when it was stopped on request.</summary>
    public int Run(string? requestedShell)
    {
        var id = store.AllocateId();
        var directory = store.SessionDirectory(id);
        IManagedTerminal? terminal = null;
        using var cancellation = new CancellationTokenSource();
        try
        {
            var address = ControlChannel.AddressFor(id, directory);
            var launch = ShellLauncher.Prepare(requestedShell, id, address, directory,
                hostExecutable ?? ResolveHostExecutable(), Environment.CurrentDirectory);
            Console.WriteLine($"Hitch session {id} · {Path.GetFileName(launch.Executable)}");
            Console.WriteLine("Agent commands can now inspect and control this session. Press Ctrl+\\ or run `hitch off` to stop it.");
            terminal = _start(launch);
            var shell = terminal;
            // SessionStore compares this with the process start time to tell a live host from a reused PID.
            using var self = System.Diagnostics.Process.GetCurrentProcess();
            var startedAt = new DateTimeOffset(self.StartTime.ToUniversalTime());
            var transcript = new Transcript();
            var activity = new ActivityMonitor(launch.WorkingDirectory, shell.GetForeground, transcript);
            string? finalDirectory = null;
            void Stop()
            {
                _stopRequested = true;
                try { finalDirectory ??= activity.Snapshot().WorkingDirectory; } catch (Exception) { /* the marker cwd below still applies */ }
                try { shell.Stop(); } catch (ObjectDisposedException) { } // late keyboard end-of-input
            }

            // The shell's first prompt must not show before agents can reach the session, so listen before attaching.
            var control = new SessionControl(id, activity, transcript, bytes => shell.WriteInput(bytes), Stop);
            var record = new SessionRecord(id, Environment.ProcessId, launch.Executable, launch.WorkingDirectory, address, startedAt);
            var listening = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Exception? controlFailure = null;
            var serving = ControlChannel.ServeAsync(address, control.Handle, () => { store.Save(record); listening.TrySetResult(); }, cancellation.Token);
            serving.ContinueWith(task =>
            {
                controlFailure = task.Exception!.GetBaseException();
                if (!listening.TrySetResult()) Stop();
            }, TaskContinuationOptions.OnlyOnFaulted);
            if (!listening.Task.Wait(TimeSpan.FromSeconds(5)) && controlFailure is null)
                controlFailure = new TimeoutException("the control channel did not start");
            if (controlFailure is not null)
                throw new IOException($"Could not serve the session: {controlFailure.Message}", controlFailure);

            shell.Attach();
            var output = new Thread(() => PumpOutput(shell, activity, transcript, Stop)) { IsBackground = true, Name = "hitch-output" };
            output.Start();
            new Thread(() => PumpKeyboard(shell, control, activity, Stop)) { IsBackground = true, Name = "hitch-keyboard" }.Start();

            var exitCode = shell.Exited.GetAwaiter().GetResult();
            output.Join(TimeSpan.FromSeconds(2));
            cancellation.Cancel();
            if (controlFailure is not null)
                throw new IOException($"Could not serve the session: {controlFailure.Message}", controlFailure);

            // A killed shell leaves its prompt unfinished; start the caller's next output on a fresh line.
            if (_lastOutputByte != '\n')
                shell.WriteDisplay("\r\n"u8);
            if (finalDirectory is null)
                try { finalDirectory = activity.Snapshot().WorkingDirectory; } catch (Exception) { }
            if (Environment.GetEnvironmentVariable("HITCH_CWD_SYNC_FILE") is { Length: > 0 } syncPath
                && finalDirectory is not null && Directory.Exists(finalDirectory))
                File.WriteAllText(syncPath, finalDirectory);
            return _stopRequested ? 0 : exitCode;
        }
        finally
        {
            cancellation.Cancel();
            terminal?.Dispose();
            store.Delete(id);
        }
    }

    private void PumpOutput(IManagedTerminal shell, ActivityMonitor activity, Transcript transcript, Action stop)
    {
        var buffer = new byte[64 * 1024];
        try
        {
            int read;
            while ((read = shell.ReadOutput(buffer)) > 0)
            {
                var bytes = buffer.AsSpan(0, read);
                shell.WriteDisplay(bytes);
                transcript.Append(bytes); // first: whoever sees the prompt must also find the output before it
                activity.OutputReceived(bytes);
                _lastOutputByte = bytes[^1];
            }
        }
        catch (Exception exception) when (exception is IOException or ObjectDisposedException) { stop(); }
    }

    // Ctrl+\ or the end of input stops the session; everything else goes to the shell.
    private static void PumpKeyboard(IManagedTerminal shell, SessionControl control, ActivityMonitor activity, Action stop)
    {
        var buffer = new byte[4096];
        try
        {
            int read;
            while ((read = shell.ReadKeyboard(buffer)) > 0)
            {
                var bytes = buffer.AsSpan(0, read);
                if (bytes.Contains((byte)0x1c)) break;
                var count = read;
                control.ForwardKeyboard(bytes, () => shell.ShouldSkipInputTracking(activity.HookedCommandPending),
                    () => shell.WriteInput(buffer.AsSpan(0, count)));
            }
            stop();
        }
        catch (Exception exception) when (exception is IOException or ObjectDisposedException) { stop(); }
    }

    private static string ResolveHostExecutable()
    {
        if (Environment.ProcessPath is { } path
            && Path.GetFileNameWithoutExtension(path).Equals("hitch", StringComparison.OrdinalIgnoreCase))
            return path;
        var appHost = Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsWindows() ? "hitch.exe" : "hitch");
        return File.Exists(appHost) ? appHost
            : throw new InvalidOperationException("Could not locate the Hitch executable to expose session commands to the managed shell.");
    }
}
