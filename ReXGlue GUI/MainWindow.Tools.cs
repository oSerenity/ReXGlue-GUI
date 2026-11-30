using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using ReXGlue.Codegen;
using Path = System.IO.Path;
using Process = System.Diagnostics.Process;

namespace ReXGlue_GUI
{
    // Check Prerequisites, Build & Run and Recent manifests.
    public partial class MainWindow
    {
        // ── PREREQUISITES ─────────────────────────────────────────────────

        private async void buttonPrereq_Click(object sender, RoutedEventArgs e)
        {
            buttonPrereq.IsEnabled = false;
            ShowOutputTab();
            AppendOutput("[Prerequisites] Checking Visual Studio, Clang, CMake, Ninja, git, rexglue and the SDK install...");
            try
            {
                string exe = FindRexglueExe() ?? "";
                var results = await Task.Run(() => PrerequisiteCheck.Run(exe));
                foreach (string line in PrerequisiteCheck.Format(results)) AppendOutput(line);

                int missing  = results.Count(r => r.Status == PrereqStatus.Missing);
                int warnings = results.Count(r => r.Status == PrereqStatus.Warning);
                if (missing == 0 && warnings == 0)
                    AppendOutput("[Prerequisites] Everything is in place.", OutOk);
                else
                    AppendOutput($"[Prerequisites] {missing} missing, {warnings} to check. Each problem has a fix line under it.",
                                 missing > 0 ? OutErr : OutWarn);
            }
            catch (Exception ex) { AppendOutput($"[Error] Prerequisite check failed: {ex.Message}", OutErr); }
            finally { buttonPrereq.IsEnabled = true; }
        }

        // ── RECENT MANIFESTS ──────────────────────────────────────────────

        private const int MaxRecent = 10;
        private static string RecentPath => Path.Combine(AppDataReXGlue, "recent.txt");

        private static List<string> LoadRecent()
        {
            try
            {
                if (!File.Exists(RecentPath)) return new List<string>();
                return File.ReadAllLines(RecentPath)
                           .Select(l => l.Trim())
                           .Where(l => l.Length > 0)
                           .Distinct(StringComparer.OrdinalIgnoreCase)
                           .Take(MaxRecent)
                           .ToList();
            }
            catch { return new List<string>(); }
        }

        private static void SaveRecent(List<string> paths)
        {
            try
            {
                Directory.CreateDirectory(AppDataReXGlue);
                File.WriteAllLines(RecentPath, paths.Take(MaxRecent));
            }
            catch { }
        }

        /// <summary>Puts the manifest at the top of the Recent list (called when a manifest is loaded).</summary>
        private static void AddRecent(string path)
        {
            string full;
            try { full = Path.GetFullPath(path); } catch { return; }
            var list = LoadRecent();
            list.RemoveAll(p => string.Equals(p, full, StringComparison.OrdinalIgnoreCase));
            list.Insert(0, full);
            SaveRecent(list);
        }

        private void buttonRecent_Click(object sender, RoutedEventArgs e)
        {
            var menu = new ContextMenu { PlacementTarget = buttonRecent, Placement = PlacementMode.Bottom };
            var list = LoadRecent();

            if (list.Count == 0)
                menu.Items.Add(new MenuItem { Header = new TextBlock { Text = "No recent manifests yet" }, IsEnabled = false });

            foreach (string path in list)
            {
                bool exists = File.Exists(path);
                // A TextBlock header keeps underscores in paths from turning into access keys.
                var item = new MenuItem
                {
                    Header    = new TextBlock { Text = exists ? path : path + "  (missing)" },
                    IsEnabled = exists
                };
                string p = path;
                item.Click += (_, _) =>
                {
                    textBoxCodeGenFile.Text = p;
                    textBoxCodeGenDir.Text  = Path.GetDirectoryName(p) ?? string.Empty;
                    LoadTomlFile(p);
                };
                menu.Items.Add(item);
            }

            if (list.Count > 0)
            {
                menu.Items.Add(new Separator());
                var clear = new MenuItem { Header = new TextBlock { Text = "Clear list" } };
                clear.Click += (_, _) => SaveRecent(new List<string>());
                menu.Items.Add(clear);
            }
            menu.IsOpen = true;
        }

