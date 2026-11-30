using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using Microsoft.VisualStudio.Shell;
using ReXGlue.Codegen;

namespace ReXGlue_REVS
{
    public partial class ReXGlueControl : UserControl
    {
        private bool _updatingEditor;
        private bool _highlightPending;
        private bool _promptedForDebugAfterCodegen;
        /// <summary>Function addresses (normalized 0x…) just injected in this session; shown green in [functions].</summary>
        private readonly HashSet<string> _newlyHighlightedAddresses = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private static readonly Regex RxClipAddr = new Regex(@"(0x8[0-9a-fA-F]{7})\b", RegexOptions.Compiled);
        private static readonly Regex RxFunctionAddrLine = new Regex(@"^(\s*)(0[xX][0-9a-fA-F]+)(\s*)(=)(.*)$", RegexOptions.Compiled);

        // TOML editor colors (match desktop GUI / VS Code Dark+)
        private static readonly SolidColorBrush ColDefault = new SolidColorBrush(Color.FromRgb(0xD4, 0xD4, 0xD4));
        private static readonly SolidColorBrush ColComment = new SolidColorBrush(Color.FromRgb(0x6A, 0x99, 0x55));
        private static readonly SolidColorBrush ColSection = new SolidColorBrush(Color.FromRgb(0x56, 0x9C, 0xD6));
        private static readonly SolidColorBrush ColKey = new SolidColorBrush(Color.FromRgb(0x9C, 0xDC, 0xFE));
        private static readonly SolidColorBrush ColEquals = new SolidColorBrush(Color.FromRgb(0xD4, 0xD4, 0xD4));
        private static readonly SolidColorBrush ColHex = new SolidColorBrush(Color.FromRgb(0xB5, 0xCE, 0xA8));
        /// <summary>Newly injected [functions] address keys (same green as success output).</summary>
        private static readonly SolidColorBrush ColNewAddr = new SolidColorBrush(Color.FromRgb(0x4E, 0xC9, 0x4E));
        private static readonly SolidColorBrush ColString = new SolidColorBrush(Color.FromRgb(0xCE, 0x91, 0x78));
        private static readonly SolidColorBrush ColBool = new SolidColorBrush(Color.FromRgb(0x56, 0x9C, 0xD6));
        private static readonly SolidColorBrush ColNumber = new SolidColorBrush(Color.FromRgb(0xB5, 0xCE, 0xA8));
        private static readonly SolidColorBrush ColBrace = new SolidColorBrush(Color.FromRgb(0xFF, 0xD7, 0x00));
        private static readonly SolidColorBrush ColIdent = new SolidColorBrush(Color.FromRgb(0x9C, 0xDC, 0xFE));
        private static readonly Regex RxHex = new Regex(@"^(0[xX][0-9a-fA-F]+)(.*)$", RegexOptions.Compiled);
        private static readonly Regex RxHexChk = new Regex(@"^0[xX][0-9a-fA-F]+", RegexOptions.Compiled);
        private static readonly Regex RxNum = new Regex(@"^-?[0-9]+(\.[0-9]+)?$", RegexOptions.Compiled);
        private static readonly Thickness ZeroMargin = new Thickness(0);

        private static string TryExtractAddressFromClipboard()
        {
            try
            {
                if (!System.Windows.Clipboard.ContainsText()) return null;
                var m = RxClipAddr.Match(System.Windows.Clipboard.GetText());
                return m.Success ? m.Groups[1].Value : null;
            }
            catch { return null; }
        }

        private static int GetCaretLineIndex(string text, int selectionStart)
        {
            if (string.IsNullOrEmpty(text) || selectionStart <= 0) return 0;
            int line = 0;
            for (int i = 0; i < selectionStart && i < text.Length; i++)
                if (text[i] == '\n') line++;
            return line;
        }

        private string GetTomlEditorText()
        {
            if (richTextBoxToml?.Document == null) return "";
            return new TextRange(richTextBoxToml.Document.ContentStart, richTextBoxToml.Document.ContentEnd).Text;
        }

        private void SetTomlEditorText(string text, int? caretOffset = null)
        {
            if (richTextBoxToml?.Document == null) return;
            _updatingEditor = true;
            try
            {
                var lines = (text ?? "").Split(new[] { "\r\n", "\n" }, StringSplitOptions.None);
                int count = lines.Length;
                if (count > 0 && count == lines.Length && lines[count - 1].Length == 0) count--;
                if (count <= 0) count = 1;
                richTextBoxToml.Document.Blocks.Clear();
                for (int i = 0; i < count; i++)
                {
                    var para = new Paragraph(new Run(lines[i])) { Margin = ZeroMargin };
                    richTextBoxToml.Document.Blocks.Add(para);
                }
                // Do not call HighlightDocument() here: it returns immediately while _updatingEditor is true.
            }
            finally { _updatingEditor = false; }
            HighlightDocument();
            if (caretOffset.HasValue)
                SetCaretOffset(Math.Min(caretOffset.Value, GetTomlEditorText().Length));
        }

        private int GetCaretOffset()
        {
            if (richTextBoxToml?.Document == null) return 0;
            return richTextBoxToml.Document.ContentStart.GetOffsetToPosition(richTextBoxToml.CaretPosition);
        }

        private void SetCaretOffset(int offset)
        {
            if (richTextBoxToml?.Document == null || offset < 0) return;
            try
            {
                var pos = richTextBoxToml.Document.ContentStart.GetPositionAtOffset(offset, LogicalDirection.Forward);
                if (pos != null) richTextBoxToml.CaretPosition = pos;
            }
            catch { }
        }

        private int GetCaretLineIndexFromEditor()
        {
            if (richTextBoxToml?.Document == null) return 0;
            var caret = richTextBoxToml.CaretPosition;
            int line = 0;
            foreach (var block in richTextBoxToml.Document.Blocks)
            {
                if (block is Paragraph para && para.ContentStart.CompareTo(caret) <= 0 && para.ContentEnd.CompareTo(caret) >= 0)
                    return line;
                line++;
            }
            return Math.Max(0, line - 1);
        }

