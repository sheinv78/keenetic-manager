using System.Text;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Styling;
using Avalonia.Threading;
using AvaloniaEdit;
using AvaloniaEdit.CodeCompletion;
using AvaloniaEdit.Document;
using AvaloniaEdit.Editing;
using AvaloniaEdit.Folding;

namespace KeeneticManager.Desktop;

public partial class ConfigurationEditor : Window
{
    private readonly string original;
    private readonly Uri? address;
    private readonly Func<bool>? canStage;
    private readonly Func<string, string> t;
    private readonly ConfigColorizer syntax, previewSyntax;
    private readonly FoldingManager folds;
    private readonly DispatcherTimer debounce = new() { Interval = TimeSpan.FromMilliseconds(220) };
    private ConfigurationLanguage language;
    private CompletionWindow? popup;
    private string savedText;
    private bool allowClose, busy, closed;
    private int revision, nextProblem;
    private TextEditor Active => Preview.IsVisible ? Preview : Code;
    private bool Comparing => Compare.IsChecked == true;
    private bool Masked => MaskSecrets.IsChecked == true;

    public ConfigurationEditor() : this("", null, key => MainWindow.Strings.GetString(key) ?? key) { }

    internal ConfigurationEditor(string text, Uri? address, Func<string, string> translate, Func<bool>? canStage = null,
        ThemePreference? preference = null)
    {
        InitializeComponent();
        original = savedText = text;
        this.address = address;
        this.canStage = canStage;
        t = translate;
        Title = t("EdTitle");
        SaveCopy.Content = t("EdSave");
        StageRoutes.Content = t("EdPlan");
        StageRoutes.IsVisible = address != null;
        OutlineLabel.Text = t("EdOutline");
        OutlineTitle.Text = t("EdOutline").ToUpperInvariant();
        FindLabel.Text = t("EdFind");
        CompareLabel.Text = t("EdCompare");
        MaskLabel.Text = t("EdHide");
        (preference ?? new ThemePreference()).Attach(this, ThemePicker, t, failed =>
        {
            if (failed) Status.Text = t("ThemeError");
            else UpdateState();
        });
        ConfirmText.Text = t("EdUnsaved");
        KeepEditing.Content = t("Cancel");
        Discard.Content = t("EdDiscard");
        ToolTip.SetTip(FindButton, "Ctrl+F  ·  Ctrl+H");
        ToolTip.SetTip(MaskSecrets, t("EdMaskHint"));
        ToolTip.SetTip(StageRoutes, t("EdSupported"));
        ToolTip.SetTip(SaveCopy, t("EdSaveHint"));

        Code.Text = text;
        Code.Options.ConvertTabsToSpaces = true;
        Code.Options.HighlightCurrentLine = true;
        syntax = ConfigColorizer.Install(Code, ActualThemeVariant == ThemeVariant.Dark);
        previewSyntax = ConfigColorizer.Install(Preview, ActualThemeVariant == ThemeVariant.Dark);
        folds = FoldingManager.Install(Code.TextArea);
        language = new(text, t);
        Analyze(language);
        UpdateState();

        Code.TextChanged += (_, _) =>
        {
            revision++;
            ConfirmBar.IsVisible = false;
            debounce.Stop();
            debounce.Start();
            UpdateState();
        };
        debounce.Tick += async (_, _) =>
        {
            debounce.Stop();
            int id = revision;
            string source = Code.Text;
            var parsed = await Task.Run(() => new ConfigurationLanguage(source, t));
            if (!closed && id == revision) Analyze(parsed);
        };
        Code.TextArea.Caret.PositionChanged += (_, _) => UpdatePosition();
        Preview.TextArea.Caret.PositionChanged += (_, _) => UpdatePosition();
        Code.TextArea.TextEntered += (_, e) =>
        {
            if (e.Text is { Length: 1 } s && (char.IsAsciiLetter(s[0]) || s[0] == ' ')) Complete(false);
        };
        Code.TextArea.TextEntering += (_, e) =>
        {
            if (popup != null && e.Text is " ") popup.Hide();
        };
        Code.TextArea.TextView.PointerMoved += (_, e) =>
        {
            var point = Code.GetPositionFromPoint(e.GetPosition(Code));
            string? help = point is { } p ? LineHelp(p.Line) : null;
            if (!Equals(ToolTip.GetTip(Code), help)) ToolTip.SetTip(Code, help);
        };
        Outline.SelectionChanged += (_, _) =>
        {
            if (Outline.SelectedItem is TreeViewItem { Tag: int line }) Jump(line);
        };
        Problem.Click += (_, _) =>
        {
            if (language.Errors.Count == 0) return;
            Jump(language.Errors.Keys.ElementAt(nextProblem++ % language.Errors.Count));
        };
        AddHandler(KeyDownEvent, OnShortcut, RoutingStrategies.Tunnel);
        FindButton.Click += (_, _) => Find(false);
        SaveCopy.Click += async (_, _) => await SaveAsync();
        StageRoutes.Click += async (_, _) => await StageAsync();
        Compare.IsCheckedChanged += async (_, _) => await SwitchViewAsync();
        MaskSecrets.IsCheckedChanged += async (_, _) => await SwitchViewAsync();
        OutlineToggle.IsCheckedChanged += (_, _) => OutlinePane.IsVisible = OutlineToggle.IsChecked == true;
        ActualThemeVariantChanged += (_, _) =>
        {
            bool dark = ActualThemeVariant == ThemeVariant.Dark;
            syntax.Theme(Code, dark);
            previewSyntax.Theme(Preview, dark);
        };
        Closing += (_, e) =>
        {
            if (allowClose || !busy && savedText == Code.Text) return;
            e.Cancel = true;
            ConfirmBar.IsVisible = !busy;
        };
        Discard.Click += (_, _) => { allowClose = true; Close(); };
        KeepEditing.Click += (_, _) => { ConfirmBar.IsVisible = false; Active.TextArea.Focus(); };
        Opened += (_, _) => Code.TextArea.Focus();
        Closed += (_, _) =>
        {
            closed = true;
            popup?.Hide();
            debounce.Stop();
            FoldingManager.Uninstall(folds);
        };
    }