        // ── BUILD & RUN ───────────────────────────────────────────────────
        // Builds the project the loaded manifest belongs to with its CMake presets (the SDK 0.12 init
        // template: configure preset win-amd64, build preset win-amd64-debug) inside a Visual Studio
        // developer environment, then starts the game with --title.game_root.

        private const string BuildRunTag     = "[Build & Run]";
        private const int    MaxGameLines    = 5000;
        private const string ConfigurePreset = "win-amd64";
        private const string BuildPreset     = "win-amd64-debug";

        private static string GameRootsPath => Path.Combine(AppDataReXGlue, "game_roots.txt");

        private Process? _buildRunProcess;
        private bool     _buildRunActive;
        private bool     _buildRunStopRequested;

        private async void buttonBuildRun_Click(object sender, RoutedEventArgs e)
        {
            if (_buildRunActive)
            {
                _buildRunStopRequested = true;
                try { _buildRunProcess?.Kill(entireProcessTree: true); } catch { }
                return;
            }
            if (_fixLoopRunning || !buttonRunCodeGen.IsEnabled)
            { AppendOutput($"{BuildRunTag} Code generation is running. Wait for it to finish first.", OutWarn); return; }
            if (string.IsNullOrWhiteSpace(_currentTomlPath) || !File.Exists(_currentTomlPath))
            { MessageBox.Show("Load the project's manifest in the Code Gen tab first.", "Build & Run", MessageBoxButton.OK, MessageBoxImage.Warning); return; }

            buttonSave_Click(sender, e);

            string? root = FindProjectRoot(Path.GetDirectoryName(_currentTomlPath) ?? "");
            if (root == null)
            {
                MessageBox.Show("Couldn't find the project folder: no CMakePresets.json with a CMakeLists.txt in the manifest's folder " +
                                "or the 3 folders above it.\n\nBuild & Run works with projects made by rexglue init (SDK 0.12 or newer).",
                                "Build & Run", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            string gameRoot = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift) ? "" : FindGameRoot(root);
            if (gameRoot.Length == 0)
            {
                string? picked = BrowseForFolder("Select the folder with the game files (--title.game_root)");
                if (picked == null) return;
                gameRoot = picked;
                SaveGameRoot(root, gameRoot);
            }

            _buildRunActive        = true;
            _buildRunStopRequested = false;
            buttonBuildRun.Content     = "■ Stop";
            buttonRunCodeGen.IsEnabled = false;
            buttonFixLoop.IsEnabled    = false;
            ShowOutputTab();

            try
            {
                string vs     = await Task.Run(() => PrerequisiteCheck.FindVisualStudio());
                string devCmd = PrerequisiteCheck.FindVsDevCmd(vs);
                if (devCmd.Length == 0)
                {
                    AppendOutput($"{BuildRunTag} Visual Studio with the C++ tools wasn't found. Press the ✓ button (Check Prerequisites) to see what's missing.", OutErr);
                    return;
                }

                string name = ReadProjectName(root);
                var hints = new ErrorHintWatcher();

                // `&` after VsDevCmd: its exit code can be non-zero after a harmless optional step, and cmake fails
                // on its own if the environment is really missing. `&&` binds tighter, so the build needs the configure.
                string command = $"call \"{devCmd}\" -arch=amd64 -host_arch=amd64 -no_logo & " +
                                 $"cmake --preset {ConfigurePreset} && cmake --build --preset {BuildPreset}";
                AppendOutput($"{BuildRunTag}\n  Project: {root}\n  Game:    {gameRoot}\n  Command: cmake --preset {ConfigurePreset} && cmake --build --preset {BuildPreset}");

                var build = new ProcessStartInfo("cmd.exe") { Arguments = $"/s /c \"{command}\"", WorkingDirectory = root };
                int? code = await RunBuildRunProcessAsync(build, hints, int.MaxValue);
                if (_buildRunStopRequested) { AppendOutput($"{BuildRunTag} Stopped.", OutWarn); return; }
                if (code == null) return;
                if (code != 0) { AppendOutput($"{BuildRunTag} The build failed (exit code {code}). The first error above is the one to fix.", OutErr); return; }
                AppendOutput($"{BuildRunTag} Build done.", OutOk);

                string exe = FindBuiltExe(root, name);
                if (exe.Length == 0)
                {
                    AppendOutput($"{BuildRunTag} The build finished, but {name}.exe isn't in {Path.Combine(root, "out", "build", ConfigurePreset, "Debug")}.", OutErr);
                    return;
                }

                var game = new ProcessStartInfo(exe) { WorkingDirectory = root };
                game.ArgumentList.Add("--title.game_root=" + gameRoot);
                AppendOutput($"{BuildRunTag} Starting {Path.GetFileName(exe)} --title.game_root=\"{gameRoot}\"");
                buttonRunCodeGen.IsEnabled = true;
                buttonFixLoop.IsEnabled    = true;

                code = await RunBuildRunProcessAsync(game, hints, MaxGameLines);
                if (_buildRunStopRequested) AppendOutput($"{BuildRunTag} Game stopped.", OutWarn);
                else if (code != null) AppendOutput($"{BuildRunTag} Game exited (exit code {code}).", code == 0 ? OutOk : OutWarn);
            }
            catch (Exception ex) { AppendOutput($"[Error] Build & Run: {ex.Message}", OutErr); }
            finally
            {
                _buildRunActive  = false;
                _buildRunProcess = null;
                buttonBuildRun.Content     = "Build & Run (Debug)";
                buttonRunCodeGen.IsEnabled = true;
                buttonFixLoop.IsEnabled    = true;
            }
        }

        /// <summary>Runs a process with its output in the Output tab and hints under known messages.
        /// Returns the exit code, or null when it could not start.</summary>
        private async Task<int?> RunBuildRunProcessAsync(ProcessStartInfo psi, ErrorHintWatcher hints, int maxLines)
        {
            psi.UseShellExecute        = false;
            psi.RedirectStandardOutput = true;
            psi.RedirectStandardError  = true;
            psi.CreateNoWindow         = true;

            using var proc = new Process { StartInfo = psi, EnableRaisingEvents = true };
            int count = 0;
            void OnLine(string? data)
            {
                if (string.IsNullOrEmpty(data)) return;
                string hint = hints.Check(data);
                int n = Interlocked.Increment(ref count);
                if (n > maxLines)
                {
                    if (n == maxLines + 1)
                        Dispatcher.BeginInvoke(() => AppendOutput($"{BuildRunTag} Over {maxLines} lines of output; the rest isn't shown.", OutWarn));
                    if (hint.Length > 0) Dispatcher.BeginInvoke(() => AppendOutput(hint, OutInfo));
                    return;
                }
                Dispatcher.BeginInvoke(() =>
                {
                    AppendRawLine(data);
                    if (hint.Length > 0) AppendOutput(hint, OutInfo);
                });
            }
            proc.OutputDataReceived += (_, a) => OnLine(a.Data);
            proc.ErrorDataReceived  += (_, a) => OnLine(a.Data);

            try { proc.Start(); }
            catch (Exception ex)
            {
                AppendOutput($"{BuildRunTag} Couldn't start {psi.FileName}: {ex.Message}", OutErr);
                return null;
            }
            _buildRunProcess = proc;
            proc.BeginOutputReadLine();
            proc.BeginErrorReadLine();
            await Task.Run(() => proc.WaitForExit());   // also waits for the redirected output to drain
            _buildRunProcess = null;
            return proc.ExitCode;
        }

        /// <summary>The folder with CMakePresets.json and CMakeLists.txt: the manifest's folder or up to 3 above it.</summary>
        internal static string? FindProjectRoot(string startDir)
        {
            if (string.IsNullOrWhiteSpace(startDir)) return null;
            DirectoryInfo? dir = new DirectoryInfo(startDir);
            for (int i = 0; i <= 3 && dir != null; i++, dir = dir.Parent)
            {
                if (File.Exists(Path.Combine(dir.FullName, "CMakePresets.json")) &&
                    File.Exists(Path.Combine(dir.FullName, "CMakeLists.txt")))
                    return dir.FullName;
            }
            return null;
        }

        /// <summary>The name in rexglue_project(name ...) of CMakeLists.txt (the target and exe name),
        /// else the name in project(...), else the folder name.</summary>
        internal static string ReadProjectName(string projectRoot)
        {
            try
            {
                string text = File.ReadAllText(Path.Combine(projectRoot, "CMakeLists.txt"));
                foreach (string pattern in new[] { @"rexglue_project\s*\(\s*""?([^\s"")$]+)", @"\bproject\s*\(\s*""?([^\s"")$]+)" })
                {
                    Match m = Regex.Match(text, pattern, RegexOptions.IgnoreCase);
                    if (m.Success) return m.Groups[1].Value;
                }
            }
            catch { }
            return new DirectoryInfo(projectRoot).Name;
        }

        /// <summary>out/build/win-amd64/Debug/&lt;name&gt;.exe, or the only exe in that folder (for a project
        /// that renames its output), or "".</summary>
        internal static string FindBuiltExe(string projectRoot, string name)
        {
            string dir = Path.Combine(projectRoot, "out", "build", ConfigurePreset, "Debug");
            string exe = Path.Combine(dir, name + ".exe");
            if (File.Exists(exe)) return exe;
            if (!Directory.Exists(dir)) return "";
            string[] all = Directory.GetFiles(dir, "*.exe", SearchOption.TopDirectoryOnly);
            return all.Length == 1 ? all[0] : "";
        }

        /// <summary>The game folder: --title.game_root in .vs/launch.vs.json (New Project writes it there),
        /// else the one picked here before for this project, or "".</summary>
        internal static string FindGameRoot(string projectRoot)
        {
            string fromLaunch = ReadGameRootFromLaunchJson(Path.Combine(projectRoot, ".vs", "launch.vs.json"));
            if (fromLaunch.Length > 0 && Directory.Exists(fromLaunch)) return fromLaunch;
            try
            {
                if (File.Exists(GameRootsPath))
                    foreach (string line in File.ReadAllLines(GameRootsPath))
                    {
                        int bar = line.IndexOf('|');
                        if (bar > 0 && string.Equals(line.Substring(0, bar), projectRoot, StringComparison.OrdinalIgnoreCase))
                        {
                            string root = line.Substring(bar + 1).Trim();
                            if (Directory.Exists(root)) return root;
                        }
                    }
            }
            catch { }
            return "";
        }

        internal static string ReadGameRootFromLaunchJson(string launchJsonPath)
        {
            const string Key = "--title.game_root=";
            try
            {
                if (!File.Exists(launchJsonPath)) return "";
                var options = new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };
                using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(launchJsonPath), options);
                if (!doc.RootElement.TryGetProperty("configurations", out JsonElement configs) || configs.ValueKind != JsonValueKind.Array)
                    return "";
                foreach (JsonElement config in configs.EnumerateArray())
                {
                    if (config.ValueKind != JsonValueKind.Object ||
                        !config.TryGetProperty("args", out JsonElement args) || args.ValueKind != JsonValueKind.Array)
                        continue;
                    foreach (JsonElement arg in args.EnumerateArray())
                    {
                        string s = arg.ValueKind == JsonValueKind.String ? arg.GetString() ?? "" : "";
                        if (s.StartsWith(Key, StringComparison.OrdinalIgnoreCase))
                            return s.Substring(Key.Length).Trim().Trim('"');
                    }
                }
            }
            catch { }
            return "";
        }

        private static void SaveGameRoot(string projectRoot, string gameRoot)
        {
            try
            {
                Directory.CreateDirectory(AppDataReXGlue);
                var lines = File.Exists(GameRootsPath) ? File.ReadAllLines(GameRootsPath).ToList() : new List<string>();
                lines.RemoveAll(l => l.StartsWith(projectRoot + "|", StringComparison.OrdinalIgnoreCase));
                lines.Add(projectRoot + "|" + gameRoot);
                File.WriteAllLines(GameRootsPath, lines);
            }
            catch { }
        }
    }
}