        private void RichTextBoxToml_TextChanged(object sender, TextChangedEventArgs e)
        {
            if (_updatingEditor || _highlightPending) return;
            _highlightPending = true;
            Dispatcher.BeginInvoke(new Action(() =>
            {
                _highlightPending = false;
                HighlightDocument();
            }), System.Windows.Threading.DispatcherPriority.Background);
        }

        private void HighlightDocument()
        {
            if (_updatingEditor || richTextBoxToml?.Document == null) return;
            _updatingEditor = true;
            try
            {
                string currentSection = "";
                foreach (var block in richTextBoxToml.Document.Blocks.ToList())
                {
                    if (!(block is Paragraph para)) continue;
                    string line = new TextRange(para.ContentStart, para.ContentEnd).Text;
                    string tsec = (line ?? "").Trim();
                    if (tsec.Length >= 2 && tsec[0] == '[' && tsec[tsec.Length - 1] == ']' && !tsec.StartsWith("#", StringComparison.Ordinal))
                        currentSection = tsec;
                    para.Inlines.Clear();
                    HighlightLine(para, line, currentSection);
                }
            }
            finally { _updatingEditor = false; }
        }

        private void HighlightLine(Paragraph para, string line, string currentSection)
        {
            if (line == null) line = "";
            if (line.Length == 0) { para.Inlines.Add(new Run("") { Foreground = ColDefault }); return; }
            string trimmed = line.TrimStart();
            if (trimmed.StartsWith("#")) { para.Inlines.Add(new Run(line) { Foreground = ColComment }); return; }
            if (trimmed.StartsWith("["))
            {
                int secHash = FindTomlLineCommentStart(line);
                if (secHash >= 0)
                {
                    if (secHash > 0) para.Inlines.Add(new Run(line.Substring(0, secHash)) { Foreground = ColSection });
                    para.Inlines.Add(new Run(line.Substring(secHash)) { Foreground = ColComment });
                    return;
                }
                para.Inlines.Add(new Run(line) { Foreground = ColSection });
                return;
            }
            bool inFunctions = string.Equals(currentSection, "[functions]", StringComparison.OrdinalIgnoreCase)
                || string.Equals(currentSection, "[entrypoint.functions]", StringComparison.OrdinalIgnoreCase);
            if (inFunctions)
            {
                var fm = RxFunctionAddrLine.Match(line);
                if (fm.Success)
                {
                    string norm = NormalizeAddrForHighlight(fm.Groups[2].Value);
                    var keyBrush = !string.IsNullOrEmpty(norm) && _newlyHighlightedAddresses.Contains(norm) ? ColNewAddr : ColHex;
                    if (fm.Groups[1].Length > 0) para.Inlines.Add(new Run(fm.Groups[1].Value) { Foreground = ColDefault });
                    para.Inlines.Add(new Run(fm.Groups[2].Value) { Foreground = keyBrush });
                    para.Inlines.Add(new Run(fm.Groups[3].Value + fm.Groups[4].Value) { Foreground = ColEquals });
                    AddValueRuns(para, fm.Groups[5].Value);
                    return;
                }
            }
            int eq = line.IndexOf('=');
            if (eq > 0)
            {
                para.Inlines.Add(new Run(line.Substring(0, eq)) { Foreground = ColKey });
                para.Inlines.Add(new Run("=") { Foreground = ColEquals });
                AddValueRuns(para, line.Substring(eq + 1));
                return;
            }
            int hc = FindTomlLineCommentStart(line);
            if (hc >= 0)
            {
                if (hc > 0) para.Inlines.Add(new Run(line.Substring(0, hc)) { Foreground = ColDefault });
                para.Inlines.Add(new Run(line.Substring(hc)) { Foreground = ColComment });
                return;
            }
            para.Inlines.Add(new Run(line) { Foreground = ColDefault });
        }

        /// <summary># starts a comment when not inside a double-quoted string; must be first char or preceded by whitespace.</summary>
        private static bool IsUnescapedDoubleQuote(string s, int i)
        {
            if (i < 0 || i >= s.Length || s[i] != '"') return false;
            int bs = 0;
            for (int j = i - 1; j >= 0 && s[j] == '\\'; j--)
                bs++;
            return (bs % 2) == 0;
        }

        private static int FindTomlLineCommentStart(string s)
        {
            if (string.IsNullOrEmpty(s)) return -1;
            bool inString = false;
            for (int i = 0; i < s.Length; i++)
            {
                if (IsUnescapedDoubleQuote(s, i))
                {
                    inString = !inString;
                    continue;
                }
                if (inString) continue;
                if (s[i] == '#' && (i == 0 || char.IsWhiteSpace(s[i - 1])))
                    return i;
            }
            return -1;
        }

        private static void AppendTrailingWhitespaceAndComment(Paragraph para, string trailing)
        {
            if (string.IsNullOrEmpty(trailing)) return;
            int hc = FindTomlLineCommentStart(trailing);
            if (hc >= 0)
            {
                if (hc > 0) para.Inlines.Add(new Run(trailing.Substring(0, hc)) { Foreground = ColDefault });
                para.Inlines.Add(new Run(trailing.Substring(hc)) { Foreground = ColComment });
            }
            else
                para.Inlines.Add(new Run(trailing) { Foreground = ColDefault });
        }

        private static void AppendValueCommentSuffix(Paragraph para, string commentSuffix)
        {
            if (!string.IsNullOrEmpty(commentSuffix))
                para.Inlines.Add(new Run(commentSuffix) { Foreground = ColComment });
        }

