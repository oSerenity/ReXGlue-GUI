using System;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace ReXGlue_REVS
{
    public partial class InitProjectDialog : Window
    {
        private static readonly Brush HintBrush = new SolidColorBrush(Color.FromRgb(0x55, 0x55, 0x55));
        private static readonly Brush ErrorBrush = new SolidColorBrush(Color.FromRgb(0xE0, 0x6C, 0x6C));

        public InitProjectDialog()
        {
            InitializeComponent();
            textBoxRoot.TextChanged += (s, e) => UpdateFullPath();
            textBoxAppName.TextChanged += (s, e) => UpdateFullPath();
        }

        /// <summary>After successful init, the full project path (root + project name).</summary>
        public string CreatedProjectPath { get; private set; }

        /// <summary>Project name as passed to rexglue init (the manifest is &lt;name&gt;_manifest.toml).</summary>
        public string CreatedAppName { get; private set; }

        private static string NormalizePath(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return "";
            return path.Trim().Trim('"').TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }

        private void UpdateFullPath()
        {
            string root = NormalizePath(textBoxRoot.Text);
            string app = (textBoxAppName?.Text ?? "").Trim();
            bool nameOk = app.Length == 0 || InitTomlPath.IsValidProjectName(app);
            textNameHint.Foreground = nameOk ? HintBrush : ErrorBrush;
            textFullPath.Text = (!string.IsNullOrEmpty(root) && !string.IsNullOrEmpty(app))
                ? "Full path: " + Path.Combine(root, app)
                : "Full path: (fill in root and name above)";
        }

        private void Browse_Click(object sender, RoutedEventArgs e)
        {
            using (var dlg = new System.Windows.Forms.FolderBrowserDialog())
            {
                dlg.Description = "Select the root folder for the new project";
                dlg.SelectedPath = textBoxRoot.Text;
                if (dlg.ShowDialog() == System.Windows.Forms.DialogResult.OK)
                    textBoxRoot.Text = dlg.SelectedPath;
            }
        }

        private void BrowseXex_Click(object sender, RoutedEventArgs e)
        {
            var dlg = new Microsoft.Win32.OpenFileDialog
            {
                Title = "Select the game XEX",
                Filter = "Xbox 360 executable (*.xex)|*.xex|All files (*.*)|*.*",
                CheckFileExists = true
            };
            string cur = NormalizePath(textBoxXex.Text);
            if (!string.IsNullOrEmpty(cur) && Directory.Exists(Path.GetDirectoryName(cur) ?? ""))
                dlg.InitialDirectory = Path.GetDirectoryName(cur);
            if (dlg.ShowDialog(this) != true) return;
            textBoxXex.Text = dlg.FileName;
            if (string.IsNullOrWhiteSpace(textBoxAppName.Text))
            {
                string folder = Path.GetFileName(Path.GetDirectoryName(dlg.FileName) ?? "");
                string suggested = InitTomlPath.SuggestProjectName(folder);
                if (!string.IsNullOrEmpty(suggested)) textBoxAppName.Text = suggested;
            }
        }

        private void BrowseGameRoot_Click(object sender, RoutedEventArgs e)
        {
            using (var dlg = new System.Windows.Forms.FolderBrowserDialog())
            {
                dlg.Description = "Select the game root (the folder that holds the game files)";
                string cur = NormalizePath(textBoxGameRoot.Text);
                if (string.IsNullOrEmpty(cur))
                {
                    string xex = NormalizePath(textBoxXex.Text);
                    if (!string.IsNullOrEmpty(xex)) cur = Path.GetDirectoryName(xex);
                }
                dlg.SelectedPath = cur ?? "";
                if (dlg.ShowDialog() == System.Windows.Forms.DialogResult.OK)
                    textBoxGameRoot.Text = dlg.SelectedPath;
            }
        }

        private static bool SameDrive(string a, string b)
        {
            try
            {
                return string.Equals(Path.GetPathRoot(Path.GetFullPath(a)), Path.GetPathRoot(Path.GetFullPath(b)), StringComparison.OrdinalIgnoreCase);
            }
            catch { return true; }
        }

        private static bool IsInside(string file, string folder)
        {
            try
            {
                string f = Path.GetFullPath(file);
                string d = Path.GetFullPath(folder).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
                return f.StartsWith(d, StringComparison.OrdinalIgnoreCase);
            }
            catch { return true; }
        }

        private static void Warn(string text, string title) =>
            MessageBox.Show(text, title, MessageBoxButton.OK, MessageBoxImage.Warning);

        private async void Initialize_Click(object sender, RoutedEventArgs e)
        {
            string root = NormalizePath(textBoxRoot.Text);
            string app = (textBoxAppName?.Text ?? "").Trim();
            string xex = NormalizePath(textBoxXex.Text);
            string gameRoot = NormalizePath(textBoxGameRoot.Text);

            if (string.IsNullOrEmpty(root)) { Warn("Please select a valid Root Folder.", "Missing Root"); return; }
            if (!Directory.Exists(root)) { Warn("Root folder does not exist. Please select a valid folder.", "Invalid Root"); return; }
            if (string.IsNullOrEmpty(app)) { Warn("Please enter a Project Name.", "Missing Name"); return; }
            if (!InitTomlPath.IsValidProjectName(app))
            {
                string suggested = InitTomlPath.SuggestProjectName(app);
                Warn("The project name must start with a letter and use only letters, digits and _."
                     + (string.IsNullOrEmpty(suggested) ? "" : "\nFor example: " + suggested), "Invalid Name");
                return;
            }
            if (string.IsNullOrEmpty(xex) || !File.Exists(xex)) { Warn("Please select the game XEX (rexglue init needs it).", "Missing XEX"); return; }
            if (!string.IsNullOrEmpty(gameRoot))
            {
                if (!Directory.Exists(gameRoot)) { Warn("Game root does not exist.", "Invalid Game Root"); return; }
                if (!IsInside(xex, gameRoot)) { Warn("The XEX must be inside the game root.", "Invalid Game Root"); return; }
            }
            string effectiveGameRoot = string.IsNullOrEmpty(gameRoot) ? Path.GetDirectoryName(Path.GetFullPath(xex)) : gameRoot;
            if (!SameDrive(effectiveGameRoot, root))
            {
                Warn("The game files and the project must be on the same drive: the manifest stores the game root as a path relative to the project.", "Different Drives");
                return;
            }

            string fullPath = Path.Combine(root, app);
            var btn = (Button)sender;
            btn.IsEnabled = false;
            try
            {
                bool ok = await RexglueRunner.RunInitAsync(root, app, xex, string.IsNullOrEmpty(gameRoot) ? null : gameRoot, checkScanDll.IsChecked == true);
                if (ok)
                {
                    CreatedProjectPath = fullPath;
                    CreatedAppName = app;
                    MessageBox.Show("Project initialized at:\n" + fullPath, "Initialize Project", MessageBoxButton.OK, MessageBoxImage.Information);
                    DialogResult = true;
                    Close();
                }
                else
                    Warn("rexglue init exited with a non-zero code.\nCheck the ReXGlue tool Output.", "Initialize Project");
            }
            finally
            {
                btn.IsEnabled = true;
            }
        }
    }
}
