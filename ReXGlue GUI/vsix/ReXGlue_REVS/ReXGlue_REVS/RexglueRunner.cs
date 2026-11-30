using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;
using Microsoft.VisualStudio.Shell;
using Microsoft.Win32;
using ReXGlue.Codegen;

namespace ReXGlue_REVS
{
    internal sealed class CodegenOptions
    {
        public bool Force { get; set; }
        public bool EnableExceptionHandlers { get; set; }
        public string LogLevel { get; set; }

        /// <summary>
        /// Options for rexglue codegen (SDK 0.12+). --force and --log-level are global options.
        /// Exception handlers are a manifest key now (generate_exception_handlers), not a CLI flag;
        /// RunCodegenAsync writes that key into [entrypoint] when EnableExceptionHandlers is set.
        /// </summary>
        internal string BuildCodegenArgumentSuffix()
        {
            string s = "";
            if (Force) s += " --force";
            if (!string.IsNullOrWhiteSpace(LogLevel))
                s += " --log-level \"" + LogLevel.Trim().Replace("\"", "") + "\"";
            return s;
        }
    }

    internal static class RexglueRunner
    {
        private const string RegPath = @"Software\Kitware\CMake\Packages\rexglue";

        internal static string ResolveRexglueExe()
        {
            try
            {
                using (var key = Registry.CurrentUser.OpenSubKey(RegPath))
                {
                    if (key != null)
                    {
                        // Each SDK install adds one value, named by a hash, whose data is the install prefix.
                        foreach (string name in key.GetValueNames())
                        {
                            if (!(key.GetValue(name) is string s) || string.IsNullOrWhiteSpace(s)) continue;
                            string dir = s.Trim();
                            string exe = dir.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? dir : Path.Combine(dir, "rexglue.exe");
                            if (File.Exists(exe)) return exe;
                            string binExe = Path.Combine(dir, "bin", "rexglue.exe");
                            if (File.Exists(binExe)) return binExe;
                        }
                    }
                }
            }
            catch { }

            try
            {
                foreach (string part in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries))
                {
                    string exe = Path.Combine(part.Trim(), "rexglue.exe");
                    if (File.Exists(exe)) return exe;
                }
            }
            catch { }

            return "rexglue";
        }

        private static bool IsFullPath(string exe)
        {
            return !string.IsNullOrEmpty(exe) &&
                   (exe.IndexOf(Path.DirectorySeparatorChar) >= 0 ||
                    exe.IndexOf(Path.AltDirectorySeparatorChar) >= 0 ||
                    (exe.Length >= 2 && exe[1] == ':'));
        }

        private static string Q(string path) => (path ?? "").Replace("\"", "\\\"");

        /// <summary>Runs rexglue with given argument string (e.g. codegen "x.toml" --force).
        /// When capture is given, every output line (stdout and stderr) is also added to it.</summary>
        private static async Task<int> RunRexglueAsync(string workingDirectory, string rexglueArgs, string userVisibleCommandLine, ICollection<string> capture = null)
        {
            string exe = ResolveRexglueExe();
            bool direct = IsFullPath(exe);
            await Commands.WriteOutputAsync(userVisibleCommandLine);

            var psi = new ProcessStartInfo
            {
                FileName = direct ? exe : "cmd.exe",
                Arguments = direct ? rexglueArgs : "/c rexglue " + rexglueArgs,
                WorkingDirectory = workingDirectory ?? "",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };

            using (var proc = new Process { StartInfo = psi, EnableRaisingEvents = true })
            {
                var tcs = new TaskCompletionSource<int>();
                // A null line marks the end of a stream. Exited can fire before the last lines arrive,
                // so wait for both ends before returning (the captured output must be complete).
                var outDone = new TaskCompletionSource<bool>();
                var errDone = new TaskCompletionSource<bool>();
                // A [hint] line under known SDK messages, once per kind per run. It goes out in the same
                // write as its line, so it stays under it although the writes are not awaited in order.
                var hints = new ErrorHintWatcher();
                proc.OutputDataReceived += (_, e) =>
                {
                    if (e.Data == null) { outDone.TrySetResult(true); return; }
                    if (capture != null) lock (capture) capture.Add(e.Data);
                    string text = WithHint(e.Data, hints.Check(e.Data));
                    _ = Task.Run(() => Commands.WriteOutputAsync(text));
                };
                proc.ErrorDataReceived += (_, e) =>
                {
                    if (e.Data == null) { errDone.TrySetResult(true); return; }
                    if (capture != null) lock (capture) capture.Add(e.Data);
                    string text = WithHint("[ERR] " + e.Data, hints.Check(e.Data));
                    _ = Task.Run(() => Commands.WriteOutputAsync(text));
                };
                proc.Exited += (_, __) => tcs.TrySetResult(proc.ExitCode);

                try
                {
                    if (!proc.Start())
                    {
                        await Commands.WriteOutputAsync("[ReXGlue] Failed to start rexglue.");
                        return -1;
                    }
                }
                catch (Exception ex)
                {
                    await Commands.WriteOutputAsync("[ReXGlue] Failed to start rexglue: " + ex.Message);
                    return -1;
                }

                proc.BeginOutputReadLine();
                proc.BeginErrorReadLine();
                int exit = await tcs.Task.ConfigureAwait(false);
                await Task.WhenAny(Task.WhenAll(outDone.Task, errDone.Task), Task.Delay(5000)).ConfigureAwait(false);
                return exit;
            }
        }

