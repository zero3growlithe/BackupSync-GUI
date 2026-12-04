using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using BackupSyncGui.Models;
using BackupSyncGui.Services;

namespace BackupSyncGui.Views;

/// <summary>
/// Selection rule editor with two ways in: pick files and folders in a tree that colours every
/// entry by what the rules do to it, or type the rules as text. Both edit the same rule list, and
/// the estimate under the tree counts what the current rules would actually copy.
/// </summary>
public partial class InteractiveFilterEditorControl : UserControl
{
    private static readonly Brush IncludeBackground = Frozen(Color.FromRgb(0x1B, 0x33, 0x24));
    private static readonly Brush ExcludeBackground = Frozen(Color.FromRgb(0x3A, 0x21, 0x26));
    private static readonly Brush LinkBackground = Frozen(Color.FromRgb(0x2A, 0x26, 0x40));
    private static readonly Brush HoverBackground = Frozen(Color.FromRgb(0x26, 0x26, 0x2D));
    private static readonly Brush IncludeForeground = Frozen(Color.FromRgb(0x8C, 0xE0, 0xA2));
    private static readonly Brush ExcludeForeground = Frozen(Color.FromRgb(0xF0, 0x90, 0x90));
    private static readonly Brush LinkForeground = Frozen(Color.FromRgb(0xB4, 0xAA, 0xF0));
    private static readonly Brush DimForeground = Frozen(Color.FromRgb(0x6E, 0x6E, 0x7A));
    private static readonly Brush NormalForeground = Frozen(Color.FromRgb(0xE9, 0xE9, 0xEE));
    private static readonly Brush TransparentBrush = Frozen(Colors.Transparent);

    private readonly List<SelectionRule> _rules = new List<SelectionRule>();
    private readonly List<string> _comments = new List<string>();
    private readonly HashSet<string> _expanded = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _marked = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, SourceTreeListing> _listings = new Dictionary<string, SourceTreeListing>(StringComparer.OrdinalIgnoreCase);
    private readonly List<FilterRowView> _rows = new List<FilterRowView>();

    private readonly DispatcherTimer _previewTimer = new DispatcherTimer();

    private SelectionRuleMatcher _matcher = new SelectionRuleMatcher(Array.Empty<SelectionRule>());
    private string _sourceFolder = string.Empty;
    private string _initialRulesText = string.Empty;
    private string _markAnchor = string.Empty;
    private string _lastCycleRelative = string.Empty;
    private SelectionRule? _lastCyclePreviousRule;
    private SyncPreview? _preview;
    private CancellationTokenSource? _previewCancellation;
    private int _previewGeneration;
    private bool _rawMode;
    private bool _loaded;

    public InteractiveFilterEditorControl()
    {
        InitializeComponent();

        _previewTimer.Interval = TimeSpan.FromMilliseconds(400);
        _previewTimer.Tick += PreviewTimer_Tick;

        RawEditor.SaveRequested += RawEditor_SaveRequested;
        Loaded += InteractiveFilterEditorControl_Loaded;
        PreviewKeyDown += InteractiveFilterEditorControl_PreviewKeyDown;

        UpdateModeButtons();
    }

    /// <summary>Raised when the user presses Ctrl+S inside either editor.</summary>
    public event EventHandler? SaveRequested;

    /// <summary>The folder the rules apply to. Without one the picker has nothing to show.</summary>
    public string SourceFolder
    {
        get => _sourceFolder;
        set
        {
            string normalized = (value ?? string.Empty).Trim();
            if (string.Equals(normalized, _sourceFolder, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }
            _sourceFolder = normalized;
            if (_loaded)
            {
                _listings.Clear();
                _expanded.Clear();
                _marked.Clear();
                RebuildTree();
                SchedulePreview(immediate: true);
            }
        }
    }

    /// <summary>Rule text in the same shape backup_setup.txt uses; the raw editor edits it directly.</summary>
    public string RulesText
    {
        get => _rawMode ? RawEditor.RulesText : SerializeRules();
        set
        {
            _initialRulesText = value ?? string.Empty;
            if (_loaded)
            {
                LoadRulesFromText(_initialRulesText);
            }
        }
    }

    public void FocusEditor()
    {
        if (_rawMode)
        {
            RawEditor.FocusEditor();
            return;
        }
        NewRuleTextBox.Focus();
    }

    /// <summary>
    /// The lines to save. Both modes go through the same parser the configuration writer uses, so
    /// nothing that looks right here can be rejected when the file is written.
    /// </summary>
    public bool TryGetRules(out List<string> ruleLines, out string error)
    {
        string text = _rawMode ? RawEditor.RulesText : SerializeRules();
        return ConfigurationFileService.TryParseRules(text, out ruleLines, out error);
    }

    // ── Lifecycle ────────────────────────────────────────────────────────────

    private void InteractiveFilterEditorControl_Loaded(object sender, RoutedEventArgs e)
    {
        if (_loaded)
        {
            return;
        }
        _loaded = true;
        LoadRulesFromText(_initialRulesText);
    }

    private void InteractiveFilterEditorControl_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        // The raw editor raises the same request from its own text box, so only the picked
        // mode is served here.
        if (_rawMode)
        {
            return;
        }
        if (e.Key == Key.S && (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control)
        {
            e.Handled = true;
            SaveRequested?.Invoke(this, EventArgs.Empty);
        }
    }

    private void RawEditor_SaveRequested(object? sender, EventArgs e)
    {
        SaveRequested?.Invoke(this, EventArgs.Empty);
    }

    private void LoadRulesFromText(string text)
    {
        _rules.Clear();
        _comments.Clear();
        SelectionRule.ParseLines(SplitLines(text), _rules, _comments);
        _lastCycleRelative = string.Empty;
        _lastCyclePreviousRule = null;
        UpdateRuleList();
        RebuildTree();
        SchedulePreview(immediate: true);
    }

    private static IEnumerable<string> SplitLines(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return Array.Empty<string>();
        }
        return text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
    }

