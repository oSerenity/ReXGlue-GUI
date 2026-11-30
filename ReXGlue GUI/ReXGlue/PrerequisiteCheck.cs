using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;

// Shared by the WPF app and the VS extension (linked into ReXGlue_REVS.csproj), so keep it C# 7.3 and null-clean.
namespace ReXGlue.Codegen
{
    internal enum PrereqStatus { Ok, Warning, Missing }

    internal sealed class PrereqResult
    {
        public PrereqResult(string name, PrereqStatus status, string detail, string fix)
        {
            Name = name;
            Status = status;
            Detail = detail ?? "";
            Fix = fix ?? "";
        }

        public string Name { get; }
        public PrereqStatus Status { get; }
        public string Detail { get; }
        /// <summary>What to do when the status is not Ok ("" when there is nothing to do).</summary>
        public string Fix { get; }
    }

    /// <summary>Checks the tools a ReXGlue SDK 0.12 project needs on Windows: Visual Studio with the C++ workload,
    /// Clang 20 or newer, CMake 3.25 or newer, Ninja, git, rexglue, and an SDK install CMake can find.
    /// The requirements come from the SDK's getting-started.md and its project template (cmake_presets.inja).
    /// Run it off the UI thread: it starts a few tools and waits for each.</summary>
    internal static class PrerequisiteCheck
    {
        public static readonly Version MinClang = new Version(20, 0);
        public static readonly Version MinCMake = new Version(3, 25);
        public static readonly Version MinRexglue = new Version(0, 12);

        private const string VsInstallHint =
            "Install Visual Studio 2026 with the \"Desktop development with C++\" workload, and under Optional select " +
            "\"C++ Clang Compiler for Windows\".";

        public static List<PrereqResult> Run(string rexglueExe)
        {
            var results = new List<PrereqResult>();
            string vs = FindVisualStudio();

            // Visual Studio with the C++ tools
            if (vs.Length > 0)
            {
                string name = RunVswhere("-latest -prerelease -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property displayName");
                results.Add(new PrereqResult("Visual Studio", PrereqStatus.Ok, (name.Length > 0 ? name + " at " : "") + vs, ""));
            }
            else if (RunVswhere("-latest -prerelease -products * -property installationPath").Length > 0)
                results.Add(new PrereqResult("Visual Studio", PrereqStatus.Missing, "found, but without the C++ tools",
                    "In the Visual Studio Installer, add the \"Desktop development with C++\" workload."));
            else
                results.Add(new PrereqResult("Visual Studio", PrereqStatus.Missing, "not found", VsInstallHint));

            // Clang (the presets set CMAKE_CXX_COMPILER to clang++, which the VS developer shell puts on PATH)
            string clang = vs.Length > 0 ? Path.Combine(vs, "VC", "Tools", "Llvm", "x64", "bin", "clang.exe") : "";
            if (clang.Length == 0 || !File.Exists(clang)) clang = FindOnPath("clang.exe");
            results.Add(CheckVersion("Clang", clang, "--version", MinClang, VsInstallHint,
                "Update Visual Studio (its Clang component), or install LLVM 20 or newer."));

            // CMake: the developer shell uses the copy bundled with Visual Studio
            string cmake = BundledWithVs(vs, "CMake", "CMake", "bin", "cmake.exe");
            if (cmake.Length == 0) cmake = FindOnPath("cmake.exe");
            results.Add(CheckVersion("CMake", cmake, "--version", MinCMake,
                "Install CMake 3.25 or newer, or the \"C++ CMake tools for Windows\" component of Visual Studio.",
                "Install CMake 3.25 or newer."));

            // Ninja: the presets use the Ninja Multi-Config generator
            string ninja = BundledWithVs(vs, "CMake", "Ninja", "ninja.exe");
            if (ninja.Length == 0) ninja = FindOnPath("ninja.exe");
            results.Add(CheckVersion("Ninja", ninja, "--version", new Version(0, 0),
                "Install Ninja, or the \"C++ CMake tools for Windows\" component of Visual Studio.", ""));

            // git: only needed to clone or update the SDK
            string git = FindOnPath("git.exe");
            results.Add(git.Length > 0
                ? new PrereqResult("git", PrereqStatus.Ok, FirstLine(RunTool(git, "--version")), "")
                : new PrereqResult("git", PrereqStatus.Warning, "not found",
                    "Install Git for Windows to clone the SDK with its submodules (git clone --recursive)."));

            // rexglue
            if (!string.IsNullOrWhiteSpace(rexglueExe) && File.Exists(rexglueExe))
            {
                string text = FirstLine(RunTool(rexglueExe, "--version"));
                Version v = ParseVersion(text);
                bool old = v.Major == 0 && v.Minor > 0 && v < MinRexglue;
                results.Add(new PrereqResult("rexglue", old ? PrereqStatus.Warning : PrereqStatus.Ok,
                    (text.Length > 0 ? text : "version unknown") + " at " + rexglueExe,
                    old ? "This tool is made for SDK 0.12 or newer. Older SDKs use other init flags and manifest tables; " +
                          "update and install the SDK again." : ""));
            }
            else
                results.Add(new PrereqResult("rexglue", PrereqStatus.Missing, "not found",
                    "Build and install the SDK (cmake --preset win-amd64, then cmake --build out/build/win-amd64 --target install), " +
                    "then add <sdk>\\out\\install\\win-amd64\\bin to PATH or use SDK Setup."));

            // An SDK install CMake can find (the install registers it in the CMake user package registry)
            var prefixes = RegisteredSdkPrefixes();
            string prefixEnv = Environment.GetEnvironmentVariable("CMAKE_PREFIX_PATH") ??
                               Environment.GetEnvironmentVariable("CMAKE_PREFIX_PATH", EnvironmentVariableTarget.User) ?? "";
            if (prefixes.Count > 0)
                results.Add(new PrereqResult("SDK for CMake", PrereqStatus.Ok, "registered: " + string.Join("; ", prefixes), ""));
            else if (prefixEnv.Length > 0)
                results.Add(new PrereqResult("SDK for CMake", PrereqStatus.Ok, "CMAKE_PREFIX_PATH = " + prefixEnv, ""));
            else if (RegisteredSdkPrefixes(false).Count > 0)
                results.Add(new PrereqResult("SDK for CMake", PrereqStatus.Warning,
                    "registered at " + string.Join("; ", RegisteredSdkPrefixes(false)) + ", but that folder no longer exists",
                    "The SDK was moved or deleted after it was installed. Install it again from where it is now " +
                    "(the install step updates the registration), or set CMAKE_PREFIX_PATH to the SDK install folder."));
            else
                results.Add(new PrereqResult("SDK for CMake", PrereqStatus.Warning, "no registered install and no CMAKE_PREFIX_PATH",
                    "Projects won't find the SDK at configure. Install the SDK (its install step registers it for CMake), " +
                    "or set CMAKE_PREFIX_PATH to the SDK install folder."));

            return results;
        }