    private void Analyze(ConfigurationLanguage parsed)
    {
        language = parsed;
        syntax.Language = parsed;
        Code.TextArea.TextView.Redraw();
        folds.UpdateFoldings(parsed.Folds.Select(range =>
        {
            var start = Code.Document.GetLineByNumber(range.StartLine);
            var end = Code.Document.GetLineByNumber(range.EndLine);
            return new NewFolding(start.EndOffset, end.EndOffset) { Name = $" … {range.EndLine - range.StartLine}" };
        }), -1);
        Outline.Items.Clear();
        foreach (var section in parsed.Sections)
        {
            var node = new TreeViewItem
            {
                Header = $"{section.Name}  ·  {section.Count}", Tag = section.Line, IsExpanded = true
            };
            foreach (var child in section.Children)
                node.Items.Add(new TreeViewItem { Header = child.Name, Tag = child.Line });
            Outline.Items.Add(node);
        }
        nextProblem = 0;
        Problem.Content = string.Format(t("EdProblems"), parsed.Errors.Count);
        Problem.IsVisible = parsed.Errors.Count > 0 && !Comparing;
        UpdatePosition();
    }

    private void Jump(int line)
    {
        if (Comparing || line > Active.LineCount) return;
        int offset = Active.Document.GetLineByNumber(line).Offset;
        if (!Masked)
            foreach (var fold in folds.GetFoldingsContaining(offset)) fold.IsFolded = false;
        Active.CaretOffset = offset;
        Active.ScrollToLine(line);
        Active.TextArea.Focus();
    }

    private string? LineHelp(int number)
    {
        if (number < 1 || number > Code.LineCount) return null;
        if (language.Errors.TryGetValue(number, out var error)) return error;
        var line = Code.Document.GetLineByNumber(number);
        return language.Help(Code.Document.GetText(line));
    }

    private void UpdatePosition()
    {
        var caret = Active.TextArea.Caret;
        CaretStatus.Text = string.Format(t("EdPosition"), caret.Line, caret.Column) + "    UTF-8";
        Hint.Text = Comparing ? t("EdDiffHint") : Masked ? t("EdMaskHint") :
            LineHelp(caret.Line)?.Replace("\n", "   ·   ") ?? t("EdKeys");
    }

    private void UpdateState()
    {
        bool changed = original != Code.Text;
        FileTitle.Text = t("EdTitle") + (Code.Text != savedText ? "  •" : "");
        StageRoutes.IsEnabled = changed && !busy && !Masked;
        Compare.IsEnabled = changed && !busy;
        SaveCopy.IsEnabled = !busy;
        MaskSecrets.IsEnabled = !busy;
        Code.IsReadOnly = busy;
        Status.Text = busy ? t("EdWorking") : address == null ? t("EdLocal") : t("EdSupported");
        UpdatePosition();
    }

