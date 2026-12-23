using Hitch.Protocol;
using Hitch.Setup;
using Hitch.Sessions;

namespace Hitch;

internal static class Program
{
    private static SessionStore? s_store;
    private static SessionStore Store => s_store ??= new();

    public static async Task<int> Main(string[] args)
    {
        try
        {
            return await RunAsync(args);
        }
        catch (Exception exception) when (exception is IOException or InvalidOperationException or System.ComponentModel.Win32Exception or
                                           UnauthorizedAccessException or FileNotFoundException or
                                           PlatformNotSupportedException or TimeoutException)
        {
            Console.Error.WriteLine($"hitch: {exception.Message}");
            return 1;
        }
    }

    private static async Task<int> RunAsync(string[] args)
    {
        var invocation = Parse(args);
        if (invocation.Kind == CommandKind.Help)
        {
            PrintHelp();
            return 0;
        }
        if (invocation.Kind == CommandKind.Version)
        {
            Console.WriteLine($"hitch {typeof(Program).Assembly.GetName().Version?.ToString(3) ?? "0.1.0"}");
            return 0;
        }
        if (invocation.Kind == CommandKind.Skill)
        {
            Console.Write(GetAgentInstructions());
            return 0;
        }

        return invocation.Kind switch
        {
            CommandKind.Start => await StartAsync(invocation.ShellPath),
            CommandKind.Stop => await StopCurrentAsync(),
            CommandKind.Status => await StatusAsync(invocation.Arguments),
            CommandKind.Context => await ContextAsync(invocation.Arguments),
            CommandKind.Capture => await CaptureAsync(invocation.Arguments),
            CommandKind.SendKeys => await SendKeysAsync(invocation.Arguments),
            CommandKind.Run => await RunCommandAsync(invocation.Arguments),
            CommandKind.Kill => await KillAsync(invocation.Arguments),
            CommandKind.Setup => await SetupAsync(invocation.Arguments),
            _ => Unknown((invocation.Command ?? "").ToLowerInvariant())
        };
    }

    internal enum CommandKind { Start, Help, Version, Skill, Stop, Status, Context, Capture, SendKeys, Run, Kill, Setup, Unknown }

    internal sealed record Invocation(CommandKind Kind, string? Command, string[] Arguments, string? ShellPath);

    internal static Invocation Parse(string[] args)
    {
        if (args.Length == 0)
            return new Invocation(CommandKind.Start, null, [], null);

        var command = args[0];
        if (args.Length == 1)
        {
            if (command is "-h" or "--help" or "help")
                return new Invocation(CommandKind.Help, command, [], null);
            if (command == "--version") return new Invocation(CommandKind.Version, command, [], null);
            if (command == "--skill") return new Invocation(CommandKind.Skill, command, [], null);
        }

        var kind = command.ToLowerInvariant() switch
        {
            "on" or "start" => CommandKind.Start,
            "off" or "stop" => CommandKind.Stop,
            "status" => CommandKind.Status,
            "context" => CommandKind.Context,
            "capture" => CommandKind.Capture,
            "send-keys" => CommandKind.SendKeys,
            "run" => CommandKind.Run,
            "kill" => CommandKind.Kill,
            "setup" => CommandKind.Setup,
            _ => CommandKind.Unknown
        };
        var arguments = args.Skip(1).ToArray();
        var shellPath = kind == CommandKind.Start ? OptionValue(arguments, "--shell") : null;
        return new Invocation(kind, command, arguments, shellPath);
    }

    private static Task<int> StartAsync(string? shellPath)
    {
        if (Environment.GetEnvironmentVariable("HITCH_SESSION") is { Length: > 0 } currentSession)
        {
            Console.WriteLine($"This managed shell is already shared as session {currentSession}.");
            return Task.FromResult(0);
        }
        return Task.FromResult(new SessionHost(Store).Run(shellPath));
    }