        private static string WithHint(string line, string hint) =>
            hint.Length > 0 ? line + "\n" + hint : line;

        public static async Task<int> RunCodegenAsync(AsyncPackage package, string tomlPath, CodegenOptions opts = null, ICollection<string> capture = null)
        {
            opts = opts ?? new CodegenOptions();
            string workDir = Path.GetDirectoryName(tomlPath) ?? "";
            if (opts.EnableExceptionHandlers)
            {
                try
                {
                    var lines = TomlFunctions.NormalizedLines(File.ReadAllText(tomlPath));
                    var r = TomlFunctions.SetEntrypointBool(lines, "generate_exception_handlers", true);
                    if (r.Item2)
                    {
                        File.WriteAllText(tomlPath, string.Join(Environment.NewLine, r.Item1));
                        await Commands.WriteOutputAsync("[ReXGlue] Set generate_exception_handlers = true in [entrypoint].");
                    }
                }
                catch (Exception ex) { await Commands.WriteOutputAsync("[ReXGlue] Could not set generate_exception_handlers: " + ex.Message); }
            }
            string args = "codegen \"" + Q(tomlPath) + "\"" + opts.BuildCodegenArgumentSuffix();
            string exe = ResolveRexglueExe();
            string echo = (IsFullPath(exe) ? "\"" + exe + "\" " : "rexglue ") + args;
            int exit = await RunRexglueAsync(workDir, args, "[ReXGlue] " + echo, capture);
            await Commands.WriteOutputAsync(string.Format("[{0:HH:mm:ss}] [Run Code Generation] Done. ExitCode: {1}", DateTime.Now, exit));
            return exit;
        }

        /// <summary>
        /// rexglue init (SDK 0.12+): --project-name NAME --xex-path PATH --project-root PATH [--scan-dll].
        /// The project is created in rootFolder\projectName. The XEX folder is the game root unless gameRoot is given.
        /// </summary>
        public static async Task<bool> RunInitAsync(string rootFolder, string projectName, string xexPath, string gameRoot = null, bool scanDll = false)
        {
            if (string.IsNullOrWhiteSpace(rootFolder) || string.IsNullOrWhiteSpace(projectName) || string.IsNullOrWhiteSpace(xexPath))
                return false;
            string fullPath = Path.Combine(rootFolder, projectName);
            try { Directory.CreateDirectory(fullPath); } catch { }

            string args = "init --project-name \"" + Q(projectName) + "\" --xex-path \"" + Q(xexPath) + "\" --project-root \"" + Q(fullPath) + "\"";
            if (!string.IsNullOrWhiteSpace(gameRoot)) args += " --game-root \"" + Q(gameRoot) + "\"";
            if (scanDll) args += " --scan-dll";
            string exe = ResolveRexglueExe();
            string echo = "[Initialize Project]\n  Command: " + (IsFullPath(exe) ? "\"" + exe + "\" " : "rexglue ") + args;
            int exit = await RunRexglueAsync(fullPath, args, echo);

            await Commands.WriteOutputAsync("[Initialize Project] ExitCode: " + exit);

            if (exit == 0)
            {
                try
                {
                    string root = string.IsNullOrWhiteSpace(gameRoot) ? Path.GetDirectoryName(Path.GetFullPath(xexPath)) : Path.GetFullPath(gameRoot);
                    WriteLaunchVsJson(fullPath, projectName, root);
                    await Commands.WriteOutputAsync("[Initialize Project] Created .vs/launch.vs.json for " + ProjectNameToExeName(projectName));
                }
                catch (Exception ex) { await Commands.WriteOutputAsync("[Launch config] " + ex.Message); }
            }

            return exit == 0;
        }

        /// <summary>The CMake target and executable keep the project name as typed (SDK 0.12+ init template).</summary>
        private static string ProjectNameToExeName(string projectName)
        {
            if (string.IsNullOrWhiteSpace(projectName)) return "app.exe";
            return projectName.Trim() + ".exe";
        }

        private static void WriteLaunchVsJson(string projectRoot, string projectName, string gameRoot)
        {
            string vsDir = Path.Combine(projectRoot, ".vs");
            Directory.CreateDirectory(vsDir);
            string exeName = ProjectNameToExeName(projectName);
            string gameRootEscaped = (gameRoot ?? Path.Combine(projectRoot, "assets")).Replace("\\", "\\\\").Replace("\"", "");
            string json =
                "{\n" +
                "  \"version\": \"0.2.1\",\n" +
                "  \"defaults\": {},\n" +
                "  \"configurations\": [\n" +
                "    {\n" +
                "      \"type\": \"default\",\n" +
                "      \"project\": \"CMakeLists.txt\",\n" +
                "      \"projectTarget\": \"" + exeName + "\",\n" +
                "      \"name\": \"" + exeName + "\",\n" +
                "      \"args\": [\n" +
                "        \"--title.game_root=" + gameRootEscaped + "\",\n" +
                "        \"--log.level=debug\",\n" +
                "        \"--gpu.vsync=false\",\n" +
                "        \"--log.file_name=debug.log\"\n" +
                "      ]\n" +
                "    }\n" +
                "  ]\n" +
                "}\n";
            File.WriteAllText(Path.Combine(vsDir, "launch.vs.json"), json);
        }
    }
}