        /// <summary>Output lines for a log: "[ OK ] name: detail", with a "fix:" line under each problem.</summary>
        public static List<string> Format(IEnumerable<PrereqResult> results)
        {
            var lines = new List<string>();
            foreach (PrereqResult r in results)
            {
                string tag = r.Status == PrereqStatus.Ok ? "[ OK ]" : r.Status == PrereqStatus.Warning ? "[warning]" : "[ERR]";
                lines.Add(tag + " " + r.Name + ": " + r.Detail);
                if (r.Status != PrereqStatus.Ok && r.Fix.Length > 0) lines.Add("        fix: " + r.Fix);
            }
            return lines;
        }

        /// <summary>The newest Visual Studio with the C++ tools, or "".</summary>
        public static string FindVisualStudio() =>
            FirstLine(RunVswhere("-latest -prerelease -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath"));

        /// <summary>VsDevCmd.bat of that Visual Studio, or "".</summary>
        public static string FindVsDevCmd(string vsPath)
        {
            if (string.IsNullOrWhiteSpace(vsPath)) return "";
            string bat = Path.Combine(vsPath, "Common7", "Tools", "VsDevCmd.bat");
            return File.Exists(bat) ? bat : "";
        }

        private static string RunVswhere(string args)
        {
            string pf86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
            string vswhere = Path.Combine(pf86, "Microsoft Visual Studio", "Installer", "vswhere.exe");
            return File.Exists(vswhere) ? RunTool(vswhere, args) : "";
        }

        private static string BundledWithVs(string vs, params string[] parts)
        {
            if (vs.Length == 0) return "";
            var all = new List<string> { vs, "Common7", "IDE", "CommonExtensions", "Microsoft" };
            all.AddRange(parts);
            string path = Path.Combine(all.ToArray());
            return File.Exists(path) ? path : "";
        }

