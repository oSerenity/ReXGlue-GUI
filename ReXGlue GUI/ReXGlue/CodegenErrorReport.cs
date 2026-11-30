using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

// Shared by the WPF app and the VS extension (linked into ReXGlue_REVS.csproj), so keep it C# 7.3 and null-clean.
namespace ReXGlue.Codegen
{
    /// <summary>A branch or call whose target codegen found in no function. Adding the target to
    /// [entrypoint.functions] usually fixes it.</summary>
    internal sealed class MissingFunction
    {
        public MissingFunction(uint target, uint site, string kind)
        {
            Target = target;
            Site = site;
            Kind = kind ?? "bl";
        }

        public uint Target { get; }
        public uint Site { get; }

        /// <summary>"bl" (call), "b" (branch), "bc" (conditional branch) or "call" (builder call).</summary>
        public string Kind { get; }

        /// <summary>The target of a bl is a function start. The target of a b can be inside a function.</summary>
        public bool IsCall => Kind == "bl" || Kind == "call";

        public string Hex => CodegenErrorReport.Hex(Target);

        /// <summary>The TOML comment written after the new entry.</summary>
        public string Comment => IsCall
            ? "# fix loop: " + Kind + " from " + CodegenErrorReport.Hex(Site)
            : "# fix loop: " + Kind + " from " + CodegenErrorReport.Hex(Site) + ", may be inside a function: check the start";
    }

    /// <summary>An error the loop can't fix by adding a function start.</summary>
    internal sealed class CodegenProblem
    {
        public CodegenProblem(uint target, uint site, string text)
        {
            Target = target;
            Site = site;
            Text = text ?? "";
        }

        public uint Target { get; }
        public uint Site { get; }
        public string Text { get; }
    }

    /// <summary>
    /// Reads the output of one `rexglue codegen` run (SDK 0.12):
    /// the "=== ANALYSIS ERRORS ===" report from validation, the "Unresolved ..." lines the code writer logs
    /// (it still exits 0 and puts REXCPU_FATAL in the generated code), and the "config ..." errors
    /// that stop codegen before analysis.
    /// </summary>
    internal sealed class CodegenErrorReport
    {
        // "  0x82001234 from 0x82000F00: bl 0x82001234 from 0x82000F00 has a target in no function"
        private static readonly Regex ReportEntry = new Regex(
            @"\b0x([0-9A-Fa-f]{8}) from 0x([0-9A-Fa-f]{8}): (.+)$", RegexOptions.Compiled);
        // "  0x82001234: <message>" (millicode entries without a referencing address)
        private static readonly Regex ReportEntryNoSite = new Regex(
            @"\b0x([0-9A-Fa-f]{8}): (.+)$", RegexOptions.Compiled);
        private static readonly Regex CategoryHeader = new Regex(
            @"\b(UnresolvedCall|Millicode) \(\d+\):\s*$", RegexOptions.Compiled);
        private static readonly Regex BranchKind = new Regex(@"^\s*(bl|b) 0x", RegexOptions.Compiled);
        private static readonly Regex TotalLine = new Regex(@"\bTotal: (\d+) errors\b", RegexOptions.Compiled);

        // Code writer (builder) lines.
        private static readonly Regex BuilderBranch = new Regex(
            @"\bUnresolved (bl|b) target 0x([0-9A-Fa-f]{8}) from 0x([0-9A-Fa-f]{8})", RegexOptions.Compiled);
        private static readonly Regex BuilderConditional = new Regex(
            @"\bUnresolved conditional branch to 0x([0-9A-Fa-f]{8}) from 0x([0-9A-Fa-f]{8})( \(no CallTarget\))?", RegexOptions.Compiled);
        private static readonly Regex BuilderFunction = new Regex(
            @"\bUnresolved function 0x([0-9A-Fa-f]{8}) from 0x([0-9A-Fa-f]{8})( \(no CallTarget in FunctionNode\))?", RegexOptions.Compiled);

        // Config errors (config.cpp), printed as "config <message>" before analysis runs.
        private static readonly Regex ConfigError = new Regex(
            @"\bconfig (Overlapping boundaries: .+|Duplicate function boundary: .+|Conflicting sizes at .+|.*\baddress 0x[0-9A-Fa-f]+ is not 4-byte aligned.*|include depth exceeds .+|cannot resolve path .+|circular include detected: .+|included file not found: .+|.*the \[rexcrt\] table was renamed.*)$",
            RegexOptions.Compiled);
        private static readonly Regex MissingField = new Regex(@"\bMissing required field: .+$", RegexOptions.Compiled);