        private static void AddValueRuns(Paragraph para, string value)
        {
            string commentSuffix = "";
            if (!string.IsNullOrEmpty(value))
            {
                int cmt = FindTomlLineCommentStart(value);
                if (cmt >= 0)
                {
                    commentSuffix = value.Substring(cmt);
                    value = value.Substring(0, cmt);
                }
            }
            else value = "";

            int bo = value.IndexOf('{');
            if (bo >= 0)
            {
                if (bo > 0) para.Inlines.Add(new Run(value.Substring(0, bo)) { Foreground = ColDefault });
                int bc = value.LastIndexOf('}');
                string inner = bc > bo ? value.Substring(bo + 1, bc - bo - 1) : value.Substring(bo + 1);
                string trailing = bc > 0 && bc < value.Length - 1 ? value.Substring(bc + 1) : "";
                para.Inlines.Add(new Run("{") { Foreground = ColBrace });
                var parts = inner.Split(',');
                for (int i = 0; i < parts.Length; i++)
                {
                    string p = parts[i];
                    int ns = p.Length - p.TrimStart().Length;
                    int ts = p.Length - p.TrimEnd().Length;
                    if (ns > 0) para.Inlines.Add(new Run(p.Substring(0, ns)) { Foreground = ColDefault });
                    if (ns < p.Length) para.Inlines.Add(new Run(p.Substring(ns).TrimEnd()) { Foreground = ColIdent });
                    if (ts > 0) para.Inlines.Add(new Run(new string(' ', ts)) { Foreground = ColDefault });
                    if (i < parts.Length - 1) para.Inlines.Add(new Run(",") { Foreground = ColBrace });
                }
                para.Inlines.Add(new Run("}") { Foreground = ColBrace });
                AppendTrailingWhitespaceAndComment(para, trailing);
                AppendValueCommentSuffix(para, commentSuffix);
                return;
            }
            string v = value.TrimStart();
            string lead = value.Length > v.Length ? value.Substring(0, value.Length - v.Length) : "";
            if (lead.Length > 0) para.Inlines.Add(new Run(lead) { Foreground = ColDefault });
            if (RxHexChk.IsMatch(v))
            {
                var m = RxHex.Match(v);
                para.Inlines.Add(new Run(m.Groups[1].Value) { Foreground = ColHex });
                if (m.Groups[2].Length > 0) para.Inlines.Add(new Run(m.Groups[2].Value) { Foreground = ColDefault });
                AppendValueCommentSuffix(para, commentSuffix);
                return;
            }
            if (v.StartsWith("\"")) { para.Inlines.Add(new Run(v) { Foreground = ColString }); AppendValueCommentSuffix(para, commentSuffix); return; }
            if (v == "true" || v == "false") { para.Inlines.Add(new Run(v) { Foreground = ColBool }); AppendValueCommentSuffix(para, commentSuffix); return; }
            if (RxNum.IsMatch(v)) { para.Inlines.Add(new Run(v) { Foreground = ColNumber }); AppendValueCommentSuffix(para, commentSuffix); return; }
            para.Inlines.Add(new Run(v) { Foreground = ColDefault });
            AppendValueCommentSuffix(para, commentSuffix);
        }

        private static string NormalizeAddrForHighlight(string addr)
        {
            if (string.IsNullOrWhiteSpace(addr)) return null;
            addr = addr.Trim();
            var m = Regex.Match(addr, @"^0[xX]([0-9a-fA-F]+)$");
            if (!m.Success) return null;
            return "0x" + m.Groups[1].Value.ToLowerInvariant();
        }

        private void RegisterNewAddressesForHighlight(IEnumerable<string> addrs)
        {
            if (addrs == null) return;
            foreach (string a in addrs)
            {
                string n = NormalizeAddrForHighlight(a);
                if (!string.IsNullOrEmpty(n)) _newlyHighlightedAddresses.Add(n);
            }
        }

        private void OnInjectedAddressesForEditorHighlight(IReadOnlyList<string> list)
        {
            void apply()
            {
                RegisterNewAddressesForHighlight(list);
            }
            if (Dispatcher.CheckAccess()) apply();
            else Dispatcher.BeginInvoke(new Action(apply));
        }

        public ReXGlueControl()
        {
            InitializeComponent();
            Loaded += OnLoaded;
            Unloaded += OnUnloaded;
        }

        private void OnToolUiRefreshRequested()
        {
            Dispatcher.BeginInvoke(new Action(() =>
            {
                bool auto = Commands.GetAutoEnabled();
                if (buttonToggleAuto != null)
                    buttonToggleAuto.Content = "Auto Cycle: " + (auto ? "On" : "Off");
            }), System.Windows.Threading.DispatcherPriority.Normal);
        }

        private void SyncCodegenOptionsUi()
        {
            var o = Commands.CurrentCodegenOptions;
            if (checkCodegenForce != null) checkCodegenForce.IsChecked = o.Force;
            if (checkCodegenExHandlers != null) checkCodegenExHandlers.IsChecked = o.EnableExceptionHandlers;
            if (comboCodegenLogLevel == null) return;
            const int expectedItems = 6; // (default) + trace..error
            if (comboCodegenLogLevel.Items.Count != expectedItems)
            {
                comboCodegenLogLevel.Items.Clear();
                comboCodegenLogLevel.Items.Add("(default)");
                foreach (var lv in new[] { "trace", "debug", "info", "warning", "error" })
                    comboCodegenLogLevel.Items.Add(lv);
            }
            string sel = string.IsNullOrWhiteSpace(o.LogLevel) ? "(default)" : o.LogLevel;
            int idx = comboCodegenLogLevel.Items.IndexOf(sel);
            comboCodegenLogLevel.SelectedIndex = idx >= 0 ? idx : 0;
        }

        private void PushCodegenOptionsFromUi()
        {
            var o = Commands.CurrentCodegenOptions;
            o.Force = checkCodegenForce?.IsChecked == true;
            o.EnableExceptionHandlers = checkCodegenExHandlers?.IsChecked == true;
            if (comboCodegenLogLevel?.SelectedItem is string s && s != "(default)")
                o.LogLevel = s;
            else
                o.LogLevel = null;
        }

        private void CodegenOption_Changed(object sender, RoutedEventArgs e) => PushCodegenOptionsFromUi();

        private void ComboCodegenLogLevel_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e) => PushCodegenOptionsFromUi();

        private void OnUnloaded(object sender, RoutedEventArgs e)
        {
            Commands.ToolUiRefreshRequested -= OnToolUiRefreshRequested;
            Commands.WriteToToolOutput = null;
            Commands.TryGetToolWindowTomlText = null;
            Commands.OnInjectedAddressesForEditorHighlight = null;
        }