        private static PrereqResult CheckVersion(string name, string exe, string args, Version min, string missingFix, string oldFix)
        {
            if (exe.Length == 0)
                return new PrereqResult(name, PrereqStatus.Missing, "not found", missingFix);
            string text = FirstLine(RunTool(exe, args));
            Version v = ParseVersion(text);
            string detail = (text.Length > 0 ? text : "version unknown") + " at " + exe;
            if (min.Major > 0 && v.Major > 0 && v < min)
                return new PrereqResult(name, PrereqStatus.Missing, detail + " (needs " + min.Major + "." + min.Minor + " or newer)", oldFix);
            return new PrereqResult(name, PrereqStatus.Ok, detail, "");
        }

        /// <summary>The first version number in the text (major.minor[.build]), or 0.0.</summary>
        public static Version ParseVersion(string text)
        {
            Match m = Regex.Match(text ?? "", @"(\d+)\.(\d+)(?:\.(\d+))?");
            if (!m.Success) return new Version(0, 0);
            int major = int.Parse(m.Groups[1].Value), minor = int.Parse(m.Groups[2].Value);
            return m.Groups[3].Success ? new Version(major, minor, int.Parse(m.Groups[3].Value)) : new Version(major, minor);
        }

        /// <summary>Full path of the file in a PATH folder (this process, then the user and machine PATH), or "".</summary>
        public static string FindOnPath(string fileName)
        {
            foreach (string path in new[]
                     {
                         Environment.GetEnvironmentVariable("PATH") ?? "",
                         Environment.GetEnvironmentVariable("PATH", EnvironmentVariableTarget.User) ?? "",
                         Environment.GetEnvironmentVariable("PATH", EnvironmentVariableTarget.Machine) ?? ""
                     })
            {
                foreach (string dir in path.Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries))
                {
                    try
                    {
                        string full = Path.Combine(Environment.ExpandEnvironmentVariables(dir.Trim().Trim('"')), fileName);
                        if (File.Exists(full)) return full;
                    }
                    catch { }
                }
            }
            return "";
        }

        /// <summary>Install prefixes of the SDK in the CMake user package registry
        /// (HKCU\Software\Kitware\CMake\Packages\rexglue) whose folders exist, or with existingOnly
        /// false, those whose folders are gone (CMake skips those).</summary>
        public static List<string> RegisteredSdkPrefixes(bool existingOnly = true)
        {
            var result = new List<string>();
            try
            {
                using (var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Kitware\CMake\Packages\rexglue"))
                {
                    if (key == null) return result;
                    foreach (string name in key.GetValueNames())
                    {
                        string s = (key.GetValue(name) as string ?? "").Trim();
                        if (s.Length > 0 && Directory.Exists(s) == existingOnly && !result.Contains(s)) result.Add(s);
                    }
                }
            }
            catch { }
            return result;
        }

        /// <summary>Runs a tool and returns its output (stdout, then stderr), or "" if it can't start or
        /// doesn't finish within the timeout.</summary>
        public static string RunTool(string exe, string args, int timeoutMs = 10000)
        {
            try
            {
                var psi = new ProcessStartInfo(exe, args)
                {
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true,
                    StandardOutputEncoding = Encoding.UTF8,
                    StandardErrorEncoding = Encoding.UTF8
                };
                var text = new StringBuilder();
                using (var proc = new Process { StartInfo = psi })
                {
                    // Event reading keeps a full stderr pipe from blocking stdout (and the reverse).
                    DataReceivedEventHandler collect = (s, e) => { if (e.Data != null) lock (text) text.AppendLine(e.Data); };
                    proc.OutputDataReceived += collect;
                    proc.ErrorDataReceived += collect;
                    if (!proc.Start()) return "";
                    proc.BeginOutputReadLine();
                    proc.BeginErrorReadLine();
                    if (!proc.WaitForExit(timeoutMs))
                    {
                        try { proc.Kill(); } catch { }
                        return "";
                    }
                    proc.WaitForExit(); // returns once both streams have been read to the end
                    lock (text) return text.ToString().Trim();
                }
            }
            catch { return ""; }
        }

        private static string FirstLine(string text)
        {
            foreach (string line in (text ?? "").Replace("\r", "").Split('\n'))
                if (line.Trim().Length > 0) return line.Trim();
            return "";
        }
    }
}