        public CodegenErrorReport()
        {
            MissingFunctions = new List<MissingFunction>();
            ManualFixes = new List<CodegenProblem>();
            MillicodeErrors = new List<CodegenProblem>();
            ConfigErrors = new List<string>();
        }

        /// <summary>Targets in no function, one per target address.</summary>
        public List<MissingFunction> MissingFunctions { get; }

        /// <summary>Unresolved branches where codegen knows the target but has no call edge or call target for it.</summary>
        public List<CodegenProblem> ManualFixes { get; }

        /// <summary>Branches into a millicode run off its entries, and config functions at a millicode entry.</summary>
        public List<CodegenProblem> MillicodeErrors { get; }

        /// <summary>Manifest errors that stop codegen before analysis.</summary>
        public List<string> ConfigErrors { get; }

        /// <summary>The count from "Total: N errors", or -1 when the output has none.</summary>
        public int ReportedTotal { get; private set; } = -1;

        /// <summary>True when the output has "Validation failed".</summary>
        public bool ValidationFailed { get; private set; }

        public int ParsedErrorCount => MissingFunctions.Count + ManualFixes.Count + MillicodeErrors.Count + ConfigErrors.Count;

        public static string Hex(uint value) => "0x" + value.ToString("X8", CultureInfo.InvariantCulture);

        public static CodegenErrorReport Parse(IEnumerable<string> lines)
        {
            var report = new CodegenErrorReport();
            var missingSeen = new HashSet<uint>();
            var manualSeen = new HashSet<string>(StringComparer.Ordinal);
            var millicodeSeen = new HashSet<string>(StringComparer.Ordinal);
            var configSeen = new HashSet<string>(StringComparer.Ordinal);
            string category = "";

            foreach (string raw in lines ?? Enumerable.Empty<string>())
            {
                if (string.IsNullOrWhiteSpace(raw)) continue;
                string line = raw.TrimEnd();

                Match m = ConfigError.Match(line);
                if (m.Success)
                {
                    if (configSeen.Add(m.Groups[1].Value)) report.ConfigErrors.Add(m.Groups[1].Value);
                    continue;
                }
                m = MissingField.Match(line);
                if (m.Success)
                {
                    if (configSeen.Add(m.Value)) report.ConfigErrors.Add(m.Value);
                    continue;
                }

                if (line.Contains("=== ANALYSIS ERRORS ===")) { category = ""; continue; }
                m = CategoryHeader.Match(line);
                if (m.Success) { category = m.Groups[1].Value; continue; }
                m = TotalLine.Match(line);
                if (m.Success)
                {
                    int total;
                    if (int.TryParse(m.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out total))
                        report.ReportedTotal = total;
                    category = "";
                    continue;
                }
                if (line.Contains("Validation failed")) { report.ValidationFailed = true; continue; }

                m = BuilderBranch.Match(line);
                if (m.Success)
                {
                    report.AddMissing(ParseHex(m.Groups[2].Value), ParseHex(m.Groups[3].Value), m.Groups[1].Value, missingSeen);
                    continue;
                }
                m = BuilderConditional.Match(line);
                if (m.Success)
                {
                    uint target = ParseHex(m.Groups[1].Value), site = ParseHex(m.Groups[2].Value);
                    if (m.Groups[3].Success) report.AddManual(target, site, m.Value, manualSeen);
                    else report.AddMissing(target, site, "bc", missingSeen);
                    continue;
                }
                m = BuilderFunction.Match(line);
                if (m.Success)
                {
                    uint target = ParseHex(m.Groups[1].Value), site = ParseHex(m.Groups[2].Value);
                    if (m.Groups[3].Success) report.AddManual(target, site, m.Value, manualSeen);
                    else report.AddMissing(target, site, "call", missingSeen);
                    continue;
                }

                m = ReportEntry.Match(line);
                if (m.Success)
                {
                    uint target = ParseHex(m.Groups[1].Value), site = ParseHex(m.Groups[2].Value);
                    string message = m.Groups[3].Value.Trim();
                    if (category == "Millicode" || message.Contains("millicode run"))
                        report.AddProblem(report.MillicodeErrors, target, site, message, millicodeSeen);
                    else if (message.Contains("has a target in no function"))
                    {
                        Match k = BranchKind.Match(message);
                        report.AddMissing(target, site, k.Success ? k.Groups[1].Value : "bl", missingSeen);
                    }
                    else if (category == "UnresolvedCall" || message.Contains("CallEdge"))
                        report.AddManual(target, site, message, manualSeen);
                    // Anything else of this shape outside the report is a log line, not an error.
                    continue;
                }

                if (category == "Millicode")
                {
                    m = ReportEntryNoSite.Match(line);
                    if (m.Success)
                    {
                        uint target = ParseHex(m.Groups[1].Value);
                        string message = m.Groups[2].Value.Trim();
                        // Without a referencing address the message may not name the target; keep it visible.
                        if (message.IndexOf(Hex(target), StringComparison.OrdinalIgnoreCase) < 0) message = Hex(target) + ": " + message;
                        report.AddProblem(report.MillicodeErrors, target, 0, message, millicodeSeen);
                    }
                }
            }
            return report;
        }