    private static async Task<int> StopCurrentAsync()
    {
        var pipe = Environment.GetEnvironmentVariable("HITCH_PIPE");
        if (string.IsNullOrWhiteSpace(pipe))
        {
            Console.WriteLine("This process is not inside a Hitch managed shell.");
            return 1;
        }
        var response = await ControlChannel.SendAsync(pipe, new PipeRequest("stop"));
        if (!response.Ok)
        {
            Console.Error.WriteLine(response.Message ?? "Session stop failed.");
            return 1;
        }
        if (!string.IsNullOrWhiteSpace(response.Message))
            Console.WriteLine(response.Message);
        await Console.Out.FlushAsync();

        // Keep the child command from returning to PowerShell/CMD and painting another prompt
        // between the stop acknowledgement and the host shutting down the managed shell.
        if (int.TryParse(Environment.GetEnvironmentVariable("HITCH_HOST_PID"), out var hostId)
            && hostId != Environment.ProcessId)
        {
            try
            {
                using var host = System.Diagnostics.Process.GetProcessById(hostId);
                await host.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(3));
            }
            catch (Exception exception) when (exception is ArgumentException or InvalidOperationException
                                             or System.ComponentModel.Win32Exception or TimeoutException)
            {
                // The managed shell host normally terminates this process tree first.
            }
        }
        return 0;
    }

    private static async Task<int> StatusAsync(string[] args)
    {
        var id = args.FirstOrDefault(argument => !argument.StartsWith('-'));
        if (id is null && Environment.GetEnvironmentVariable("HITCH_PIPE") is { Length: > 0 } currentPipe)
        {
            return PrintResponse(await ControlChannel.SendAsync(currentPipe, new PipeRequest("status")), status: true);
        }
        var record = await ResolveSessionAsync(id, "hitch status ID");
        if (record is null)
            return 1;
        return PrintResponse(await ControlChannel.SendAsync(record.PipeName, new PipeRequest("status")), status: true);
    }

    private static async Task<int> ContextAsync(string[] args)
    {
        var (id, tailValue) = ParseIdAndTail(args);
        if (id is null)
        {
            var sessions = Store.ListLive();
            if (sessions.Count == 0)
            {
                Console.WriteLine("No shared sessions are running.");
                return 0;
            }
            var tail = new PipeRequest("context", Tail: ClampTail(tailValue, 20));
            var replies = await Task.WhenAll(sessions.Select(async session =>
            {
                try { return (await ControlChannel.SendAsync(session.PipeName, tail)).Output; }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or TimeoutException)
                {
                    Console.Error.WriteLine($"hitch: skipping session {session.Id}: {exception.Message}");
                    return null;
                }
            }));
            foreach (var output in replies.Where(output => output is not null))
            {
                Console.WriteLine(output);
                Console.WriteLine();
            }
            return 0;
        }
        var record = await ResolveSessionAsync(id, "hitch context ID");
        if (record is null)
            return 1;
        return PrintResponse(await ControlChannel.SendAsync(record.PipeName, new PipeRequest("context", Tail: ClampTail(tailValue, 80))));
    }

    private static async Task<int> CaptureAsync(string[] args)
    {
        var (target, tailValue) = ParseIdAndTail(args);
        var record = await ResolveSessionAsync(target, "hitch capture -t ID");
        if (record is null)
            return 1;
        var response = await ControlChannel.SendAsync(record.PipeName, new PipeRequest("capture", Tail: ClampTail(tailValue, 80)));
        if (response.Output is not null)
            Console.WriteLine(response.Output);
        if (!response.Ok)
            Console.Error.WriteLine(response.Message ?? "Capture failed.");
        return response.Ok ? 0 : 1;
    }

    private static async Task<int> SendKeysAsync(string[] args)
    {
        var parsed = ParseSendKeys(args);
        if (parsed.Error is not null)
        {
            Console.Error.WriteLine(parsed.Error);
            return 2;
        }
        if (parsed.Wait is not null && !parsed.Force && HasMultipleSubmissions(parsed.Keys))
        {
            Console.Error.WriteLine("hitch: send-keys --wait accepts one submission; send one line at a time or join commands with ';' or '&&'.");
            return 2;
        }
        var record = await ResolveSessionAsync(parsed.Target, "hitch send-keys -t ID -- <text-or-keys...>");
        if (record is null)
            return 1;
        if (parsed.Wait is { } seconds)
            return await SendAndWaitAsync(record, parsed, seconds);
        var response = await ControlChannel.SendAsync(record.PipeName, new PipeRequest("send-keys", parsed.Keys, parsed.Force));
        if (response.Message is not null)
            Console.WriteLine(response.Message);
        if (response.Ok)
        {
            var tail = await ControlChannel.SendAsync(record.PipeName, new PipeRequest("capture", Tail: parsed.Tail));
            if (!string.IsNullOrWhiteSpace(tail.Output))
                Console.WriteLine(tail.Output);
        }
        return response.Ok ? 0 : 1;
    }

    private static async Task<int> SendAndWaitAsync(SessionRecord record, SendKeysArgs args, int seconds)
    {
        var wait = new CommandWait(request => ControlChannel.SendAsync(record.PipeName, request));
        var (outcome, response) = await wait.RunAsync(args.Keys, args.Force, args.Tail, TimeSpan.FromSeconds(seconds));
        if (!response.Ok)
        {
            Console.Error.WriteLine(response.Message ?? "Input failed.");
            return 1;
        }
        PrintWaitResult(record, outcome, response, seconds, args.Tail);
        return outcome == WaitOutcome.NotInterrupted ? 1 : 0;
    }

    internal static bool HasMultipleSubmissions(string[] keys)
    {
        var bytes = KeyEncoder.Encode(keys);
        var count = bytes.Count(value => value is (byte)'\r' or (byte)'\n' or 15);
        return count > 1 || bytes.Select((value, index) => (value, index))
            .Any(item => (item.value is (byte)'\r' or (byte)'\n' or 15) && item.index != bytes.Length - 1);
    }

    internal sealed record RunArgs(string? Target, int Wait, int Tail, string? Command, string? Error);

    internal static RunArgs ParseRun(string[] args)
    {
        const string usage = "Usage: hitch run [-t ID] [--wait SECONDS] [--tail N] [--] <command...>";
        string? target = null;
        var wait = 60;
        var tail = 100;
        var index = 0;
        for (; index < args.Length; index++)
        {
            var arg = args[index];
            if (arg == "--") { index++; break; }
            if (arg is "-t" or "--target" or "--wait" or "--tail")
            {
                if (index + 1 >= args.Length)
                    return new RunArgs(null, wait, tail, null, $"hitch: option '{arg}' needs a value. {usage}");
                var value = args[++index];
                if (arg is "-t" or "--target") target = value;
                else if (arg == "--wait")
                {
                    if (!int.TryParse(value, out wait) || wait < 1)
                        return new RunArgs(null, 60, tail, null, "hitch: --wait needs a number of seconds.");
                    wait = Math.Min(wait, 3600);
                }
                else
                {
                    if (!int.TryParse(value, out tail))
                        return new RunArgs(null, wait, 100, null, "hitch: --tail needs a number.");
                    tail = Math.Clamp(tail, 1, 1000);
                }
            }
            else if (arg.StartsWith("-", StringComparison.Ordinal))
                return new RunArgs(null, wait, tail, null, $"hitch: unknown option '{arg}'. Options go before the command. {usage}");
            else break;
        }
        var command = string.Join(' ', args[index..]);
        if (command.Any(character => char.IsControl(character) && character != '\t'))
            return new RunArgs(target, wait, tail, command,
                "hitch: run rejects control characters except Tab; join commands with ';' or '&&', or use a script file.");
        return new RunArgs(target, wait, tail, command, string.IsNullOrWhiteSpace(command)
            ? $"hitch: command is required. {usage}" : null);
    }

    private static async Task<int> RunCommandAsync(string[] args)
    {
        var parsed = ParseRun(args);
        if (parsed.Error is not null)
        {
            Console.Error.WriteLine(parsed.Error);
            return 2;
        }
        var record = await ResolveSessionAsync(parsed.Target, "hitch run -t ID --wait 60 -- <command...>");
        if (record is null) return 1;
        // A single raw string keeps command words such as "Enter" literal; CR submits it without key-name decoding.
        var wait = new CommandWait(request => ControlChannel.SendAsync(record.PipeName, request));
        var (outcome, response) = await wait.RunAsync([parsed.Command + "\r"], force: false, parsed.Tail,
            TimeSpan.FromSeconds(parsed.Wait));
        if (!response.Ok)
        {
            Console.Error.WriteLine(response.Message ?? "Input failed.");
            return 1;
        }
        PrintWaitResult(record, outcome, response, parsed.Wait, parsed.Tail);
        return 0;
    }

    private static int PrintWaitResult(SessionRecord record, WaitOutcome outcome, PipeResponse response, int seconds, int tail)
    {
        if (!string.IsNullOrWhiteSpace(response.Output))
            Console.WriteLine(response.Output);
        var summary = outcome switch
        {
            WaitOutcome.Finished => "finished",
            WaitOutcome.LooksFinished => "looks finished (this shell does not report its prompt)",
            WaitOutcome.MaybeWaitingForInput => "still running, may be waiting for input",
            WaitOutcome.NotInterrupted => $"still running {seconds}s after C-c; the rest was not sent",
            WaitOutcome.TypedNotSubmitted => "typed, not submitted",
            _ => $"still running after {seconds}s"
        };
        if (response.ExitCode is { } exitCode && outcome is WaitOutcome.Finished or WaitOutcome.LooksFinished)
            summary += $", exit {exitCode}";
        if (!string.IsNullOrWhiteSpace(response.Output) && ContextTailHint(tail) is { } largerTail
            && response.Output.AsSpan().Count('\n') + 1 >= tail)
            summary += $"; output limited to last {tail} lines, read with `hitch context {record.Id} --tail {largerTail}`";
        var directory = string.IsNullOrWhiteSpace(response.WorkingDirectory) ? record.WorkingDirectory : response.WorkingDirectory;
        Console.WriteLine($"[hitch] {summary} · session {record.Id} · {directory}");
        return outcome == WaitOutcome.NotInterrupted ? 1 : 0;
    }

    internal static int? ContextTailHint(int tail) => tail >= 1000 ? null : (int)Math.Min((long)tail * 4, 1000);

    internal sealed record SendKeysArgs(string? Target, bool Force, int Tail, string[] Keys, string? Error, int? Wait = null);

    // Options are only recognised before the keys; everything after the first non-option (or `--`) is typed verbatim.
    internal static SendKeysArgs ParseSendKeys(string[] args)
    {
        const string usage = "Usage: hitch send-keys -t <session-id> [--wait SECONDS] [--force] [--tail N] [--] <text-or-keys...>";
        string? target = null;
        var force = false;
        int? tail = null, wait = null;
        var index = 0;
        for (; index < args.Length; index++)
        {
            var arg = args[index];
            if (arg == "--") { index++; break; }
            if (arg is "-t" or "--target" or "--tail" or "--wait")
            {
                if (index + 1 >= args.Length)
                    return new SendKeysArgs(null, false, 0, [], $"hitch: option '{arg}' needs a value. {usage}");
                var value = args[++index];
                if (arg == "--tail")
                {
                    if (!int.TryParse(value, out var count))
                        return new SendKeysArgs(null, false, 0, [], $"hitch: --tail needs a number, got '{value}'.");
                    tail = Math.Clamp(count, 1, 1000);
                }
                else if (arg == "--wait")
                {
                    if (!int.TryParse(value, out var seconds) || seconds < 1)
                        return new SendKeysArgs(null, false, 0, [], $"hitch: --wait needs a number of seconds, got '{value}'.");
                    wait = Math.Min(seconds, 3600);
                }
                else target = value;
            }
            else if (arg.Equals("--force", StringComparison.OrdinalIgnoreCase)) force = true;
            else if (arg.StartsWith("--", StringComparison.Ordinal))
                return new SendKeysArgs(null, false, 0, [], $"hitch: unknown option '{arg}'. Options go before the keys. {usage}");
            else break;
        }
        return target is null
            ? new SendKeysArgs(null, force, 0, [], usage)
            : new SendKeysArgs(target, force, tail ?? (wait is null ? 20 : 100), args[index..], null, wait);
    }

    // For context/capture: --tail and -t/--target consume their values so a value is never taken as the session ID.
    internal static (string? Id, string? Tail) ParseIdAndTail(string[] args)
    {
        string? id = null, tail = null, target = null;
        for (var index = 0; index < args.Length; index++)
        {
            var arg = args[index];
            if (arg.Equals("--tail", StringComparison.OrdinalIgnoreCase) && index + 1 < args.Length) tail = args[++index];
            else if ((arg.Equals("-t", StringComparison.OrdinalIgnoreCase) || arg.Equals("--target", StringComparison.OrdinalIgnoreCase))
                     && index + 1 < args.Length) target = args[++index];
            else if (!arg.StartsWith('-')) id ??= arg;
        }
        return (target ?? id, tail);
    }

    internal static int ClampTail(string? text, int fallback) =>
        int.TryParse(text, out var count) ? Math.Clamp(count, 1, 1000) : fallback;

    private static async Task<int> KillAsync(string[] args)
    {
        var id = args.FirstOrDefault(argument => !argument.StartsWith('-'));
        var record = await ResolveSessionAsync(id, "hitch kill ID");
        if (record is null)
            return 1;
        return PrintResponse(await ControlChannel.SendAsync(record.PipeName, new PipeRequest("stop")));
    }

    private static async Task<int> SetupAsync(string[] args)
    {
        if (args.FirstOrDefault()?.Equals("skill", StringComparison.OrdinalIgnoreCase) == true)
        {
            foreach (var path in new ShellIntegrationInstaller().InstallSkill(GetAgentInstructions()))
                Console.WriteLine($"Installed {path}");
            Console.WriteLine("Restart Claude Code, Codex or OpenCode to load the skill.");
            return 0;
        }
        var nonInteractive = args.Any(argument => argument.Equals("--yes", StringComparison.OrdinalIgnoreCase)
            || argument.Equals("-y", StringComparison.OrdinalIgnoreCase));
        var installer = new ShellIntegrationInstaller();
        if (nonInteractive)
            await installer.InstallNonInteractiveAsync();
        else
            await installer.InstallAsync();
        return 0;
    }

    private static async Task<SessionRecord?> ResolveSessionAsync(string? id, string nextCommand)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            var sessions = Store.ListLive();
            if (sessions.Count == 1)
                return sessions[0];
            if (sessions.Count > 1)
            {
                Console.Error.WriteLine("More than one shared session is live; specify its session ID:");
                foreach (var session in sessions)
                {
                    try
                    {
                        var status = await ControlChannel.SendAsync(session.PipeName, new PipeRequest("status"));
                        var state = status.Ok ? (status.CommandRunning ? "running" : "idle") : "unreachable";
                        Console.Error.WriteLine($"session {session.Id} · {status.WorkingDirectory ?? session.WorkingDirectory} · {state}");
                    }
                    catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or TimeoutException
                                                     or System.ComponentModel.Win32Exception or InvalidOperationException)
                    {
                        Console.Error.WriteLine($"session {session.Id} · {session.WorkingDirectory} · unreachable");
                    }
                }
                Console.Error.WriteLine($"Next: {nextCommand}");
            }
            else
                Console.Error.WriteLine("No shared session is running.");
            return null;
        }

        var record = Store.Find(id);
        if (record is null)
            Console.Error.WriteLine($"No live session matches '{id}'.");
        return record;
    }

    private static int PrintResponse(PipeResponse response, bool status = false)
    {
        if (!response.Ok)
        {
            Console.Error.WriteLine(response.Message ?? "Session command failed.");
            return 1;
        }
        if (status)
            Console.WriteLine($"session: {response.SessionId}{Environment.NewLine}cwd: {response.WorkingDirectory}{Environment.NewLine}command running: {response.CommandRunning}"
                              + (response.CommandRunning && response.Message is { Length: > 0 } ? $"{Environment.NewLine}command: {response.Message}" : ""));
        else if (!string.IsNullOrWhiteSpace(response.Output))
            Console.WriteLine(response.Output);
        else if (!string.IsNullOrWhiteSpace(response.Message))
            Console.WriteLine(response.Message);
        return 0;
    }

    private static string? OptionValue(string[] args, string option)
    {
        for (var index = 0; index < args.Length - 1; index++)
            if (args[index].Equals(option, StringComparison.OrdinalIgnoreCase))
                return args[index + 1];
        return null;
    }

    private static int Unknown(string command)
    {
        Console.Error.WriteLine($"Unknown command '{command}'. Run `hitch --help` for usage.");
        return 2;
    }

    private static void PrintHelp()
    {
        Console.WriteLine("Hitch — share managed shell sessions with coding agents on Windows, Linux and macOS.");
        Console.WriteLine();
        Console.WriteLine("Usage: hitch [COMMAND]");
        Console.WriteLine("  hitch [on] [--shell PATH]       Start and attach a managed shell");
        Console.WriteLine("  hitch off                       Stop the current shared session");
        Console.WriteLine("  hitch status [SESSION-ID]       Show session state (list if ambiguous)");
        Console.WriteLine("  hitch context [SESSION-ID]      Show current directory, process state, and recent output");
        Console.WriteLine("  hitch capture -t SESSION-ID     Print recent transcript output");
        Console.WriteLine("  hitch send-keys -t ID [--wait SECONDS] [--force] [--tail N] KEYS  Send text or keys; --wait prints the new output");
        Console.WriteLine("  hitch run [-t ID] [--wait SECONDS] [--tail N] [--] COMMAND...  Run a command in a shared session");
        Console.WriteLine("  hitch kill SESSION-ID           End a managed shell session");
        Console.WriteLine("  hitch setup [--yes]             Install shell integration (PowerShell/CMD on Windows, Bash/Zsh on Linux and macOS)");
        Console.WriteLine("  hitch setup skill               Install the agent skill for Claude Code, Codex and OpenCode");
        Console.WriteLine("  hitch --skill                   Print built-in agent instructions");
    }

    internal static string GetAgentInstructions()
    {
        using var stream = typeof(Program).Assembly.GetManifestResourceStream("Hitch.AgentSkills.hitch.SKILL.md")
            ?? throw new InvalidOperationException("The embedded Hitch agent skill could not be found.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}