    private string SerializeRules()
    {
        List<string> lines = new List<string>(_comments.Count + _rules.Count);
        lines.AddRange(_comments);
        foreach (SelectionRule rule in _rules)
        {
            lines.Add(rule.Line);
        }
        return string.Join(Environment.NewLine, lines);
    }

    // ── Mode switch ──────────────────────────────────────────────────────────

    private void PickedMode_Click(object sender, RoutedEventArgs e)
    {
        if (!_rawMode)
        {
            return;
        }
        string text = RawEditor.RulesText;
        if (!ConfigurationFileService.TryParseRules(text, out List<string> _, out string error))
        {
            SetStatus(error, isError: true);
            RawEditor.FocusEditor();
            return;
        }
        _rawMode = false;
        LoadRulesFromText(text);
        RawEditor.Visibility = Visibility.Collapsed;
        PickedPanel.Visibility = Visibility.Visible;
        UpdateModeButtons();
    }

    private void RawMode_Click(object sender, RoutedEventArgs e)
    {
        if (_rawMode)
        {
            return;
        }
        _rawMode = true;
        RawEditor.RulesText = SerializeRules();
        RawEditor.Visibility = Visibility.Visible;
        PickedPanel.Visibility = Visibility.Collapsed;
        UpdateModeButtons();
        RawEditor.FocusEditor();
    }

    private void UpdateModeButtons()
    {
        Style accent = (Style)FindResource("AccentButtonStyle");
        Style normal = (Style)FindResource("ButtonBaseStyle");
        PickedModeButton.Style = _rawMode ? normal : accent;
        RawModeButton.Style = _rawMode ? accent : normal;
    }

    // ── Rules list ───────────────────────────────────────────────────────────

    private void UpdateRuleList()
    {
        RulesListBox.Items.Clear();
        foreach (SelectionRule rule in _rules)
        {
            RulesListBox.Items.Add(BuildRuleRow(rule));
        }
        RulesCaptionTextBlock.Text = _rules.Count switch
        {
            0 => "Rules — none yet, every file is included",
            1 => "Rules — 1 rule",
            _ => "Rules — " + _rules.Count.ToString(CultureInfo.CurrentCulture) + " rules"
        };
    }