        /// <summary>Reads the hex address keys ("0x82001234 = ...") from the lines of a functions table.</summary>
        public static HashSet<uint> ParseAddressKeys(IEnumerable<string> lines)
        {
            var keys = new HashSet<uint>();
            var keyRegex = new Regex(@"^\s*[""']?0x([0-9A-Fa-f]{1,8})[""']?\s*=");
            foreach (string line in lines ?? Enumerable.Empty<string>())
            {
                Match m = keyRegex.Match(line ?? "");
                if (m.Success) keys.Add(ParseHex(m.Groups[1].Value));
            }
            return keys;
        }

        /// <summary>The files named by a one-line includes = ["a.toml", "b.toml"], as written.</summary>
        public static List<string> ParseIncludes(IEnumerable<string> lines)
        {
            var result = new List<string>();
            var lineRegex = new Regex(@"^\s*includes\s*=\s*\[(.*)\]");
            var itemRegex = new Regex(@"""([^""]+)""|'([^']+)'");
            foreach (string line in lines ?? Enumerable.Empty<string>())
            {
                Match m = lineRegex.Match(line ?? "");
                if (!m.Success) continue;
                foreach (Match item in itemRegex.Matches(m.Groups[1].Value))
                    result.Add(item.Groups[1].Success ? item.Groups[1].Value : item.Groups[2].Value);
            }
            return result;
        }

        /// <summary>
        /// Address keys in every file the manifest includes, nested includes too (each resolved from the
        /// folder of the file that names it, as codegen does). Codegen loads includes first and lets a later
        /// entry override an earlier one, so a bare "0x... = {}" added to the manifest would replace an
        /// included entry and its size. The loop treats these keys as already listed.
        /// </summary>
        public static HashSet<uint> ReadIncludedAddressKeys(string manifestPath, IEnumerable<string> manifestLines)
        {
            var keys = new HashSet<uint>();
            var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (string.IsNullOrEmpty(manifestPath)) return keys;
            try { visited.Add(Path.GetFullPath(manifestPath)); } catch (Exception) { }
            AddIncludedKeys(Path.GetDirectoryName(manifestPath) ?? "", manifestLines, keys, visited, 0);
            return keys;
        }

        private static void AddIncludedKeys(string dir, IEnumerable<string> lines, HashSet<uint> keys, HashSet<string> visited, int depth)
        {
            if (depth > 8) return;
            foreach (string include in ParseIncludes(lines))
            {
                string path;
                string[] includeLines;
                try
                {
                    path = Path.GetFullPath(Path.IsPathRooted(include) ? include : Path.Combine(dir, include));
                    if (!visited.Add(path) || !File.Exists(path)) continue;
                    includeLines = File.ReadAllLines(path);
                }
                catch (Exception) { continue; }
                keys.UnionWith(ParseAddressKeys(includeLines));
                AddIncludedKeys(Path.GetDirectoryName(path) ?? "", includeLines, keys, visited, depth + 1);
            }
        }

        private static uint ParseHex(string hex)
        {
            uint v;
            return uint.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out v) ? v : 0;
        }

        private void AddMissing(uint target, uint site, string kind, HashSet<uint> seen)
        {
            if (target == 0 || !seen.Add(target)) return;
            MissingFunctions.Add(new MissingFunction(target, site, kind));
        }

        private void AddManual(uint target, uint site, string text, HashSet<string> seen)
        {
            AddProblem(ManualFixes, target, site, text, seen);
        }

        private void AddProblem(List<CodegenProblem> list, uint target, uint site, string text, HashSet<string> seen)
        {
            if (!seen.Add(Hex(target) + "|" + Hex(site))) return;
            list.Add(new CodegenProblem(target, site, text));
        }
    }

    internal enum FixLoopLevel { Info, Warning, Error, Success }

    internal sealed class FixLoopMessage
    {
        public FixLoopMessage(FixLoopLevel level, string text)
        {
            Level = level;
            Text = text ?? "";
        }

        public FixLoopLevel Level { get; }
        public string Text { get; }
    }

    /// <summary>What to do after one codegen run.</summary>
    internal sealed class FixLoopStep
    {
        public FixLoopStep()
        {
            ToAdd = new List<MissingFunction>();
            Messages = new List<FixLoopMessage>();
        }

        /// <summary>Function starts to add to [entrypoint.functions] before the next run.</summary>
        public List<MissingFunction> ToAdd { get; }
        public List<FixLoopMessage> Messages { get; }

        /// <summary>True when the loop is over (clean, or nothing more it can fix).</summary>
        public bool Stop { get; set; }

        /// <summary>True when codegen exited 0 with no error left.</summary>
        public bool Clean { get; set; }

        internal void Say(FixLoopLevel level, string text) { Messages.Add(new FixLoopMessage(level, text)); }
    }

    /// <summary>
    /// The codegen fix loop: run codegen (without --force), add every target in no function to
    /// [entrypoint.functions], run again, until codegen is clean or only errors it can't fix are left.
    /// The caller runs codegen and edits the manifest; this class decides and explains.
    /// </summary>
    internal sealed class CodegenFixLoop
    {
        public const int DefaultMaxRounds = 30;
        private const int MaxListed = 40;

        private readonly HashSet<uint> _added = new HashSet<uint>();
        private readonly List<MissingFunction> _addedBranchTargets = new List<MissingFunction>();

        public CodegenFixLoop(int maxRounds = DefaultMaxRounds)
        {
            MaxRounds = maxRounds < 1 ? 1 : maxRounds;
        }

        public int MaxRounds { get; }

        /// <summary>Codegen runs so far.</summary>
        public int Round { get; private set; }

        public int TotalAdded => _added.Count;

        /// <summary>
        /// Call after each codegen run. existingKeys are the addresses already in [entrypoint.functions].
        /// When the result has ToAdd entries and Stop is false, add them, save, and run codegen again.
        /// </summary>
        public FixLoopStep Next(int exitCode, CodegenErrorReport report, ICollection<uint> existingKeys)
        {
            Round++;
            var step = new FixLoopStep();
            var stuck = new List<MissingFunction>();
            foreach (MissingFunction m in report.MissingFunctions)
            {
                if (existingKeys.Contains(m.Target) || _added.Contains(m.Target)) stuck.Add(m);
                else step.ToAdd.Add(m);
            }

            if (step.ToAdd.Count > 0)
            {
                foreach (MissingFunction m in step.ToAdd)
                {
                    _added.Add(m.Target);
                    if (!m.IsCall) _addedBranchTargets.Add(m);
                }
                step.Say(FixLoopLevel.Info, string.Format(CultureInfo.InvariantCulture,
                    "Run {0}: adding {1} function start(s) to [entrypoint.functions]: {2}",
                    Round, step.ToAdd.Count, JoinLimited(step.ToAdd.Select(m => m.Hex), 12)));

                // The caller still saves ToAdd, so the next click starts with them in the manifest.
                if (Round >= MaxRounds)
                {
                    step.Stop = true;
                    step.Say(FixLoopLevel.Warning, string.Format(CultureInfo.InvariantCulture,
                        "Stopped after {0} codegen runs. Each run found new missing functions, which is normal for a large game. The ones found so far are saved; click Fix Loop again to continue.",
                        MaxRounds));
                    AddSummary(step);
                }
                return step;
            }

            step.Stop = true;
            bool anyLeft = stuck.Count > 0 || report.ManualFixes.Count > 0 || report.MillicodeErrors.Count > 0 || report.ConfigErrors.Count > 0;
            if (exitCode == 0 && !anyLeft)
            {
                step.Clean = true;
                step.Say(FixLoopLevel.Success, Round == 1 && TotalAdded == 0
                    ? "Codegen is clean. Nothing to fix."
                    : string.Format(CultureInfo.InvariantCulture,
                        "Codegen is clean after {0} run(s). Added {1} function start(s) to [entrypoint.functions].", Round, TotalAdded));
                AddBranchTargetWarning(step);
                return step;
            }

            step.Say(FixLoopLevel.Error, exitCode != 0
                ? string.Format(CultureInfo.InvariantCulture, "Codegen still fails (exit code {0}) after {1} run(s). The loop can't fix what is left:", exitCode, Round)
                : "Codegen finished, but the generated code calls REXCPU_FATAL at these places. The loop can't fix them:");

            foreach (string c in report.ConfigErrors.Take(MaxListed))
                step.Say(FixLoopLevel.Error, "  " + ExplainConfig(c));
            More(step, report.ConfigErrors.Count);

            foreach (MissingFunction m in stuck.Take(MaxListed))
                step.Say(FixLoopLevel.Error, string.Format(CultureInfo.InvariantCulture,
                    "  {0} ({1} from {2}) is already listed in the manifest or a file it includes, but codegen still finds it in no function. Look for a \"config\" line about it in the Output (a skipped entry), and check in a disassembler that it is code and not data.",
                    m.Hex, m.Kind, CodegenErrorReport.Hex(m.Site)));
            More(step, stuck.Count);

            foreach (CodegenProblem p in report.ManualFixes.Take(MaxListed))
                step.Say(FixLoopLevel.Error, "  " + p.Text + ": codegen knows the target but has no call edge for this branch, so a new function start won't help. Check the entry for "
                    + CodegenErrorReport.Hex(p.Target) + " and the size of the function around " + CodegenErrorReport.Hex(p.Site) + ".");
            More(step, report.ManualFixes.Count);

            foreach (CodegenProblem p in report.MillicodeErrors.Take(MaxListed))
                step.Say(FixLoopLevel.Error, "  " + p.Text + ": millicode is the compiler's register save and restore helpers. A branch into the middle of one, or a function entry on one, usually means a wrong function start or size nearby. See \"Restore Exits\" in the SDK's codegen docs.");
            More(step, report.MillicodeErrors.Count);

            if (!anyLeft)
            {
                if (report.ReportedTotal > report.ParsedErrorCount)
                    step.Say(FixLoopLevel.Error, string.Format(CultureInfo.InvariantCulture,
                        "  Codegen reported {0} error(s) but the loop could read only {1}. The SDK may print a new format; read the Output above.",
                        report.ReportedTotal, report.ParsedErrorCount));
                else
                    step.Say(FixLoopLevel.Error, string.Format(CultureInfo.InvariantCulture,
                        "  Codegen exited with code {0} and printed no error the loop knows. Read the Output above for the cause.", exitCode));
            }

            AddSummary(step);
            return step;
        }

        private void AddSummary(FixLoopStep step)
        {
            if (TotalAdded > 0)
                step.Say(FixLoopLevel.Info, string.Format(CultureInfo.InvariantCulture,
                    "Added {0} function start(s) in this loop. They stay in the manifest, marked \"# fix loop\".", TotalAdded));
            AddBranchTargetWarning(step);
        }

        private void AddBranchTargetWarning(FixLoopStep step)
        {
            if (_addedBranchTargets.Count == 0) return;
            step.Say(FixLoopLevel.Warning, string.Format(CultureInfo.InvariantCulture,
                "{0} of them came from a b or conditional branch, whose target can be inside a function. Check their starts in a disassembler: {1}",
                _addedBranchTargets.Count, JoinLimited(_addedBranchTargets.Select(m => m.Hex), 20)));
        }

        private static string ExplainConfig(string error)
        {
            if (error.StartsWith("Overlapping boundaries", StringComparison.Ordinal))
                return error + ": two entries in [entrypoint.functions] cover the same bytes. Fix the size or end of one of them, remove one, or mark a piece of another function with parent.";
            if (error.StartsWith("Duplicate function boundary", StringComparison.Ordinal))
                return error + ": the same function is listed twice. Remove one entry.";
            if (error.StartsWith("Conflicting sizes", StringComparison.Ordinal))
                return error + ": the same address has two different sizes. Keep the right one.";
            if (error.Contains("not 4-byte aligned"))
                return error + ": PowerPC instructions are 4 bytes, so every address must end in 0, 4, 8 or C. Fix the address.";
            if (error.Contains("[rexcrt]"))
                return error + ": rename [rexcrt] to [shim].";
            return error + ": fix the manifest, then run the loop again.";
        }

        private static void More(FixLoopStep step, int count)
        {
            if (count > MaxListed)
                step.Say(FixLoopLevel.Error, string.Format(CultureInfo.InvariantCulture, "  ... and {0} more like these (see the Output).", count - MaxListed));
        }

        private static string JoinLimited(IEnumerable<string> items, int max)
        {
            var list = items.ToList();
            string s = string.Join(", ", list.Take(max));
            return list.Count > max ? s + string.Format(CultureInfo.InvariantCulture, " and {0} more", list.Count - max) : s;
        }
    }
}
