# ReXGlue GUI

I made a Windows app and a Visual Studio extension for the [ReXGlue SDK](https://github.com/rexglue/rexglue-sdk) (0.12 and newer). They take care of the repetitive parts of recompiling an Xbox 360 title: setting up the project, editing the manifest, running codegen until it's clean, and building and starting the game.

## Download

Both are on the [Releases](https://github.com/oSerenity/ReXGlue-GUI/releases) page:

- **ReXGlue-GUI-&lt;version&gt;-win-x64.zip** is the app. Unzip it and run `ReXGlue_GUI.exe`. It needs the [.NET 10 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/10.0); if the runtime is missing, Windows asks you to install it the first time you start the app.
- **ReXGlue_REVS.vsix** is the Visual Studio extension. Close Visual Studio, then double-click the file to install it.

## The app

- **New Project** runs `rexglue init` with the project name, the XEX, the game folder and `--scan-dll`. It checks the name rules and the same-drive rule first, and writes `.vs/launch.vs.json` so Visual Studio can start the game with the right arguments.
- **Code Generation** has a manifest editor with starter and custom templates, find and replace, backups, a `[shim]` writer and the setjmp/longjmp keys. **Recent ▾** reopens the manifests you used recently.
- **Run Code Generation** runs `rexglue codegen` with `--force` and `--log-level` as options.
- **Fix Loop: Codegen Until Clean** runs codegen, adds each branch or call target that codegen found in no function to `[entrypoint.functions]`, and runs again until codegen is clean or there is nothing more to add. It lists the errors it can't fix that way.
- **Build & Run (Debug)** saves the manifest, builds the project with its CMake presets in a Visual Studio developer environment (the build runs codegen first), then starts the game with `--title.game_root`. It reads the game folder from `.vs/launch.vs.json`, or asks once and remembers it. Hold Shift to pick a different folder.
- **✓** checks Visual Studio, Clang 20+, CMake 3.25+, Ninja, git, rexglue and whether CMake can find the SDK install, and prints a fix for each problem.
- When codegen or the build prints a known SDK error (Clang missing or too old, the SDK not found, a missing game root, a renamed manifest table, overlapping boundaries and others), a `[hint]` line under it says what to do.
- **Address Parser** turns pasted addresses into manifest entries and removes duplicates.

## The Visual Studio extension

It opens from **Tools → ReXGlue** and has project setup, codegen, the fix loop, the prerequisite check and the error hints. It can also read `ctx.ctr.u32` at a breakpoint, add that address to the manifest, run codegen, rebuild and continue debugging, either once or in a loop. Its own README is [README_ReXGlue.md](ReXGlue%20GUI/vsix/ReXGlue_REVS/ReXGlue_REVS/README_ReXGlue.md).

## Requirements

- Windows 10 or 11, x64.
- Visual Studio 2022 or 2026 with the C++ desktop workload and the Clang compiler component.
- The ReXGlue SDK 0.12 or newer, built and installed. The install registers the SDK so CMake can find it; the **✓** check shows whether it did.

## Building from source

- App: `dotnet build "ReXGlue GUI/ReXGlue_GUI.csproj"`, using the .NET 10 SDK.
- Extension: open `ReXGlue GUI/vsix/ReXGlue_REVS/ReXGlue_REVS.slnx` in Visual Studio with the Visual Studio extension development workload, then build it.
