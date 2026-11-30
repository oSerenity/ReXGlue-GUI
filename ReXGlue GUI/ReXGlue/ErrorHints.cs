using System;
using System.Collections.Generic;

// Shared by the WPF app and the VS extension (linked into ReXGlue_REVS.csproj), so keep it C# 7.3 and null-clean.
namespace ReXGlue.Codegen
{
    /// <summary>A known SDK 0.12 message and what to do about it. The messages and fixes come from the
    /// Troubleshooting table in the SDK's docs/site/pages/getting-started.md and from the SDK source.</summary>
    internal sealed class ErrorHint
    {
        public ErrorHint(string id, string match, string text)
        {
            Id = id;
            Match = match;
            Text = text;
        }

        public string Id { get; }
        /// <summary>Text the output line contains (compared ignoring case).</summary>
        public string Match { get; }
        public string Text { get; }
    }

    internal static class ErrorHints
    {
        public const string Prefix = "[hint] ";

        public static readonly IReadOnlyList<ErrorHint> All = new List<ErrorHint>
        {
            // CMakeLists.txt:109 of the SDK
            new ErrorHint("clang-required", "ReXGlue requires the Clang compiler",
                "CMake set up this build with a compiler other than Clang. Configure with the project's preset " +
                "(cmake --preset win-amd64), which selects Clang. If the build folder was configured with another " +
                "compiler, delete it (out\\build\\win-amd64) and configure again."),
            // CMakeLists.txt:116
            new ErrorHint("clang-version", "ReXGlue requires Clang 20 or newer",
                "Install Clang 20 or newer. On Windows, update Visual Studio and select \"C++ Clang Compiler for Windows\" " +
                "in the Visual Studio Installer. Check Prerequisites shows the Clang version it finds."),
            new ErrorHint("sdk-not-found", "Could not find a package configuration file provided by \"rexglue\"",
                "CMake can't find the ReXGlue SDK. Install the SDK again (cmake --build out/build/win-amd64 --target install " +
                "registers it for CMake), or set the CMAKE_PREFIX_PATH environment variable to the SDK install folder, " +
                "such as <sdk>\\out\\install\\win-amd64."),
            // src/app/title_app.cpp:120
            new ErrorHint("game-root", "--game_data_root was not provided",
                "Run the game with --title.game_root=<folder with the game files>. --game_data_root is the older name " +
                "of the same setting."),
            // src/app/app.cpp:483 and 487
            new ErrorHint("unknown-setting", "unknown setting '",
                "A setting on the command line has a name the SDK doesn't know. Check its spelling against the SDK's " +
                "Settings Reference (docs/site/pages/reference/cvars.md)."),
            // src/codegen/config.cpp:102
            new ErrorHint("rexcrt", "the [rexcrt] table was renamed",
                "SDK 0.12 renamed [rexcrt] to [shim]. Replace the [rexcrt] table in the manifest with the [shim] table " +
                "codegen printed above."),
            // cmake/rexglue_codegen.cmake:38
            new ErrorHint("old-project", "This project includes generated/rexglue.cmake",
                "This project was made with an SDK older than 0.12. Follow the numbered steps in the message: delete " +
                "generated/rexglue.cmake and generated/*/codegen.d, then make the CMakeLists.txt edit it shows."),
            // src/codegen/config.cpp:510
            new ErrorHint("file-path", "Missing required field: file_path",
                "The manifest has no file_path (the path to the game XEX). Load the manifest that rexglue init wrote, " +
                "not one of the files it includes."),
            // src/codegen/config.cpp:790
            new ErrorHint("overlap", "Overlapping boundaries:",
                "Two functions in the manifest overlap: the size (or end) given for the first address runs into the " +
                "second. Fix or remove that size. Fix Loop can't change sizes, so this one is yours to edit."),
        };

        /// <summary>The index in All of the hint whose message the line contains, or -1.
        /// (An index rather than null keeps this file clean under the WPF app's nullable checks.)</summary>
        public static int FindIndex(string line)
        {
            if (string.IsNullOrEmpty(line)) return -1;
            for (int i = 0; i < All.Count; i++)
                if (line.IndexOf(All[i].Match, StringComparison.OrdinalIgnoreCase) >= 0)
                    return i;
            return -1;
        }
    }

    /// <summary>Watches the lines of one run and gives each hint once. Thread-safe, since process output
    /// arrives on two threads.</summary>
    internal sealed class ErrorHintWatcher
    {
        private readonly HashSet<string> _shown = new HashSet<string>(StringComparer.Ordinal);

        /// <summary>The hint line to print after this line ("[hint] ..."), or "" when there is none or it was
        /// already given in this run.</summary>
        public string Check(string line)
        {
            int index = ErrorHints.FindIndex(line);
            if (index < 0) return "";
            ErrorHint hint = ErrorHints.All[index];
            lock (_shown)
                if (!_shown.Add(hint.Id)) return "";
            return ErrorHints.Prefix + hint.Text;
        }
    }
}
