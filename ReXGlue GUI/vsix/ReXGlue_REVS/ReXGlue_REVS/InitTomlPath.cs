using System;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace ReXGlue_REVS
{
    internal static class InitTomlPath
    {
        private static readonly Regex RxProjectName = new Regex("^[A-Za-z][A-Za-z0-9_]*$", RegexOptions.Compiled);

        /// <summary>rexglue init (SDK 0.12+) accepts a name that starts with a letter and has only letters, digits and _.</summary>
        public static bool IsValidProjectName(string name) => !string.IsNullOrEmpty(name) && RxProjectName.IsMatch(name);

        /// <summary>Turn free text into a valid project name: spaces and dashes become _, other characters are dropped.</summary>
        public static string SuggestProjectName(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return "";
            var chars = text.Trim().Select(c => c == ' ' || c == '-' || c == '.' ? '_' : c)
                .Where(c => (c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') || c == '_')
                .ToArray();
            string s = new string(chars).Trim('_');
            while (s.Length > 0 && !char.IsLetter(s[0])) s = s.Substring(1);
            return s;
        }

        /// <summary>Pick the manifest after init: &lt;name&gt;_manifest.toml, else the only *_manifest.toml,
        /// else an old *_config.toml / rexglue.toml (pre-0.12 projects).</summary>
        public static string ResolveAfterInit(string projectRoot, string projectName)
        {
            if (string.IsNullOrWhiteSpace(projectRoot) || !Directory.Exists(projectRoot)) return null;
            string name = (projectName ?? "").Trim();
            string primary = string.IsNullOrEmpty(name) ? null : Path.Combine(projectRoot, name + "_manifest.toml");
            if (primary != null && File.Exists(primary)) return primary;
            try
            {
                var manifests = Directory.GetFiles(projectRoot, "*_manifest.toml", SearchOption.TopDirectoryOnly);
                if (manifests.Length > 0)
                    return manifests.OrderBy(f => f, StringComparer.OrdinalIgnoreCase).First();
                var configs = Directory.GetFiles(projectRoot, "*_config.toml", SearchOption.TopDirectoryOnly);
                if (configs.Length > 0)
                    return configs.OrderBy(f => f, StringComparer.OrdinalIgnoreCase).First();
                string legacy = Path.Combine(projectRoot, "rexglue.toml");
                if (File.Exists(legacy)) return legacy;
            }
            catch { }
            return primary ?? Path.Combine(projectRoot, "app_manifest.toml");
        }
    }
}
