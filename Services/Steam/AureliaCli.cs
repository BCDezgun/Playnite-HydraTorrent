using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace HydraTorrent.Services.Steam
{
    /// <summary>How Steam games are launched.</summary>
    public enum SteamLaunchMode
    {
        /// <summary>Use the Steam client for online features when one is installed, else run standalone.</summary>
        Automatic = 0,
        /// <summary>Never involve a Steam client (offline / single-player; Steamworks online features unavailable).</summary>
        Standalone = 1,
        /// <summary>Bridge to the installed Steam client so Steamworks online and P2P multiplayer work.</summary>
        HostSteam = 2
    }

    /// <summary>What one Aurelia run produced.</summary>
    public class AureliaRunResult
    {
        public int ExitCode { get; set; }
        /// <summary>Everything written to stdout (the command's JSON result).</summary>
        public string Stdout { get; set; } = "";
        /// <summary>Non-JSON stderr text (log lines), for error messages.</summary>
        public string StderrText { get; set; } = "";
        /// <summary>Parsed stdout, or null.</summary>
        public JToken Json { get; set; }
        /// <summary>The error Aurelia reported, or one derived from the exit code.</summary>
        public AureliaError Error { get; set; }
        public bool Cancelled { get; set; }
        public bool Ok => ExitCode == 0 && Error == null && !Cancelled;
    }

    /// <summary>
    /// Runs the Aurelia command-line Steam client (https://github.com/Drackrath/Aurelia, GPL-3.0-or-later).
    /// Aurelia is only ever started as a separate, unmodified process: nothing of it is linked into the
    /// plugin. Every run is windowless (no console pops up) and uses --json, so stdout carries JSON
    /// results and stderr carries NDJSON progress events.
    /// </summary>
    public class AureliaCli
    {
        public string ExePath { get; }
        /// <summary>Aurelia config folder (AURELIA_CONFIG_DIR); null uses Aurelia's own default.</summary>
        public string ConfigDir { get; }

        public AureliaCli(string exePath, string configDir = null)
        {
            ExePath = exePath;
            ConfigDir = string.IsNullOrWhiteSpace(configDir) ? null : configDir;
        }

        public bool IsAvailable => !string.IsNullOrEmpty(ExePath) && File.Exists(ExePath);

        // ── Process plumbing ───────────────────────────────────────────────

        /// <summary>Quotes one argument the way CommandLineToArgvW / the MS C runtime parses it.</summary>
        public static string QuoteArgument(string arg)
        {
            if (arg == null) return "\"\"";
            if (arg.Length > 0 && arg.IndexOfAny(new[] { ' ', '\t', '\n', '\v', '"' }) < 0) return arg;

            var sb = new StringBuilder("\"");
            for (int i = 0; i < arg.Length; i++)
            {
                int backslashes = 0;
                while (i < arg.Length && arg[i] == '\\') { backslashes++; i++; }
                if (i == arg.Length)
                {
                    sb.Append('\\', backslashes * 2);   // before the closing quote
                    break;
                }
                if (arg[i] == '"')
                    sb.Append('\\', backslashes * 2 + 1).Append('"');
                else
                    sb.Append('\\', backslashes).Append(arg[i]);
            }
            return sb.Append('"').ToString();
        }

        /// <summary>The start info for a run: --json first, no window, everything redirected.</summary>
        public ProcessStartInfo BuildStartInfo(IEnumerable<string> args, IDictionary<string, string> env = null)
        {
            var all = new[] { "--json" }.Concat(args ?? Enumerable.Empty<string>());
            var psi = new ProcessStartInfo
            {
                FileName = ExePath,
                Arguments = string.Join(" ", all.Select(QuoteArgument)),
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden,
                ErrorDialog = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = new UTF8Encoding(false),
                StandardErrorEncoding = new UTF8Encoding(false),
                WorkingDirectory = Path.GetDirectoryName(ExePath) ?? Environment.CurrentDirectory
            };
            // Never let Aurelia stop to ask on a terminal nobody can see.
            psi.EnvironmentVariables["NO_COLOR"] = "1";
            if (ConfigDir != null) psi.EnvironmentVariables["AURELIA_CONFIG_DIR"] = ConfigDir;
            if (env != null)
                foreach (var kv in env) psi.EnvironmentVariables[kv.Key] = kv.Value;
            return psi;
        }

        /// <summary>
        /// Runs one command. <paramref name="onEvent"/> gets every JSON object line from stdout and stderr
        /// that has an "event" (progress, qr_challenge, guard_required…) together with the process's stdin,
        /// so a handler can answer (a Steam Guard code, "cancel"). Stdin stays open only when
        /// <paramref name="interactive"/> is set; otherwise it is closed at once so nothing can wait on it.
        /// Cancelling writes "cancel" (which interactive commands honour), then ends the process tree.
        /// </summary>
        public async Task<AureliaRunResult> RunAsync(
            IEnumerable<string> args,
            Action<JObject, TextWriter> onEvent = null,
            CancellationToken ct = default,
            IDictionary<string, string> env = null,
            bool interactive = false,
            Action<Process> onStarted = null)
        {
            if (!IsAvailable)
                throw new FileNotFoundException("Aurelia was not found. Download it in the plugin settings (Steam section).", ExePath);

            var psi = BuildStartInfo(args, env);
            var stdout = new StringBuilder();
            var stderr = new StringBuilder();
            var stdoutDone = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var stderrDone = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var exited = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            AureliaError lastError = null;
            bool cancelled = false;

            using (var p = new Process { StartInfo = psi, EnableRaisingEvents = true })
            {
                TextWriter stdin = null;
                void Handle(string line, bool isStdout)
                {
                    var o = AureliaJson.TryParseObject(line);
                    if (o == null)
                    {
                        if (!isStdout && !string.IsNullOrWhiteSpace(line)) lock (stderr) stderr.AppendLine(line);
                        return;
                    }
                    var err = AureliaJson.ParseError(o);
                    if (err != null) lastError = err;
                    if (AureliaJson.EventName(o) != null)
                    {
                        try { onEvent?.Invoke(o, stdin); }
                        catch (Exception ex) { lock (stderr) stderr.AppendLine("event handler failed: " + ex.Message); }
                    }
                }

                p.OutputDataReceived += (s, e) =>
                {
                    if (e.Data == null) { stdoutDone.TrySetResult(true); return; }
                    lock (stdout) stdout.AppendLine(e.Data);
                    Handle(e.Data, true);
                };
                p.ErrorDataReceived += (s, e) =>
                {
                    if (e.Data == null) { stderrDone.TrySetResult(true); return; }
                    Handle(e.Data, false);
                };
                p.Exited += (s, e) => exited.TrySetResult(true);

                p.Start();
                stdin = TextWriter.Synchronized(p.StandardInput);
                p.StandardInput.AutoFlush = true;
                if (!interactive)
                {
                    try { p.StandardInput.Close(); } catch { }
                }
                p.BeginOutputReadLine();
                p.BeginErrorReadLine();
                onStarted?.Invoke(p);

                using (ct.Register(() =>
                {
                    cancelled = true;
                    _ = Task.Run(async () =>
                    {
                        try { if (interactive) await stdin.WriteLineAsync("cancel"); } catch { }
                        await Task.WhenAny(exited.Task, Task.Delay(3000));
                        if (!exited.Task.IsCompleted) KillTree(p);
                    });
                }))
                {
                    await exited.Task.ConfigureAwait(false);
                    // Drain both pipes before reading the buffers.
                    await Task.WhenAny(Task.WhenAll(stdoutDone.Task, stderrDone.Task), Task.Delay(5000)).ConfigureAwait(false);
                }

                var result = new AureliaRunResult
                {
                    ExitCode = SafeExitCode(p),
                    Stdout = stdout.ToString(),
                    StderrText = stderr.ToString().Trim(),
                    Cancelled = cancelled
                };
                result.Json = AureliaJson.TryParseDocument(result.Stdout);
                result.Error = lastError ?? AureliaJson.ParseError(result.Json as JObject);
                if (result.Error == null && result.ExitCode != 0)
                {
                    result.Error = new AureliaError
                    {
                        Type = AureliaJson.ErrorTypeForExitCode(result.ExitCode),
                        Message = string.IsNullOrEmpty(result.StderrText)
                            ? $"Aurelia exited with code {result.ExitCode}"
                            : LastLine(result.StderrText)
                    };
                }
                return result;
            }
        }

        private static int SafeExitCode(Process p)
        {
            try { return p.ExitCode; } catch { return -1; }
        }

        private static string LastLine(string text) =>
            text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries).LastOrDefault() ?? text;

        /// <summary>Ends a process and its children (a launched game, a downloader), without a window.</summary>
        public static void KillTree(Process p)
        {
            try
            {
                if (p.HasExited) return;
                using (var k = Process.Start(new ProcessStartInfo
                {
                    FileName = "taskkill",
                    Arguments = $"/T /F /PID {p.Id}",
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    WindowStyle = ProcessWindowStyle.Hidden,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                }))
                {
                    k?.WaitForExit(5000);
                }
            }
            catch { }
            try { if (!p.HasExited) p.Kill(); } catch { }
        }

        private static string Id(int appId) => appId.ToString(System.Globalization.CultureInfo.InvariantCulture);

        // ── Account ────────────────────────────────────────────────────────

        public async Task<AureliaHealth> GetHealthAsync(CancellationToken ct = default)
        {
            var r = await RunAsync(new[] { "login", "--health" }, ct: ct).ConfigureAwait(false);
            return r.ExitCode == 0 ? AureliaJson.ParseHealth(r.Json) : new AureliaHealth();
        }

        /// <summary>
        /// QR sign-in: <paramref name="onQrUrl"/> gets the challenge URL to show as a QR code (it can be
        /// refreshed), <paramref name="onScanned"/> fires once the Steam app has scanned it.
        /// </summary>
        public Task<AureliaRunResult> LoginWithQrAsync(Action<string> onQrUrl, Action onScanned, int timeoutSeconds, CancellationToken ct)
        {
            return RunAsync(new[] { "login", "--qr", "--timeout", Math.Max(30, timeoutSeconds).ToString() },
                (o, stdin) =>
                {
                    switch (AureliaJson.EventName(o))
                    {
                        case "qr_challenge": onQrUrl?.Invoke((string)o["url"]); break;
                        case "qr_scanned": onScanned?.Invoke(); break;
                    }
                },
                ct, interactive: true);
        }

        /// <summary>
        /// Password sign-in. The password goes through AURELIA_PASSWORD, never the command line (where other
        /// programs could read it). When Steam asks for an e-mail or authenticator code,
        /// <paramref name="askGuardCode"/> is called with the kind ("email" / "device") and its answer is
        /// sent; null cancels. <paramref name="onConfirmInApp"/> fires when the user can approve in the app.
        /// </summary>
        public Task<AureliaRunResult> LoginWithPasswordAsync(
            string username, string password, string guardCode,
            Func<string, string> askGuardCode, Action onConfirmInApp, CancellationToken ct)
        {
            var args = new List<string> { "login", "--username", username };
            if (!string.IsNullOrWhiteSpace(guardCode)) args.AddRange(new[] { "--guard", guardCode.Trim() });
            var env = new Dictionary<string, string> { ["AURELIA_PASSWORD"] = password ?? "" };

            return RunAsync(args, (o, stdin) =>
            {
                if (AureliaJson.EventName(o) != "guard_required") return;
                var type = (string)o["type"] ?? "device";
                if (type == "device_confirmation")
                {
                    onConfirmInApp?.Invoke();
                    return;
                }
                var code = askGuardCode?.Invoke(type);
                stdin?.WriteLine(string.IsNullOrWhiteSpace(code) ? "cancel" : code.Trim());
            }, ct, env, interactive: true);
        }

        public Task<AureliaRunResult> LogoutAsync(CancellationToken ct = default) =>
            RunAsync(new[] { "logout" }, ct: ct);

        // ── Library ────────────────────────────────────────────────────────

        /// <summary>Games on the signed-in account (<c>aurelia list</c>).</summary>
        public async Task<List<AureliaLibraryEntry>> ListLibraryAsync(bool installedOnly = false, CancellationToken ct = default)
        {
            var args = new List<string> { "list" };
            if (installedOnly) args.Add("--installed");
            var r = await RunAsync(args, ct: ct).ConfigureAwait(false);
            if (!r.Ok) throw new AureliaException(r);
            return AureliaJson.ParseLibrary(r.Json);
        }

        /// <summary>Where the game is installed, or null (local check, no sign-in needed).</summary>
        public async Task<string> GetInstallPathAsync(int appId, CancellationToken ct = default)
        {
            var r = await RunAsync(new[] { "available", Id(appId) }, ct: ct).ConfigureAwait(false);
            return r.ExitCode == 0 ? AureliaJson.ParseAvailablePath(r.Json) : null;
        }

        public async Task<List<AureliaBacklogEntry>> ListBacklogAsync(CancellationToken ct = default)
        {
            var r = await RunAsync(new[] { "install", "list" }, ct: ct).ConfigureAwait(false);
            return r.ExitCode == 0 ? AureliaJson.ParseBacklog(r.Json) : new List<AureliaBacklogEntry>();
        }

        // ── Install / update / verify (stream progress) ────────────────────

        private static Action<JObject, TextWriter> ProgressHandler(Action<AureliaProgress> onProgress) =>
            (o, _) =>
            {
                var pr = AureliaJson.ParseProgress(o);
                if (pr != null) onProgress?.Invoke(pr);
            };

        public Task<AureliaRunResult> InstallAsync(int appId, string library, Action<AureliaProgress> onProgress,
            CancellationToken ct, Action<Process> onStarted = null)
        {
            var args = new List<string> { "install", Id(appId) };
            if (!string.IsNullOrWhiteSpace(library)) args.AddRange(new[] { "--library", library });
            return RunAsync(args, ProgressHandler(onProgress), ct, onStarted: onStarted);
        }

        public Task<AureliaRunResult> ResumeInstallAsync(int appId, Action<AureliaProgress> onProgress,
            CancellationToken ct, Action<Process> onStarted = null) =>
            RunAsync(new[] { "install", "resume", Id(appId) }, ProgressHandler(onProgress), ct, onStarted: onStarted);

        public Task<AureliaRunResult> UpdateAsync(int appId, Action<AureliaProgress> onProgress,
            CancellationToken ct, Action<Process> onStarted = null) =>
            RunAsync(new[] { "update", Id(appId) }, ProgressHandler(onProgress), ct, onStarted: onStarted);

        public Task<AureliaRunResult> VerifyAsync(int appId, Action<AureliaProgress> onProgress,
            CancellationToken ct, Action<Process> onStarted = null) =>
            RunAsync(new[] { "verify", Id(appId) }, ProgressHandler(onProgress), ct, onStarted: onStarted);

        /// <summary>Pauses a running install, keeping what's on disk (resume with <see cref="ResumeInstallAsync"/>).</summary>
        public Task<AureliaRunResult> PauseInstallAsync(int appId) =>
            RunAsync(new[] { "install", "pause", Id(appId) });

        public Task<AureliaRunResult> StopInstallAsync(int appId) =>
            RunAsync(new[] { "install", "stop", Id(appId) });

        public Task<AureliaRunResult> ForgetInstallAsync(int appId, bool deleteFiles)
        {
            var args = new List<string> { "install", "forget", Id(appId) };
            if (deleteFiles) args.Add("--delete-files");
            return RunAsync(args);
        }

        public Task<AureliaRunResult> UninstallAsync(int appId, CancellationToken ct = default) =>
            RunAsync(new[] { "uninstall", Id(appId) }, ct: ct);

        // ── Launch ─────────────────────────────────────────────────────────

        /// <summary>
        /// The mode to actually use: bridging needs an installed Steam client, so without one the launch
        /// falls back to standalone. Automatic leaves the choice to Aurelia (standalone, except games that
        /// require the client, such as Family-Shared ones).
        /// </summary>
        public static SteamLaunchMode EffectiveLaunchMode(SteamLaunchMode configured, bool steamInstalled) =>
            configured == SteamLaunchMode.HostSteam && !steamInstalled ? SteamLaunchMode.Standalone : configured;

        /// <summary>The play arguments for a launch mode (see <see cref="SteamLaunchMode"/>).</summary>
        public static List<string> BuildPlayArgs(int appId, SteamLaunchMode mode)
        {
            var args = new List<string> { "play", Id(appId) };
            switch (mode)
            {
                case SteamLaunchMode.Standalone:
                    args.AddRange(new[] { "--steam-mode", "none" });   // no Steam client at all
                    break;
                case SteamLaunchMode.HostSteam:
                    args.Add("--steam");                               // bridge to the installed client (started silently)
                    break;
            }
            return args;
        }

        /// <summary>Starts the game and waits until it exits (Aurelia's <c>play</c> blocks for the session).</summary>
        public Task<AureliaRunResult> PlayAsync(int appId, Action<Process> onStarted, CancellationToken ct = default,
            SteamLaunchMode mode = SteamLaunchMode.Automatic) =>
            RunAsync(BuildPlayArgs(appId, mode), ct: ct, onStarted: onStarted);

        /// <summary>True if a Steam client is installed for this user (needed for <see cref="SteamLaunchMode.HostSteam"/>).</summary>
        public static bool IsSteamClientInstalled()
        {
            try
            {
                using (var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Valve\Steam"))
                {
                    var exe = key?.GetValue("SteamExe") as string;
                    return !string.IsNullOrEmpty(exe) && File.Exists(exe.Replace('/', '\\'));
                }
            }
            catch
            {
                return false;
            }
        }

        public Task<AureliaRunResult> StopGameAsync(int appId, bool force = false)
        {
            var args = new List<string> { "stop", Id(appId) };
            if (force) args.Add("--force");
            return RunAsync(args);
        }
    }

    public class AureliaException : Exception
    {
        public AureliaRunResult Result { get; }
        public string ErrorType => Result?.Error?.Type;

        public AureliaException(AureliaRunResult result)
            : base(result?.Error?.ToString() ?? $"Aurelia failed (exit code {result?.ExitCode})")
        {
            Result = result;
        }
    }
}