        // Output colors (match desktop GUI)
        private static readonly SolidColorBrush OutOk      = new SolidColorBrush(Color.FromRgb(0x4E, 0xC9, 0x4E)); // green
        private static readonly SolidColorBrush OutInfo    = new SolidColorBrush(Color.FromRgb(0x4F, 0xC1, 0xFF)); // cyan
        private static readonly SolidColorBrush OutWarn    = new SolidColorBrush(Color.FromRgb(0xFF, 0xCC, 0x00)); // yellow
        private static readonly SolidColorBrush OutErr     = new SolidColorBrush(Color.FromRgb(0xF4, 0x47, 0x47)); // red
        private static readonly SolidColorBrush OutDefault = new SolidColorBrush(Color.FromRgb(0xCC, 0xCC, 0xCC)); // grey
        private static readonly SolidColorBrush OutDim     = new SolidColorBrush(Color.FromRgb(0x77, 0x77, 0x77)); // dim

        private static SolidColorBrush ClassifyLine(string line)
        {
            string t = line.TrimStart();
            if (t.StartsWith("[ OK ]", StringComparison.OrdinalIgnoreCase) || t.StartsWith("[OK]", StringComparison.OrdinalIgnoreCase)) return OutOk;
            if (t.Contains("[Run Code Generation] Done. ExitCode: 0")) return OutOk;
            if (t.Contains("[Run Code Generation] Done. ExitCode: ")) return OutErr;
            if (t.StartsWith("[INFO]", StringComparison.OrdinalIgnoreCase) || t.StartsWith("[hint]", StringComparison.OrdinalIgnoreCase)) return OutInfo;
            if (t.StartsWith("[warning]", StringComparison.OrdinalIgnoreCase) || t.StartsWith("[warn]", StringComparison.OrdinalIgnoreCase)) return OutWarn;
            if (t.StartsWith("[ERR]", StringComparison.OrdinalIgnoreCase) || t.StartsWith("[error]", StringComparison.OrdinalIgnoreCase)) return OutErr;
            if (line.Length > 0 && (line[0] == ' ' || line[0] == '\t')) return OutDim;
            return OutDefault;
        }

        private static Paragraph MakeOutputPara(string line, SolidColorBrush color = null)
        {
            string s = line ?? "";
            var brush = color ?? ClassifyLine(s);
            var run = new Run(s) { Foreground = brush };
            var para = new Paragraph(run) { Margin = new Thickness(0), Padding = new Thickness(0) };
            return para;
        }