    private Border BuildRuleRow(SelectionRule rule)
    {
        Border border = new Border
        {
            Tag = rule,
            Padding = new Thickness(2, 1, 2, 1),
            Background = TransparentBrush
        };

        Grid grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(18) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        TextBlock sign = new TextBlock
        {
            Text = rule.Sign.ToString(),
            FontFamily = new FontFamily("Consolas"),
            FontWeight = FontWeights.Bold,
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = ForegroundForKind(rule.Kind)
        };
        Grid.SetColumn(sign, 0);
        grid.Children.Add(sign);

        TextBlock pattern = new TextBlock
        {
            Text = rule.Pattern,
            FontFamily = new FontFamily("Consolas"),
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Foreground = rule.Kind == SelectionRuleKind.Exclude ? ExcludeForeground : NormalForeground
        };
        Grid.SetColumn(pattern, 1);
        grid.Children.Add(pattern);

        TextBlock kind = new TextBlock
        {
            Text = rule.KindLabel,
            FontSize = 11,
            Margin = new Thickness(8, 0, 2, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = DimForeground
        };
        Grid.SetColumn(kind, 2);
        grid.Children.Add(kind);

        border.Child = grid;
        return border;
    }

    private static Brush ForegroundForKind(SelectionRuleKind kind)
    {
        return kind switch
        {
            SelectionRuleKind.Include => IncludeForeground,
            SelectionRuleKind.Exclude => ExcludeForeground,
            _ => LinkForeground
        };
    }

    private void AddRule_Click(object sender, RoutedEventArgs e)
    {
        AddRuleFromTextBox();
    }

    private void NewRuleTextBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            AddRuleFromTextBox();
        }
    }

    private void AddRuleFromTextBox()
    {
        if (!SelectionRule.TryCreate(NewRuleTextBox.Text, out SelectionRule? rule, out string error) || rule is null)
        {
            SetStatus(error, isError: true);
            NewRuleTextBox.Focus();
            return;
        }

        foreach (SelectionRule existing in _rules)
        {
            if (existing.Kind == rule.Kind && string.Equals(existing.Pattern, rule.Pattern, StringComparison.OrdinalIgnoreCase))
            {
                SetStatus("That rule is already in the list.", isError: false);
                NewRuleTextBox.SelectAll();
                return;
            }
        }

        _rules.Add(rule);
        NewRuleTextBox.Text = string.Empty;
        RulesChanged();
        RulesListBox.SelectedIndex = RulesListBox.Items.Count - 1;
        RulesListBox.ScrollIntoView(RulesListBox.Items[RulesListBox.Items.Count - 1]);
        SetStatus("Added " + rule.Line, isError: false);
        NewRuleTextBox.Focus();
    }

    private void RemoveRule_Click(object sender, RoutedEventArgs e)
    {
        RemoveSelectedRules();
    }

    private void RemoveSelectedRules()
    {
        List<SelectionRule> doomed = new List<SelectionRule>();
        foreach (object? item in RulesListBox.SelectedItems)
        {
            if (item is Border border && border.Tag is SelectionRule rule)
            {
                doomed.Add(rule);
            }
        }
        if (doomed.Count == 0)
        {
            SetStatus("Select a rule in the list first.", isError: true);
            return;
        }
        foreach (SelectionRule rule in doomed)
        {
            _rules.Remove(rule);
        }
        RulesChanged();
        SetStatus(doomed.Count == 1 ? "Removed a rule." : "Removed " + doomed.Count + " rules.", isError: false);
    }

    // ── Tree ─────────────────────────────────────────────────────────────────

    private void RebuildTree()
    {
        double offset = TreeScrollViewer.VerticalOffset;
        TreePanel.Children.Clear();
        _rows.Clear();

        if (string.IsNullOrEmpty(_sourceFolder))
        {
            TreePanel.Children.Add(BuildMessageRow("Choose a source folder to pick files from.", 0));
        }
        else if (!Directory.Exists(_sourceFolder))
        {
            TreePanel.Children.Add(BuildMessageRow("This folder does not exist: " + _sourceFolder, 0));
        }
        else
        {
            AppendFolder(TreePanel, string.Empty, 0);
        }

        RefreshRowVisuals();
        if (offset > 0)
        {
            Dispatcher.BeginInvoke(new Action(() => TreeScrollViewer.ScrollToVerticalOffset(offset)), DispatcherPriority.Background);
        }
    }

    private void AppendFolder(Panel panel, string relativePath, int depth)
    {
        SourceTreeListing listing = GetListing(relativePath);
        if (listing.Error is not null)
        {
            panel.Children.Add(BuildMessageRow(listing.Error, depth));
        }

        foreach (SourceTreeEntry entry in listing.Entries)
        {
            panel.Children.Add(BuildRow(entry, depth));
            if (entry.IsDirectory && !entry.IsReparsePoint && _expanded.Contains(entry.RelativePath))
            {
                AppendFolder(panel, entry.RelativePath, depth + 1);
            }
        }
    }

    private SourceTreeListing GetListing(string relativePath)
    {
        if (_listings.TryGetValue(relativePath, out SourceTreeListing? cached))
        {
            return cached;
        }
        SourceTreeListing listing = SourceTreeService.GetChildren(_sourceFolder, relativePath);
        _listings[relativePath] = listing;
        return listing;
    }

    private TextBlock BuildMessageRow(string message, int depth)
    {
        return new TextBlock
        {
            Text = message,
            Margin = new Thickness(depth * 14 + 10, 4, 10, 4),
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            Foreground = DimForeground
        };
    }

    private Border BuildRow(SourceTreeEntry entry, int depth)
    {
        Grid grid = new Grid { Height = 22 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(depth * 14) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(16) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(18) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        // A real button, so clicking the arrow expands instead of cycling the entry: ButtonBase
        // marks the mouse down as handled, which keeps the row handler out of it.
        Button expander = new Button
        {
            Style = (Style)FindResource("SubtleButtonStyle"),
            Width = 16,
            Height = 18,
            Padding = new Thickness(0),
            FontFamily = new FontFamily("Segoe MDL2 Assets"),
            FontSize = 10,
            Focusable = false,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center,
            Foreground = DimForeground
        };
        Grid.SetColumn(expander, 1);
        if (entry.IsDirectory && !entry.IsReparsePoint)
        {
            expander.Click += (_, _) => ToggleExpanded(entry.RelativePath);
            grid.Children.Add(expander);
        }

        TextBlock glyph = new TextBlock
        {
            Text = entry.IsDirectory ? "\uE8B7" : "\uE7C3",
            FontFamily = new FontFamily("Segoe MDL2 Assets"),
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center,
            Foreground = DimForeground
        };
        Grid.SetColumn(glyph, 2);
        grid.Children.Add(glyph);

        TextBlock name = new TextBlock
        {
            Text = entry.DisplayName,
            Margin = new Thickness(4, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Foreground = NormalForeground
        };
        Grid.SetColumn(name, 3);
        grid.Children.Add(name);

        TextBlock badge = new TextBlock
        {
            FontSize = 11,
            Margin = new Thickness(8, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = DimForeground
        };
        Grid.SetColumn(badge, 4);
        grid.Children.Add(badge);

        TextBlock size = new TextBlock
        {
            FontSize = 11,
            Margin = new Thickness(10, 0, 8, 0),
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Right,
            Foreground = DimForeground
        };
        Grid.SetColumn(size, 5);
        grid.Children.Add(size);

        Border row = new Border
        {
            Background = TransparentBrush,
            BorderBrush = TransparentBrush,
            BorderThickness = new Thickness(3, 0, 0, 0),
            Child = grid,
            Cursor = Cursors.Hand,
            ToolTip = entry.RelativePath
        };

        FilterRowView view = new FilterRowView(entry, row, name, badge, size, expander);
        row.Tag = view;
        row.MouseLeftButtonDown += Row_MouseLeftButtonDown;
        row.MouseRightButtonUp += Row_MouseRightButtonUp;
        row.MouseEnter += Row_MouseEnter;
        row.MouseLeave += Row_MouseLeave;
        _rows.Add(view);
        return row;
    }

    private void Row_MouseEnter(object sender, MouseEventArgs e)
    {
        if (sender is Border row && row.Tag is FilterRowView view)
        {
            view.Hovered = true;
            ApplyRowVisual(view);
        }
    }

    private void Row_MouseLeave(object sender, MouseEventArgs e)
    {
        if (sender is Border row && row.Tag is FilterRowView view)
        {
            view.Hovered = false;
            ApplyRowVisual(view);
        }
    }

    private void Row_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is not Border row || row.Tag is not FilterRowView view)
        {
            return;
        }

        if (IsInsideButton(e.OriginalSource as DependencyObject))
        {
            return;
        }

        if (e.ClickCount >= 2)
        {
            // The first click of this double click already cycled the entry. Take that back and
            // let a double click mean expand/collapse, the way a folder tree usually behaves.
            if (_lastCycleRelative.Length > 0 && string.Equals(_lastCycleRelative, view.Entry.RelativePath, StringComparison.OrdinalIgnoreCase))
            {
                RestoreRule(view.Entry.RelativePath, _lastCyclePreviousRule);
                _lastCycleRelative = string.Empty;
                _lastCyclePreviousRule = null;
            }
            if (view.Entry.IsDirectory)
            {
                ToggleExpanded(view.Entry.RelativePath);
            }
            e.Handled = true;
            return;
        }

        bool control = (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control;
        bool shift = (Keyboard.Modifiers & ModifierKeys.Shift) == ModifierKeys.Shift;
        if (control || shift)
        {
            if (shift && _markAnchor.Length > 0)
            {
                MarkRange(_markAnchor, view.Entry.RelativePath);
            }
            else
            {
                ToggleMark(view.Entry.RelativePath);
            }
            _markAnchor = view.Entry.RelativePath;
            UpdateMarkHighlights();
            e.Handled = true;
            return;
        }

        SelectionRule? previous = FindExactRule(view.Entry.RelativePath);
        _lastCycleRelative = view.Entry.RelativePath;
        _lastCyclePreviousRule = previous;
        CycleEntry(previous, view.Entry.RelativePath);
        e.Handled = true;
    }

    private static bool IsInsideButton(DependencyObject? source)
    {
        DependencyObject? current = source;
        while (current is not null)
        {
            if (current is Button)
            {
                return true;
            }
            try
            {
                current = VisualTreeHelper.GetParent(current);
            }
            catch (InvalidOperationException)
            {
                // A non-visual content element (a Run, for instance) ends the walk.
                return false;
            }
        }
        return false;
    }

    private void Row_MouseRightButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (sender is not Border row || row.Tag is not FilterRowView view)
        {
            return;
        }

        List<SourceTreeEntry> targets = TargetEntriesOf(view.Entry);
        ContextMenu menu = BuildRowMenu(view.Entry, targets);
        menu.PlacementTarget = row;
        menu.Placement = PlacementMode.MousePoint;
        menu.IsOpen = true;
        e.Handled = true;
    }

    private List<SourceTreeEntry> TargetEntriesOf(SourceTreeEntry entry)
    {
        List<SourceTreeEntry> targets = new List<SourceTreeEntry>();
        if (_marked.Count > 1 && _marked.Contains(entry.RelativePath))
        {
            foreach (FilterRowView view in _rows)
            {
                if (_marked.Contains(view.Entry.RelativePath))
                {
                    targets.Add(view.Entry);
                }
            }
        }
        if (targets.Count == 0)
        {
            targets.Add(entry);
        }
        return targets;
    }

    private ContextMenu BuildRowMenu(SourceTreeEntry entry, List<SourceTreeEntry> targets)
    {
        ContextMenu menu = new ContextMenu();
        string suffix = targets.Count == 1 ? string.Empty : " — all " + targets.Count.ToString(CultureInfo.CurrentCulture) + " marked";

        MenuItem header = new MenuItem
        {
            Header = targets.Count == 1 ? entry.DisplayName : targets.Count.ToString(CultureInfo.CurrentCulture) + " marked entries",
            IsEnabled = false
        };
        menu.Items.Add(header);
        menu.Items.Add(new Separator());

        MenuItem include = new MenuItem { Header = "Include this path" + suffix };
        include.Click += (_, _) => ApplyKind(targets, SelectionRuleKind.Include);
        menu.Items.Add(include);

        MenuItem skip = new MenuItem { Header = "Skip this path" + suffix };
        skip.Click += (_, _) => ApplyKind(targets, SelectionRuleKind.Exclude);
        menu.Items.Add(skip);

        bool anyRule = false;
        foreach (SourceTreeEntry target in targets)
        {
            if (FindExactRule(target.RelativePath) is not null)
            {
                anyRule = true;
                break;
            }
        }
        MenuItem clear = new MenuItem { Header = "Remove the rule for this path" + suffix, IsEnabled = anyRule };
        clear.Click += (_, _) => RemoveRulesFor(targets);
        menu.Items.Add(clear);

        List<string> extensions = DistinctExtensions(targets);
        if (extensions.Count > 0)
        {
            menu.Items.Add(new Separator());
            string label = extensions.Count == 1
                ? "Use the extension " + extensions[0] + " as a filter"
                : "Use " + extensions.Count.ToString(CultureInfo.CurrentCulture) + " extensions as filters (" + string.Join(" ", extensions) + ")";

            MenuItem extensionInclude = new MenuItem { Header = label + " — include" };
            extensionInclude.Click += (_, _) => ApplyExtensionFilters(extensions, SelectionRuleKind.Include);
            menu.Items.Add(extensionInclude);

            MenuItem extensionSkip = new MenuItem { Header = label + " — skip" };
            extensionSkip.Click += (_, _) => ApplyExtensionFilters(extensions, SelectionRuleKind.Exclude);
            menu.Items.Add(extensionSkip);
        }

        menu.Items.Add(new Separator());
        MenuItem open = new MenuItem { Header = "Show in Explorer" };
        open.Click += (_, _) => ShowInExplorer(entry);
        menu.Items.Add(open);
        return menu;
    }

    private void ShowInExplorer(SourceTreeEntry entry)
    {
        try
        {
            string fullPath = Path.Combine(_sourceFolder, entry.RelativePath.Replace('/', Path.DirectorySeparatorChar));
            if (entry.IsDirectory)
            {
                ShellInterop.OpenFolder(fullPath);
            }
            else
            {
                ShellInterop.SelectFileInExplorer(fullPath);
            }
        }
        catch (Exception exception)
        {
            SetStatus(exception.Message, isError: true);
        }
    }

    private static List<string> DistinctExtensions(List<SourceTreeEntry> targets)
    {
        List<string> extensions = new List<string>();
        foreach (SourceTreeEntry target in targets)
        {
            if (target.IsDirectory || target.Extension.Length == 0)
            {
                continue;
            }
            if (!extensions.Contains(target.Extension))
            {
                extensions.Add(target.Extension);
            }
        }
        extensions.Sort(StringComparer.OrdinalIgnoreCase);
        return extensions;
    }

    private void ApplyExtensionFilters(List<string> extensions, SelectionRuleKind kind)
    {
        int added = 0;
        foreach (string extension in extensions)
        {
            string pattern = "*" + extension;
            bool known = false;
            foreach (SelectionRule rule in _rules)
            {
                if (rule.Kind == kind && string.Equals(rule.Pattern, pattern, StringComparison.OrdinalIgnoreCase))
                {
                    known = true;
                    break;
                }
            }
            if (known)
            {
                continue;
            }
            _rules.Add(new SelectionRule(kind, pattern));
            added++;
        }
        RulesChanged();
        SetStatus(added == 0
            ? "Those extension filters were already in the list."
            : "Added " + added.ToString(CultureInfo.CurrentCulture) + " extension filter" + (added == 1 ? string.Empty : "s") + ".", isError: false);
    }

    private void CycleEntry(SelectionRule? existing, string relativePath)
    {
        if (existing is null)
        {
            SetExactRule(relativePath, SelectionRuleKind.Include);
        }
        else if (existing.Kind == SelectionRuleKind.Include)
        {
            SetExactRule(relativePath, SelectionRuleKind.Exclude);
        }
        else
        {
            // A skip rule and a $ link rule both clear on the third click; a link rule is never
            // turned into something else, because that would silently change what the sync writes.
            RemoveExactRule(relativePath);
        }
        RulesChanged();
    }

    private void RestoreRule(string relativePath, SelectionRule? previous)
    {
        if (previous is null)
        {
            RemoveExactRule(relativePath);
        }
        else
        {
            SetExactRule(relativePath, previous.Kind);
        }
        RulesChanged();
    }

    private void ApplyKind(List<SourceTreeEntry> targets, SelectionRuleKind kind)
    {
        foreach (SourceTreeEntry target in targets)
        {
            SetExactRule(target.RelativePath, kind);
        }
        RulesChanged();
        SetStatus(kind == SelectionRuleKind.Include
            ? "Included " + targets.Count.ToString(CultureInfo.CurrentCulture) + " entr" + (targets.Count == 1 ? "y" : "ies") + "."
            : "Skipped " + targets.Count.ToString(CultureInfo.CurrentCulture) + " entr" + (targets.Count == 1 ? "y" : "ies") + ".", isError: false);
    }

    private void RemoveRulesFor(List<SourceTreeEntry> targets)
    {
        foreach (SourceTreeEntry target in targets)
        {
            RemoveExactRule(target.RelativePath);
        }
        RulesChanged();
    }

    private void IncludeMarked_Click(object sender, RoutedEventArgs e)
    {
        ApplyToMarked(SelectionRuleKind.Include);
    }

    private void ExcludeMarked_Click(object sender, RoutedEventArgs e)
    {
        ApplyToMarked(SelectionRuleKind.Exclude);
    }

    private void ApplyToMarked(SelectionRuleKind kind)
    {
        List<SourceTreeEntry> marked = MarkedEntries();
        if (marked.Count == 0)
        {
            SetStatus("Ctrl+click entries in the tree to mark them first.", isError: true);
            return;
        }
        ApplyKind(marked, kind);
    }

    private List<SourceTreeEntry> MarkedEntries()
    {
        List<SourceTreeEntry> marked = new List<SourceTreeEntry>();
        foreach (FilterRowView view in _rows)
        {
            if (_marked.Contains(view.Entry.RelativePath))
            {
                marked.Add(view.Entry);
            }
        }
        return marked;
    }

    private void ClearMarks_Click(object sender, RoutedEventArgs e)
    {
        _marked.Clear();
        _markAnchor = string.Empty;
        UpdateMarkHighlights();
    }

    private void ToggleMark(string relativePath)
    {
        if (!_marked.Remove(relativePath))
        {
            _marked.Add(relativePath);
        }
    }

    private void MarkRange(string fromRelative, string toRelative)
    {
        int start = -1;
        int end = -1;
        for (int index = 0; index < _rows.Count; index++)
        {
            string relative = _rows[index].Entry.RelativePath;
            if (start < 0 && string.Equals(relative, fromRelative, StringComparison.OrdinalIgnoreCase))
            {
                start = index;
            }
            if (string.Equals(relative, toRelative, StringComparison.OrdinalIgnoreCase))
            {
                end = index;
            }
        }
        if (start < 0 || end < 0)
        {
            return;
        }
        if (start > end)
        {
            int swap = start;
            start = end;
            end = swap;
        }
        for (int index = start; index <= end; index++)
        {
            _marked.Add(_rows[index].Entry.RelativePath);
        }
    }

    private void UpdateMarkHighlights()
    {
        foreach (FilterRowView view in _rows)
        {
            ApplyRowVisual(view);
        }
    }

    // ── Rule list operations ─────────────────────────────────────────────────

    private SelectionRule? FindExactRule(string relativePath)
    {
        foreach (SelectionRule rule in _rules)
        {
            if (rule.IsExactPath && string.Equals(rule.Pattern, relativePath, StringComparison.OrdinalIgnoreCase))
            {
                return rule;
            }
        }
        return null;
    }

    private void SetExactRule(string relativePath, SelectionRuleKind kind)
    {
        for (int index = 0; index < _rules.Count; index++)
        {
            SelectionRule rule = _rules[index];
            if (rule.IsExactPath && string.Equals(rule.Pattern, relativePath, StringComparison.OrdinalIgnoreCase))
            {
                if (rule.Kind != kind)
                {
                    _rules[index] = rule.WithKind(kind);
                }
                return;
            }
        }
        _rules.Add(new SelectionRule(kind, relativePath));
    }

    private void RemoveExactRule(string relativePath)
    {
        for (int index = _rules.Count - 1; index >= 0; index--)
        {
            SelectionRule rule = _rules[index];
            if (rule.IsExactPath && string.Equals(rule.Pattern, relativePath, StringComparison.OrdinalIgnoreCase))
            {
                _rules.RemoveAt(index);
            }
        }
    }

    private void RulesChanged()
    {
        UpdateRuleList();
        RefreshRowVisuals();
        SchedulePreview(immediate: false);
    }

    // ── Expansion ────────────────────────────────────────────────────────────

    private void ToggleExpanded(string relativePath)
    {
        if (!_expanded.Remove(relativePath))
        {
            _expanded.Add(relativePath);
        }
        RebuildTree();
    }

    private void ExpandAll_Click(object sender, RoutedEventArgs e)
    {
        int budget = 4000;
        ExpandRecursive(string.Empty, ref budget);
        RebuildTree();
        SetStatus(budget <= 0 ? "Stopped expanding after 4000 rows; open the rest by hand." : "Expanded every folder.", isError: budget <= 0);
    }

    private void CollapseAll_Click(object sender, RoutedEventArgs e)
    {
        _expanded.Clear();
        RebuildTree();
    }

    private void ExpandRecursive(string relativePath, ref int budget)
    {
        foreach (SourceTreeEntry entry in GetListing(relativePath).Entries)
        {
            if (!entry.IsDirectory || entry.IsReparsePoint)
            {
                continue;
            }
            if (budget <= 0)
            {
                return;
            }
            budget--;
            _expanded.Add(entry.RelativePath);
            ExpandRecursive(entry.RelativePath, ref budget);
        }
    }

    private void Rescan_Click(object sender, RoutedEventArgs e)
    {
        _listings.Clear();
        RebuildTree();
        SchedulePreview(immediate: true);
        SetStatus("Read the source folder again.", isError: false);
    }

    // ── Adding files with a picker ───────────────────────────────────────────

    private void AddFiles_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrEmpty(_sourceFolder) || !Directory.Exists(_sourceFolder))
        {
            SetStatus("Choose a source folder first.", isError: true);
            return;
        }

        Microsoft.Win32.OpenFileDialog dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Add files to sync",
            Multiselect = true,
            InitialDirectory = _sourceFolder,
            Filter = "All files (*.*)|*.*",
            CheckFileExists = true
        };
        if (dialog.ShowDialog(Window.GetWindow(this)) != true)
        {
            return;
        }

        int added = 0;
        List<string> outside = new List<string>();
        foreach (string file in dialog.FileNames)
        {
            string? relative = ToRelativePath(file);
            if (relative is null)
            {
                outside.Add(file);
                continue;
            }
            SetExactRule(relative, SelectionRuleKind.Include);
            added++;
        }

        RulesChanged();
        if (outside.Count == 0)
        {
            SetStatus("Included " + added.ToString(CultureInfo.CurrentCulture) + " file" + (added == 1 ? string.Empty : "s") + ".", isError: false);
            return;
        }
        SetStatus("Included " + added.ToString(CultureInfo.CurrentCulture) + " file(s); " + outside.Count.ToString(CultureInfo.CurrentCulture) +
                  " file(s) are outside the source folder and were ignored.", isError: true);
    }

    private string? ToRelativePath(string fullPath)
    {
        string root = _sourceFolder.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string trimmed = fullPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (trimmed.Length <= root.Length || !trimmed.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }
        return trimmed.Substring(root.Length + 1).Replace('\\', '/');
    }

    // ── Row visuals ──────────────────────────────────────────────────────────

    private void RefreshRowVisuals()
    {
        _matcher = new SelectionRuleMatcher(_rules);
        foreach (FilterRowView view in _rows)
        {
            ApplyRowVisual(view, _matcher);
        }
    }

    private void ApplyRowVisual(FilterRowView view)
    {
        ApplyRowVisual(view, _matcher);
    }

    private void ApplyRowVisual(FilterRowView view, SelectionRuleMatcher matcher)
    {
        string relative = view.Entry.RelativePath;
        SelectionRule? exact = FindExactRule(relative);

        bool selected;
        string badgeText;
        Brush nameBrush;
        Brush badgeBrush;
        Brush background;

        if (exact is not null)
        {
            nameBrush = ForegroundForKind(exact.Kind);
            badgeBrush = nameBrush;
            background = exact.Kind switch
            {
                SelectionRuleKind.Include => IncludeBackground,
                SelectionRuleKind.Exclude => ExcludeBackground,
                _ => LinkBackground
            };
            badgeText = exact.Sign + " " + exact.KindLabel;
            selected = exact.Kind == SelectionRuleKind.Include;
            if (!view.Entry.IsDirectory && exact.Kind != SelectionRuleKind.Link)
            {
                // A rule on one file loses against a rule on a folder above it, and a clicked
                // entry that stays excluded anyway would otherwise look like it worked.
                bool effective = matcher.IsSelected(relative);
                if (exact.Kind == SelectionRuleKind.Include && !effective)
                {
                    badgeText = "+ include — still skipped";
                    badgeBrush = ExcludeForeground;
                }
                else if (exact.Kind == SelectionRuleKind.Exclude && effective)
                {
                    badgeText = "- skip — still copied";
                    badgeBrush = IncludeForeground;
                }
            }
        }
        else
        {
            background = TransparentBrush;
            badgeBrush = DimForeground;
            if (view.Entry.IsReparsePoint)
            {
                selected = false;
                nameBrush = ExcludeForeground;
                badgeText = "$ link needed";
            }
            else if (view.Entry.IsDirectory)
            {
                if (_preview is not null && _preview.FolderHasSelection.TryGetValue(relative, out bool hasSelection))
                {
                    selected = hasSelection;
                }
                else
                {
                    selected = matcher.IsSelected(relative);
                }
                nameBrush = selected ? NormalForeground : DimForeground;
                badgeText = selected || _preview is null ? string.Empty : "nothing inside";
            }
            else
            {
                selected = matcher.IsSelected(relative);
                nameBrush = selected ? NormalForeground : DimForeground;
                badgeText = selected ? string.Empty : "not synced";
            }
        }

        if (view.Hovered)
        {
            background = HoverBackground;
        }
        view.Row.Background = background;
        view.Row.BorderBrush = _marked.Contains(relative) ? AccentBrushCache : TransparentBrush;
        view.Name.Foreground = nameBrush;
        view.Badge.Text = badgeText;
        view.Badge.Foreground = badgeBrush;
        view.Size.Text = SizeTextFor(view.Entry, relative);
        if (view.Entry.IsDirectory)
        {
            view.Expander.Content = _expanded.Contains(relative) ? "\uE70E" : "\uE70D";
        }
    }

    private string SizeTextFor(SourceTreeEntry entry, string relative)
    {
        if (!entry.IsDirectory)
        {
            return FormatBytes(entry.Length);
        }
        if (_preview is null || !_preview.FolderSelectedBytes.TryGetValue(relative, out long bytes))
        {
            return "…";
        }
        _preview.FolderSelectedFiles.TryGetValue(relative, out int files);
        return FormatBytes(bytes) + " · " + files.ToString("N0", CultureInfo.CurrentCulture);
    }

    private static readonly Brush AccentBrushCache = Frozen(Color.FromRgb(0x4C, 0x8D, 0xFF));

    private static Brush Frozen(Color color)
    {
        SolidColorBrush brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    internal static string FormatBytes(long bytes)
    {
        string[] units = { "B", "KB", "MB", "GB", "TB" };
        double value = bytes;
        int unit = 0;
        while (value >= 1024d && unit < units.Length - 1)
        {
            value /= 1024d;
            unit++;
        }
        if (unit == 0)
        {
            return bytes.ToString("N0", CultureInfo.CurrentCulture) + " B";
        }
        return value.ToString("0.##", CultureInfo.CurrentCulture) + " " + units[unit];
    }

    // ── Estimate ─────────────────────────────────────────────────────────────

    private void PreviewTimer_Tick(object? sender, EventArgs e)
    {
        _previewTimer.Stop();
        SchedulePreview(immediate: true);
    }

    private void Recalculate_Click(object sender, RoutedEventArgs e)
    {
        SchedulePreview(immediate: true);
    }

    private void SchedulePreview(bool immediate)
    {
        if (_rawMode)
        {
            return;
        }
        _previewTimer.Stop();
        if (string.IsNullOrEmpty(_sourceFolder) || !Directory.Exists(_sourceFolder))
        {
            _preview = null;
            SetStatus("No source folder to count.", isError: false);
            return;
        }
        if (!immediate)
        {
            _previewTimer.Start();
            return;
        }
        StartPreviewWork();
    }

    private void StartPreviewWork()
    {
        _previewCancellation?.Cancel();
        CancellationTokenSource cancellation = new CancellationTokenSource();
        _previewCancellation = cancellation;
        int generation = ++_previewGeneration;

        SetStatus("Counting what would sync…", isError: false);

        string root = _sourceFolder;
        SelectionRuleMatcher matcher = new SelectionRuleMatcher(_rules);
        CancellationToken token = cancellation.Token;
        Task.Run(() => SyncPreviewService.Build(root, matcher, token), token)
            .ContinueWith(task =>
            {
                if (generation != _previewGeneration)
                {
                    return;
                }
                if (task.IsCanceled)
                {
                    return;
                }
                if (task.IsFaulted)
                {
                    SetStatus(task.Exception?.GetBaseException().Message ?? "Counting the selection failed.", isError: true);
                    return;
                }

                _preview = task.Result;
                RefreshRowVisuals();
                ReportPreview();
            }, TaskScheduler.FromCurrentSynchronizationContext());
    }

    private void ReportPreview()
    {
        if (_preview is null)
        {
            return;
        }
        SyncPreview preview = _preview;
        string text = "Would sync " + preview.SelectedFiles.ToString("N0", CultureInfo.CurrentCulture) + " file" +
                      (preview.SelectedFiles == 1 ? string.Empty : "s") + ", " + FormatBytes(preview.SelectedBytes) +
                      " of " + preview.TotalFiles.ToString("N0", CultureInfo.CurrentCulture) + " files (" + FormatBytes(preview.TotalBytes) + ").";

        bool warning = false;
        if (preview.UncoveredLinks.Count > 0)
        {
            warning = true;
            text += " The engine stops on " + preview.UncoveredLinks.Count.ToString(CultureInfo.CurrentCulture) +
                    " link(s) no $ rule covers: " + string.Join(", ", preview.UncoveredLinks.GetRange(0, Math.Min(3, preview.UncoveredLinks.Count))) +
                    (preview.UncoveredLinks.Count > 3 ? "…" : string.Empty) + ".";
        }
        if (preview.Errors.Count > 0)
        {
            warning = true;
            text += " " + preview.Errors.Count.ToString(CultureInfo.CurrentCulture) + " folder(s) could not be read: " + preview.Errors[0];
        }
        SetStatus(text, warning);
    }

    private void SetStatus(string text, bool isError)
    {
        StatusTextBlock.Text = text;
        StatusTextBlock.Foreground = isError
            ? (Brush)FindResource("DangerBrush")
            : (Brush)FindResource("TextMutedBrush");
    }

    /// <summary>One visible tree row: the entry plus the parts that change when rules change.</summary>
    private sealed class FilterRowView
    {
        public FilterRowView(SourceTreeEntry entry, Border row, TextBlock name, TextBlock badge, TextBlock size, Button expander)
        {
            Entry = entry;
            Row = row;
            Name = name;
            Badge = badge;
            Size = size;
            Expander = expander;
        }

        public SourceTreeEntry Entry { get; }

        public Border Row { get; }

        public TextBlock Name { get; }

        public TextBlock Badge { get; }

        public TextBlock Size { get; }

        public Button Expander { get; }

        public bool Hovered { get; set; }
    }
}
