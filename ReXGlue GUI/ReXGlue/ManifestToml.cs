using System.IO;
using System.Text.RegularExpressions;

namespace ReXGlue_GUI
{
    /// <summary>
    /// Layout rules for ReXGlue SDK 0.12+ manifests (&lt;name&gt;_manifest.toml), with a fallback for old *_config.toml files.
    /// A manifest has [project] and [entrypoint]; functions go in [entrypoint.functions] and setjmp/longjmp_address in [entrypoint].
    /// A top-level [functions] still works in 0.12 (shared layer), so old files keep working.
    /// </summary>
    internal static class ManifestToml
    {
        public const string EntrypointHeader = "[entrypoint]";
        public const string EntrypointFunctionsHeader = "[entrypoint.functions]";
        public const string LegacyFunctionsHeader = "[functions]";
        public const string ShimHeader = "[shim]";
        public const string LegacyRexcrtHeader = "[rexcrt]";

        private static readonly Regex RxProjectName = new("^[A-Za-z][A-Za-z0-9_]*$", RegexOptions.Compiled);

        /// <summary>rexglue init accepts a name that starts with a letter and has only letters, digits and _.</summary>
        public static bool IsValidProjectName(string? name) => !string.IsNullOrEmpty(name) && RxProjectName.IsMatch(name);

        /// <summary>Turn free text into a valid project name: spaces, dashes and dots become _, other characters are dropped.</summary>
        public static string SuggestProjectName(string? text)
        {
            if (string.IsNullOrWhiteSpace(text)) return string.Empty;
            var chars = text.Trim().Select(c => c is ' ' or '-' or '.' ? '_' : c)
                .Where(c => c is (>= 'A' and <= 'Z') or (>= 'a' and <= 'z') or (>= '0' and <= '9') or '_')
                .ToArray();
            string s = new string(chars).Trim('_');
            while (s.Length > 0 && !char.IsLetter(s[0])) s = s[1..];
            return s;
        }

        /// <summary>The manifest init wrote: &lt;name&gt;_manifest.toml, else the first *_manifest.toml, else an old *_config.toml.</summary>
        public static string? FindManifest(string projectRoot, string? projectName)
        {
            if (string.IsNullOrWhiteSpace(projectRoot) || !Directory.Exists(projectRoot)) return null;
            if (!string.IsNullOrWhiteSpace(projectName))
            {
                string primary = Path.Combine(projectRoot, projectName.Trim() + "_manifest.toml");
                if (File.Exists(primary)) return primary;
            }
            try
            {
                return Directory.GetFiles(projectRoot, "*_manifest.toml").OrderBy(f => f, StringComparer.OrdinalIgnoreCase).FirstOrDefault()
                    ?? Directory.GetFiles(projectRoot, "*_config.toml").OrderBy(f => f, StringComparer.OrdinalIgnoreCase).FirstOrDefault();
            }
            catch { return null; }
        }

        private static string StripComment(string line)
        {
            string t = line.Trim();
            int hash = t.IndexOf('#');
            return (hash >= 0 ? t[..hash] : t).Trim();
        }

        private static bool IsHeader(string line) => StripComment(line).StartsWith('[');

        /// <summary>Index of the line whose header is exactly <paramref name="header"/> (trailing comment allowed), or -1.</summary>
        public static int FindHeader(IReadOnlyList<string> lines, string header)
        {
            for (int i = 0; i < lines.Count; i++)
                if (string.Equals(StripComment(lines[i]), header, StringComparison.OrdinalIgnoreCase)) return i;
            return -1;
        }

        public static bool IsManifest(IReadOnlyList<string> lines) => FindHeader(lines, EntrypointHeader) >= 0;

        public static bool IsFunctionsHeader(string header) =>
            string.Equals(header, EntrypointFunctionsHeader, StringComparison.OrdinalIgnoreCase)
            || string.Equals(header, LegacyFunctionsHeader, StringComparison.OrdinalIgnoreCase);

        /// <summary>Header index of the functions table: [entrypoint.functions] first, then [functions]; -1 if neither.</summary>
        public static int FindFunctionsHeader(IReadOnlyList<string> lines)
        {
            int i = FindHeader(lines, EntrypointFunctionsHeader);
            return i >= 0 ? i : FindHeader(lines, LegacyFunctionsHeader);
        }

        /// <summary>Index just after the last non-blank line of the table that starts at headerIdx.</summary>
        private static int EndOfTableBody(IReadOnlyList<string> lines, int headerIdx)
        {
            int last = headerIdx;
            for (int i = headerIdx + 1; i < lines.Count; i++)
            {
                if (IsHeader(lines[i])) break;
                if (!string.IsNullOrWhiteSpace(lines[i])) last = i;
            }
            return last + 1;
        }

        private static int IndexAfterLongjmp(IReadOnlyList<string> lines)
        {
            for (int i = 0; i < lines.Count; i++)
                if (lines[i].Trim().StartsWith("longjmp_address", StringComparison.OrdinalIgnoreCase)) return i + 1;
            return lines.Count;
        }

        /// <summary>Insert the functions table header and return its index (existing header index if present).
        /// Manifest: [entrypoint.functions] after the [entrypoint] keys. Old config: [functions] after longjmp_address, else at end.</summary>
        public static int EnsureFunctionsHeader(List<string> lines)
        {
            int existing = FindFunctionsHeader(lines);
            if (existing >= 0) return existing;
            int entry = FindHeader(lines, EntrypointHeader);
            int at = entry >= 0 ? EndOfTableBody(lines, entry) : IndexAfterLongjmp(lines);
            string header = entry >= 0 ? EntrypointFunctionsHeader : LegacyFunctionsHeader;
            lines.Insert(at, string.Empty);
            lines.Insert(at + 1, header);
            return at + 1;
        }

        /// <summary>Where new setjmp/longjmp_address keys go: end of the [entrypoint] keys in a manifest,
        /// else before the functions table, else at the end of the file.</summary>
        public static int SetjmpInsertIndex(IReadOnlyList<string> lines)
        {
            int entry = FindHeader(lines, EntrypointHeader);
            if (entry >= 0) return EndOfTableBody(lines, entry);
            int func = FindFunctionsHeader(lines);
            return func >= 0 ? func : lines.Count;
        }
    }
}