        private void AppendToToolOutput(string message)
        {
            if (richTextBoxOutput == null) return;
            Dispatcher.BeginInvoke(new Action(() =>
            {
                if (message != null)
                {
                    foreach (string raw in message.Replace("\r\n", "\n").Split('\n'))
                    {
                        string line = raw ?? "";
                        richTextBoxOutput.Document.Blocks.Add(MakeOutputPara(line));
                    }
                    richTextBoxOutput.ScrollToEnd();
                    AutoParseAddressesFromOutput(message);
                    // When codegen completes successfully, ask if user wants to debug and turn on Auto
                    if (!_fixLoopQuiet && !_promptedForDebugAfterCodegen && message.IndexOf("Done. ExitCode: 0", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        _promptedForDebugAfterCodegen = true;
                        ThreadHelper.JoinableTaskFactory.RunAsync(async () =>
                        {
                            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                            try
                            {
                                if (await Commands.ShouldWarnMultipleCMakeRootsAsync())
                                {
                                    MessageBox.Show(
                                        "This workspace contains multiple CMakeLists.txt trees, and your\n" +
                                        "saved TOML path is outside the current solution folder.\n\n" +
                                        "For the most reliable workflow, close this solution and use\n" +
                                        "File → Open → Folder on your game project directory\n" +
                                        "(the folder that contains your app CMakeLists.txt and TOML).",
                                        "ReXGlue — Multiple CMake roots",
                                        MessageBoxButton.OK,
                                        MessageBoxImage.Information);
                                }
                            }
                            catch { }
                            if (await Commands.IsDebuggerRunningAsync())
                            {
                                Commands.NotifyToolUiRefresh();
                                return;
                            }
                            var result = MessageBox.Show(
                                "Code generation completed successfully.\n\nReady to start debugging? (Auto Cycle will be turned on if it's off.)",
                                "ReXGlue",
                                MessageBoxButton.YesNo,
                                MessageBoxImage.Question);
                            if (result == MessageBoxResult.Yes)
                                await Commands.DoStartDebugAndEnableAutoAsync();
                            else
                                Commands.NotifyToolUiRefresh();
                        });
                    }
                }
            }), System.Windows.Threading.DispatcherPriority.Normal);
        }

        /// <summary>Parse " from 0x..." style addresses from new output and inject into [functions].</summary>
        private void AutoParseAddressesFromOutput(string newOutput)
        {
            if (string.IsNullOrWhiteSpace(newOutput) || richTextBoxToml == null) return;
            if (_fixLoopQuiet) return;   // the fix loop adds these itself, and skips millicode and "no CallEdge" lines
            string parsed = AddressParserHelper.Parse(newOutput);
            if (string.IsNullOrWhiteSpace(parsed)) return;
            var addresses = new System.Collections.Generic.List<string>();
            foreach (string line in parsed.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                int eq = line.IndexOf('=');
                if (eq > 0 && line.TrimStart().StartsWith("0x", StringComparison.OrdinalIgnoreCase))
                    addresses.Add(line.Substring(0, eq).Trim());
            }
            if (addresses.Count == 0) return;
            var lines = TomlFunctions.NormalizedLines(GetTomlEditorText());
            var res = TomlFunctions.InjectAddresses(lines, addresses, null);
            if (res.Item1 > 0)
            {
                RegisterNewAddressesForHighlight(res.Item3);
                _updatingEditor = true;
                try { SetTomlEditorText(string.Join("\n", lines)); } finally { _updatingEditor = false; }
                ThreadHelper.JoinableTaskFactory.RunAsync(async () => await Commands.WriteOutputAsync("[ReXGlue] Auto-parsed " + res.Item1 + " address(es) from output and added to [functions]." + (res.Item2 > 0 ? " (" + res.Item2 + " already present.)" : "")));
            }
        }

        private static bool _hasShownEmptySolutionPrompt;

        private async void OnLoaded(object sender, RoutedEventArgs e)
        {
            Commands.WriteToToolOutput = AppendToToolOutput;
            Commands.TryGetToolWindowTomlText = () => GetTomlEditorText();
            Commands.OnInjectedAddressesForEditorHighlight = OnInjectedAddressesForEditorHighlight;
            Commands.ToolUiRefreshRequested -= OnToolUiRefreshRequested;
            Commands.ToolUiRefreshRequested += OnToolUiRefreshRequested;
            SyncCodegenOptionsUi();
            await RefreshAsync();
            // When solution is empty or has no ReXGlue config, ask once per session
            if (!_hasShownEmptySolutionPrompt)
            {
                string path = await Commands.GetTomlPathAsync();
                if (string.IsNullOrWhiteSpace(path))
                {
                    _hasShownEmptySolutionPrompt = true;
                    await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                    var result = MessageBox.Show(
                        "No ReXGlue config found for this solution.\n\n[Yes] Set TOML path (existing project)\n[No] Initialize new project\n[Cancel] Not now",
                        "ReXGlue",
                        MessageBoxButton.YesNoCancel,
                        MessageBoxImage.Question);
                    if (result == MessageBoxResult.Yes)
                    {
                        await Commands.DoSetTomlPathAsync();
                        await RefreshAsync(reloadEditor: true);
                    }
                    else if (result == MessageBoxResult.No)
                    {
                        var initDlg = new InitProjectDialog();
                        if (initDlg.ShowDialog() == true && !string.IsNullOrEmpty(initDlg.CreatedProjectPath))
                        {
                            string app = initDlg.CreatedAppName;
                            if (string.IsNullOrWhiteSpace(app)) app = System.IO.Path.GetFileName(initDlg.CreatedProjectPath.TrimEnd('\\', '/'));
                            string tomlPath = InitTomlPath.ResolveAfterInit(initDlg.CreatedProjectPath, app);
                            if (System.IO.File.Exists(tomlPath))
                            {
                                bool saved = await SolutionTomlPathStore.SaveAsync(Commands.GetPackage(), tomlPath);
                                await Commands.WriteOutputAsync(saved ? "[ReXGlue] TOML path saved for this solution: " + tomlPath : "[ReXGlue] Failed to save TOML path.");
                            }
                            await RefreshAsync(reloadEditor: true);
                        }
                    }
                }
            }
        }

        private async System.Threading.Tasks.Task RefreshAsync(bool reloadEditor = true, bool resetNewAddressHighlights = true)
        {
            if (Commands.GetPackage() == null) return;
            if (resetNewAddressHighlights)
                _newlyHighlightedAddresses.Clear();
            string path = await Commands.GetTomlPathAsync();
            int count = await Commands.GetFunctionsCountAsync();
            bool auto = Commands.GetAutoEnabled();
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            textTomlPath.Text = string.IsNullOrWhiteSpace(path) ? "Not set" : path;
            textTomlPath.Foreground = string.IsNullOrWhiteSpace(path) ? System.Windows.Media.Brushes.Gray : System.Windows.Media.Brushes.LightGray;
            textFunctionCount.Text = "Functions: " +(path != null && path.Length > 0 ? count.ToString() : "—");
            buttonToggleAuto.Content = "Auto Cycle: " + (auto ? "On" : "Off");
            bool hasPath = !string.IsNullOrWhiteSpace(path);
            buttonReload.IsEnabled = hasPath;
            buttonSave.IsEnabled = hasPath;
            buttonAddSetjmp.IsEnabled = hasPath;
            buttonRemoveDupes.IsEnabled = hasPath;
            buttonStripCtxCtr.IsEnabled = hasPath;
            buttonClearValues.IsEnabled = hasPath;
            buttonWriteFunctions.IsEnabled = hasPath;
            buttonAddAddr.IsEnabled = hasPath;
            buttonWriteRexcrt.IsEnabled = hasPath;
            buttonSaveBackup.IsEnabled = hasPath;
            buttonLoadBackup.IsEnabled = true;
            buttonRunCodeGen.IsEnabled = hasPath;
            if (reloadEditor && hasPath)
            {
                string content = await Commands.LoadTomlContentAsync();
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                _updatingEditor = true;
                try { SetTomlEditorText(content ?? ""); } finally { _updatingEditor = false; }
            }
            else if (!hasPath)
            {
                _updatingEditor = true;
                try { SetTomlEditorText(""); } finally { _updatingEditor = false; }
            }
        }

        private void ApplyTomlTransform(Func<System.Collections.Generic.List<string>, object> transform)
        {
            var lines = TomlFunctions.NormalizedLines(GetTomlEditorText());
            var result = transform(lines);
            if (result is Tuple<System.Collections.Generic.List<string>, bool> tb)
            {
                if (tb.Item2) { _updatingEditor = true; try { SetTomlEditorText(string.Join("\n", tb.Item1)); } finally { _updatingEditor = false; } }
            }
            else if (result is Tuple<System.Collections.Generic.List<string>, int> ti)
            {
                if (ti.Item2 > 0) { _updatingEditor = true; try { SetTomlEditorText(string.Join("\n", ti.Item1)); } finally { _updatingEditor = false; } }
            }
        }

        private async void ButtonSetToml_Click(object sender, RoutedEventArgs e)
        {
            buttonSetToml.IsEnabled = false;
            try
            {
                await Commands.DoSetTomlPathAsync();
                await RefreshAsync(reloadEditor: true);
            }
            finally { buttonSetToml.IsEnabled = true; }
        }

        private async void ButtonReload_Click(object sender, RoutedEventArgs e)
        {
            buttonReload.IsEnabled = false;
            try
            {
                await RefreshAsync(reloadEditor: true);
            }
            finally { buttonReload.IsEnabled = true; }
        }

        private async void ButtonSave_Click(object sender, RoutedEventArgs e)
        {
            buttonSave.IsEnabled = false;
            try
            {
                bool ok = await Commands.SaveTomlContentAsync(GetTomlEditorText());
                if (ok)
                    await RefreshAsync(reloadEditor: false, resetNewAddressHighlights: false);
            }
            finally { buttonSave.IsEnabled = true; }
        }

        private async void ButtonFetchOnce_Click(object sender, RoutedEventArgs e)
        {
            _promptedForDebugAfterCodegen = false;
            buttonFetchOnce.IsEnabled = false;
            try
            {
                PushCodegenOptionsFromUi();
                // Persist tool window edits so fetch/codegen and ctx.ctr inject merge into the same on-disk TOML
                await Commands.SaveTomlContentAsync(GetTomlEditorText());
                await Commands.DoFetchOnceAsync();
                // Reload so the editor matches the file rexglue used (includes fetch-injected addresses)
                await RefreshAsync(reloadEditor: true, resetNewAddressHighlights: false);
            }
            finally { buttonFetchOnce.IsEnabled = true; }
        }

        private async void ButtonRunCodeGen_Click(object sender, RoutedEventArgs e)
        {
            if (_fixLoopRunning) return;
            _promptedForDebugAfterCodegen = false;
            buttonRunCodeGen.IsEnabled = false;
            buttonFixLoop.IsEnabled = false;
            try
            {
                PushCodegenOptionsFromUi();
                await Commands.SaveTomlContentAsync(GetTomlEditorText());
                string path = await Commands.GetTomlPathAsync();
                if (!string.IsNullOrWhiteSpace(path))
                {
                    var o = Commands.CurrentCodegenOptions;
                    string extra = o.BuildCodegenArgumentSuffix()
                        + (o.EnableExceptionHandlers ? "\n  Manifest: [entrypoint] generate_exception_handlers = true" : "");
                    await Commands.WriteOutputAsync("[ReXGlue] [Run Code Generation]\n  Config:  " + path + "\n  Command: rexglue codegen \"" + path + "\"" + extra);
                }
                await Commands.DoFetchOnceAsync();
                // Reload so the editor matches the on-disk TOML (saved edits + any fetch-injected addresses)
                await RefreshAsync(reloadEditor: true, resetNewAddressHighlights: false);
            }
            finally
            {
                buttonRunCodeGen.IsEnabled = true;
                buttonFixLoop.IsEnabled = true;
            }
        }

        // ── Fix Loop ──────────────────────────────────────────────────────
        // Runs codegen without --force, adds the function starts it reports missing to
        // [entrypoint.functions], and runs again until codegen is clean or only errors it can't fix
        // are left. CodegenFixLoop (ReXGlue/CodegenErrorReport.cs, shared with the desktop app)
        // decides what to add and explains why it stops.

        private async void ButtonPrereq_Click(object sender, RoutedEventArgs e)
        {
            buttonPrereq.IsEnabled = false;
            try
            {
                await Commands.WriteOutputAsync("[INFO] [Prerequisites] Checking Visual Studio, Clang, CMake, Ninja, git, rexglue and the SDK install...");
                List<PrereqResult> results = await System.Threading.Tasks.Task.Run(() =>
                {
                    string exe = RexglueRunner.ResolveRexglueExe();
                    if (!System.IO.File.Exists(exe)) exe = PrerequisiteCheck.FindOnPath("rexglue.exe");
                    return PrerequisiteCheck.Run(exe);
                });
                foreach (string line in PrerequisiteCheck.Format(results))
                    await Commands.WriteOutputAsync(line);

                int missing = results.Count(r => r.Status == PrereqStatus.Missing);
                int warnings = results.Count(r => r.Status == PrereqStatus.Warning);
                if (missing == 0 && warnings == 0)
                    await Commands.WriteOutputAsync("[ OK ] [Prerequisites] Everything is in place.");
                else
                    await Commands.WriteOutputAsync((missing > 0 ? "[ERR]" : "[warning]") + " [Prerequisites] " + missing + " missing, " +
                                                    warnings + " to check. Each problem has a fix line under it.");
            }
            catch (Exception ex) { await Commands.WriteOutputAsync("[ERR] [Prerequisites] " + ex.Message); }
            finally { buttonPrereq.IsEnabled = true; }
        }

        private const string FixLoopButtonText = "Fix Loop: Codegen Until Clean";
        private bool _fixLoopRunning;
        private bool _fixLoopStopRequested;
        private bool _fixLoopQuiet;   // no output auto-parse or debug prompt while the loop's output is shown

        private async void ButtonFixLoop_Click(object sender, RoutedEventArgs e)
        {
            if (_fixLoopRunning)
            {
                _fixLoopStopRequested = true;
                buttonFixLoop.Content = "Stopping after this run...";
                buttonFixLoop.IsEnabled = false;
                return;
            }

            _fixLoopRunning = true;
            _fixLoopStopRequested = false;
            _fixLoopQuiet = true;
            buttonFixLoop.Content = "■ Stop Fix Loop";
            buttonRunCodeGen.IsEnabled = false;
            try
            {
                PushCodegenOptionsFromUi();
                await Commands.SaveTomlContentAsync(GetTomlEditorText());
                string path = await Commands.GetTomlPathAsync();
                if (string.IsNullOrWhiteSpace(path) || !System.IO.File.Exists(path))
                {
                    await Commands.WriteOutputAsync("[ERR] [Fix Loop] No manifest is set. Choose the *_manifest.toml first.");
                    return;
                }
                if (Commands.GetAutoEnabled())
                {
                    // Auto Cycle runs codegen itself after a debug break; two runs would write the same files.
                    await Commands.WriteOutputAsync("[warning] [Fix Loop] Auto Cycle is on. Turn it off first, so a debug break can't run codegen while the loop does.");
                    return;
                }

                // Same log level and exception handler setting as Run Code Generation, but never --force:
                // --force turns the validation errors the loop reads into a warning.
                var ui = Commands.CurrentCodegenOptions;
                var opts = new CodegenOptions { Force = false, EnableExceptionHandlers = ui.EnableExceptionHandlers, LogLevel = ui.LogLevel };
                var loop = new CodegenFixLoop();
                await Commands.WriteOutputAsync("[INFO] [Fix Loop] Config: " + path);
                await Commands.WriteOutputAsync("[INFO] [Fix Loop] Runs codegen without --force, adds the function starts it reports missing to [entrypoint.functions], and runs again until codegen is clean (at most " + loop.MaxRounds + " runs).");

                while (true)
                {
                    await Commands.WriteOutputAsync("[INFO] [Fix Loop] Run " + (loop.Round + 1));
                    var output = new List<string>();
                    int exit = await Commands.RunCodegenCapturedAsync(path, opts, output);
                    List<string> lines;
                    lock (output) lines = new List<string>(output);

                    var tomlLines = TomlFunctions.NormalizedLines(System.IO.File.ReadAllText(path));
                    var section = TomlFunctions.FindFunctionsSection(tomlLines);
                    var keys = section.Item1 < 0
                        ? new HashSet<uint>()
                        : CodegenErrorReport.ParseAddressKeys(tomlLines.Skip(section.Item1 + 1).Take(section.Item2 - section.Item1 - 1));
                    keys.UnionWith(CodegenErrorReport.ReadIncludedAddressKeys(path, tomlLines));
                    FixLoopStep step = loop.Next(exit, CodegenErrorReport.Parse(lines), keys);
                    foreach (FixLoopMessage m in step.Messages)
                        await Commands.WriteOutputAsync(FixLoopTag(m.Level) + " [Fix Loop] " + m.Text);

                    if (step.ToAdd.Count > 0)
                    {
                        var comments = step.ToAdd.ToDictionary(f => f.Hex, f => f.Comment, StringComparer.OrdinalIgnoreCase);
                        var res = TomlFunctions.InjectAddresses(tomlLines, step.ToAdd.Select(f => f.Hex),
                            a => { string c; return comments.TryGetValue(a, out c) ? c : null; });
                        System.IO.File.WriteAllText(path, string.Join(Environment.NewLine, tomlLines));
                        RegisterNewAddressesForHighlight(res.Item3);
                        await RefreshAsync(reloadEditor: true, resetNewAddressHighlights: false);
                    }

                    if (step.Stop) break;
                    if (_fixLoopStopRequested)
                    {
                        await Commands.WriteOutputAsync("[warning] [Fix Loop] Stopped after run " + loop.Round + ". The " + loop.TotalAdded + " function start(s) added so far are saved. Click Fix Loop to continue.");
                        break;
                    }
                }
            }
            catch (Exception ex)
            {
                await Commands.WriteOutputAsync("[ERR] [Fix Loop] " + ex.Message);
            }
            finally
            {
                _fixLoopRunning = false;
                _fixLoopStopRequested = false;
                buttonFixLoop.Content = FixLoopButtonText;
                buttonFixLoop.IsEnabled = true;
                buttonRunCodeGen.IsEnabled = true;
                // Output lines still queued on the dispatcher belong to the loop; let them through first.
                _ = Dispatcher.BeginInvoke(new Action(() => _fixLoopQuiet = false), System.Windows.Threading.DispatcherPriority.ApplicationIdle);
            }
        }

        private static string FixLoopTag(FixLoopLevel level)
        {
            switch (level)
            {
                case FixLoopLevel.Success: return "[ OK ]";
                case FixLoopLevel.Warning: return "[warning]";
                case FixLoopLevel.Error: return "[ERR]";
                default: return "[INFO]";
            }
        }

        private async void ButtonToggleAuto_Click(object sender, RoutedEventArgs e)
        {
            buttonToggleAuto.IsEnabled = false;
            try
            {
                await Commands.DoToggleAutoAsync();
                await RefreshAsync();
            }
            finally { buttonToggleAuto.IsEnabled = true; }
        }

        private void ButtonClearOutput_Click(object sender, RoutedEventArgs e)
        {
            richTextBoxOutput.Document.Blocks.Clear();
        }

        private void ButtonAddSetjmp_Click(object sender, RoutedEventArgs e)
        {
            var lines = TomlFunctions.NormalizedLines(GetTomlEditorText());
            var result = TomlFunctions.AddSetjmpLongjmp(lines);
            if (result.Item2) { _updatingEditor = true; try { SetTomlEditorText(string.Join("\n", result.Item1)); } finally { _updatingEditor = false; } ThreadHelper.JoinableTaskFactory.RunAsync(async () => await Commands.WriteOutputAsync("[ReXGlue] [Added] setjmp_address and longjmp_address entries.")); }
            else { ThreadHelper.JoinableTaskFactory.RunAsync(async () => await Commands.WriteOutputAsync("[ReXGlue] setjmp/longjmp entries are already present.")); }
        }

        private void ButtonClearValues_Click(object sender, RoutedEventArgs e)
        {
            var lines = TomlFunctions.NormalizedLines(GetTomlEditorText());
            var result = TomlFunctions.ClearValuesInFunctions(lines, true, true, true);
            if (result.Item2 > 0) { _updatingEditor = true; try { SetTomlEditorText(string.Join("\n", result.Item1)); } finally { _updatingEditor = false; } ThreadHelper.JoinableTaskFactory.RunAsync(async () => await Commands.WriteOutputAsync("[ReXGlue] [Clear Values] Cleared name/parent/size from " + result.Item2 + " function(s).")); }
            else { ThreadHelper.JoinableTaskFactory.RunAsync(async () => await Commands.WriteOutputAsync("[ReXGlue] [Clear Values] No matching fields to clear.")); }
        }

        private void ButtonWriteFunctions_Click(object sender, RoutedEventArgs e)
        {
            string text = GetTomlEditorText();
            var lines = TomlFunctions.NormalizedLines(text);
            if (TomlFunctions.FindFunctionsSection(lines).Item1 >= 0) { ThreadHelper.JoinableTaskFactory.RunAsync(async () => await Commands.WriteOutputAsync("[ReXGlue] The functions table already exists.")); return; }
            // Same placement as Fetch / codegen address inject, not at caret:
            // [entrypoint.functions] after the [entrypoint] keys in a manifest, else [functions] after longjmp_address.
            bool manifest = TomlFunctions.IsManifest(lines);
            var result = TomlFunctions.EnsureFunctionsSection(lines);
            if (result.Item2) { _updatingEditor = true; try { SetTomlEditorText(string.Join("\n", result.Item1)); } finally { _updatingEditor = false; } ThreadHelper.JoinableTaskFactory.RunAsync(async () => await Commands.WriteOutputAsync(manifest ? "[ReXGlue] [Functions] Wrote [entrypoint.functions] after the [entrypoint] keys." : "[ReXGlue] [Functions] Wrote [functions] after longjmp_address (or at end if missing).")); }
        }

        private void ButtonWriteRexcrt_Click(object sender, RoutedEventArgs e)
        {
            var lines = TomlFunctions.NormalizedLines(GetTomlEditorText());
            bool legacy = TomlFunctions.HasLegacyRexcrt(lines);
            var result = TomlFunctions.EnsureShimSection(lines);
            if (result.Item2) { _updatingEditor = true; try { SetTomlEditorText(string.Join("\n", result.Item1)); } finally { _updatingEditor = false; } }
            string msg = result.Item2 ? "[ReXGlue] Wrote [shim] header at end (entries: ROUTINE = 0xADDRESS; see `rexglue list shim`)." : "[ReXGlue] [shim] section already present.";
            if (legacy) msg += "\n[ReXGlue] Warning: [rexcrt] is no longer supported (SDK 0.12+); move its entries to [shim] and remove [rexcrt], or codegen will fail to load the manifest.";
            ThreadHelper.JoinableTaskFactory.RunAsync(async () => await Commands.WriteOutputAsync(msg));
        }

        private async void ButtonAddAddr_Click(object sender, RoutedEventArgs e)
        {
            string prefill = TryExtractAddressFromClipboard();
            if (string.IsNullOrEmpty(prefill)) try { if (System.Windows.Clipboard.ContainsText()) prefill = System.Windows.Clipboard.GetText().Trim(); } catch { }
            string addr = await Commands.PromptAddressAsync(prefill);
            if (string.IsNullOrWhiteSpace(addr)) return;
            if (!addr.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
                addr = "0x" + addr.TrimStart('0', 'x', 'X');
            var lines = TomlFunctions.NormalizedLines(GetTomlEditorText());
            var res = TomlFunctions.InjectAddresses(lines, new[] { addr }, null);
            if (res.Item1 > 0)
            {
                RegisterNewAddressesForHighlight(res.Item3);
                _updatingEditor = true;
                try { SetTomlEditorText(string.Join("\n", lines)); } finally { _updatingEditor = false; }
                await Commands.WriteOutputAsync("[ReXGlue] [Functions] Added " + addr + " = {}");
            }
            else { await Commands.WriteOutputAsync("[ReXGlue] Address " + addr + " already exists under [functions]."); }
        }

        private void ButtonStarter_Click(object sender, RoutedEventArgs e)
        {
            if (!(sender is Button btn) || btn.Tag == null) return;
            string insert = btn.Tag.ToString();
            int pos = GetCaretOffset();
            string text = GetTomlEditorText();
            SetTomlEditorText(text.Insert(pos, insert), pos + insert.Length);
            richTextBoxToml.Focus();
        }

        private async void ButtonSaveBackup_Click(object sender, RoutedEventArgs e)
        {
            string path = await Commands.SaveTomlBackupAsync(GetTomlEditorText());
            if (path != null) await Commands.WriteOutputAsync("[ReXGlue] [Backup Saved] " + path);
        }

        private async void ButtonLoadBackup_Click(object sender, RoutedEventArgs e)
        {
            var t = await Commands.LoadTomlBackupAsync();
            if (t != null) { _updatingEditor = true; try { SetTomlEditorText(t.Item2); } finally { _updatingEditor = false; } await RefreshAsync(reloadEditor: false); await Commands.WriteOutputAsync("[ReXGlue] Loaded backup: " + t.Item1); }
        }

        private void ButtonRemoveDupes_Click(object sender, RoutedEventArgs e)
        {
            var lines = TomlFunctions.NormalizedLines(GetTomlEditorText());
            var result = TomlFunctions.RemoveDuplicateFunctionAddresses(lines);
            if (result.Item2 > 0) { _updatingEditor = true; try { SetTomlEditorText(string.Join("\n", result.Item1)); } finally { _updatingEditor = false; } ThreadHelper.JoinableTaskFactory.RunAsync(async () => await Commands.WriteOutputAsync("[ReXGlue] [Remove Dupes] Removed " + result.Item2 + " duplicate(s) from [functions].")); }
            else { ThreadHelper.JoinableTaskFactory.RunAsync(async () => await Commands.WriteOutputAsync("[ReXGlue] [Remove Dupes] No duplicates found in [functions].")); }
        }

        private void ButtonStripCtxCtr_Click(object sender, RoutedEventArgs e)
        {
            var lines = TomlFunctions.NormalizedLines(GetTomlEditorText());
            var result = TomlFunctions.RemoveCtxCtrInjectComments(lines);
            if (result.Item2 > 0)
            {
                _updatingEditor = true;
                try { SetTomlEditorText(string.Join("\n", result.Item1)); } finally { _updatingEditor = false; }
                ThreadHelper.JoinableTaskFactory.RunAsync(async () => await Commands.WriteOutputAsync("[ReXGlue] [Strip ctx.ctr] Removed inject label comment(s) from " + result.Item2 + " line(s)."));
            }
            else
                ThreadHelper.JoinableTaskFactory.RunAsync(async () => await Commands.WriteOutputAsync("[ReXGlue] [Strip ctx.ctr] No # ctx.ctr.u32[n] end-of-line comments found."));
        }
    }
}