    private async Task SwitchViewAsync()
    {
        popup?.Hide();
        var line = Active.TextArea.Caret.Line;
        bool wasComparing = previewSyntax.Comparing;
        bool preview = Masked || Comparing;
        if (preview)
        {
            busy = true;
            UpdateState();
            var text = Code.Text;
            var compare = Comparing;
            var mask = Masked;
            var result = await Task.Run(() =>
            {
                var source = compare ? new ConfigurationChanges(original, text).Preview() : text;
                return mask ? ConfigurationLanguage.Mask(source) : source;
            });
            previewSyntax.Comparing = compare;
            Preview.Text = result.Length == 0 && compare ? t("EdLineEndings") : result;
            busy = false;
        }
        Code.IsVisible = !preview;
        Preview.IsVisible = preview;
        if (!preview) Preview.Text = "";
        Outline.IsEnabled = !Comparing;
        Problem.IsVisible = !Comparing && language.Errors.Count > 0;
        if (!Comparing && !wasComparing) Jump(line);
        else Active.TextArea.Focus();
        UpdateState();
    }

    private void OnShortcut(object? sender, KeyEventArgs e)
    {
        if (e.KeyModifiers != KeyModifiers.Control || busy) return;
        switch (e.Key)
        {
            case Key.Space when Code.IsVisible && Code.IsKeyboardFocusWithin: Complete(true); break;
            case Key.F: Find(false); break;
            case Key.H when Code.IsVisible: Find(true); break;
            case Key.S: _ = SaveAsync(); break;
            default: return;
        }
        e.Handled = true;
    }

    private void Find(bool replace)
    {
        var search = Active.SearchPanel;
        search.IsReplaceMode = replace;
        search.Open();
        search.Reactivate();
    }

    private void Complete(bool manual)
    {
        if (popup != null || busy || !Code.IsVisible || Code.SelectionLength != 0) return;
        var caret = Code.CaretOffset;
        var line = Code.Document.GetLineByOffset(caret);
        if (caret < line.EndOffset && !char.IsWhiteSpace(Code.Document.GetCharAt(caret))) return;
        var prefix = Code.Document.GetText(line.Offset, caret - line.Offset);
        if (!manual && string.IsNullOrWhiteSpace(prefix)) return;
        var candidates = language.Suggest(prefix, ParentCommand(line, prefix)).ToArray();
        if (candidates.Length == 0) return;
        var window = new CompletionWindow(Code.TextArea) { StartOffset = caret - candidates[0].Replace, Width = 320 };
        foreach (var item in candidates) window.CompletionList.CompletionData.Add(new Suggestion(item));
        window.Closed += (_, _) => popup = null;
        popup = window;
        window.Show();
        window.CompletionList.SelectedItem = window.CompletionList.CompletionData[0];
    }

    private string? ParentCommand(DocumentLine line, string prefix)
    {
        int indent = prefix.Length - prefix.TrimStart().Length;
        if (indent == 0) return null;
        for (var previous = line.PreviousLine; previous != null; previous = previous.PreviousLine)
        {
            var raw = Code.Document.GetText(previous);
            var text = raw.TrimStart();
            if (text.Length == 0 || raw.Length - text.Length >= indent) continue;
            return text.Split((char[]?)null, 2)[0];
        }
        return null;
    }

    private sealed class Suggestion(ConfigSuggestion item) : ICompletionData
    {
        public IImage? Image => null;
        public string Text => item.Text;
        public object Content => item.Label;
        public object Description => item.Detail;
        public double Priority => 0;
        public void Complete(TextArea area, ISegment segment, EventArgs e) => area.Document.Replace(segment, Text);
    }

    private async Task SaveAsync()
    {
        if (busy) return;
        busy = true;
        UpdateState();
        string? message = null;
        try
        {
            using var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = t("EdSaveHint"), SuggestedFileName = "startup-config-edited.txt"
            });
            if (file == null) return;
            var text = Code.Text;
            await using (var stream = await file.OpenWriteAsync())
                await WriteDraftAsync(stream);
            savedText = text;
            ConfirmBar.IsVisible = false;
            message = t("EdSaved");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or EncoderFallbackException)
        {
            message = t("ExportError");
        }
        finally
        {
            busy = false;
            UpdateState();
            if (message != null) Status.Text = message;
        }
    }

    internal async Task WriteDraftAsync(Stream stream)
    {
        var bytes = new UTF8Encoding(false, true).GetBytes(Code.Text);
        if (stream.CanSeek) stream.SetLength(0);
        await stream.WriteAsync(bytes);
    }

    private async Task StageAsync()
    {
        if (address == null || busy || Masked) return;
        busy = true;
        UpdateState();
        var text = Code.Text;
        var plan = await Task.Run(() => new ConfigurationChanges(original, text).Plan(address));
        busy = false;
        UpdateState();
        if (canStage?.Invoke() == false)
        {
            Hint.Text = t("EdStale");
            return;
        }
        if (plan == null)
        {
            Hint.Text = t("EdUnsupported");
            return;
        }
        allowClose = true;
        Close(plan);
    }
}
