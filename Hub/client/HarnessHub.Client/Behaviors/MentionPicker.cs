using System.Collections;
using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using HarnessHub.Client.Controls;
using HarnessHub.Client.Data;
using HarnessHub.Client.ViewModels.Members;
using HarnessHub.Client.ViewModels.Resources;
using HarnessHub.Client.Localization;

namespace HarnessHub.Client.Behaviors;

/// <summary>
/// "@" suggestions for a composer: typing @ (optionally followed by part of a name) opens a list of
/// the group's friends above the caret; once something is typed, files under the group's folder
/// (<see cref="FolderProperty"/>) are offered too, fuzzy-matched by path. Up / Down move, Enter or
/// Tab inserts "@名字 " or "@相对/路径 ", Esc closes.
/// Keys that belong to an open IME composition are never taken, and the composer's send-on-Enter
/// yields while the list is open (see <see cref="ChatInput"/>).
/// </summary>
public static class MentionPicker
{
    public static readonly DependencyProperty MembersProperty = DependencyProperty.RegisterAttached(
        "Members",
        typeof(IEnumerable),
        typeof(MentionPicker),
        new PropertyMetadata(null, OnMembersChanged));

    public static IEnumerable? GetMembers(DependencyObject element) => (IEnumerable?)element.GetValue(MembersProperty);

    public static void SetMembers(DependencyObject element, IEnumerable? value) => element.SetValue(MembersProperty, value);

    /// <summary>The group's folder; when set, its files can be mentioned as "@相对/路径".</summary>
    public static readonly DependencyProperty FolderProperty = DependencyProperty.RegisterAttached(
        "Folder",
        typeof(string),
        typeof(MentionPicker),
        new PropertyMetadata(null, OnFolderChanged));

    public static string? GetFolder(DependencyObject element) => (string?)element.GetValue(FolderProperty);

    public static void SetFolder(DependencyObject element, string? value) => element.SetValue(FolderProperty, value);

    public static readonly DependencyProperty RemoteSourceProperty = DependencyProperty.RegisterAttached(
        "RemoteSource", typeof(RemoteResourceSource), typeof(MentionPicker),
        new PropertyMetadata(null, (element, _) =>
        {
            if (element.GetValue(StateProperty) is PickerState state) state.Refresh();
        }));

    public static RemoteResourceSource? GetRemoteSource(DependencyObject element) =>
        (RemoteResourceSource?)element.GetValue(RemoteSourceProperty);

    public static void SetRemoteSource(DependencyObject element, RemoteResourceSource? value) =>
        element.SetValue(RemoteSourceProperty, value);

    private static void OnFolderChanged(DependencyObject element, DependencyPropertyChangedEventArgs eventArgs)
    {
        // Start listing in the background so the first "@" already has files to offer.
        _ = LoadFolderAsync(element);
        if (element.GetValue(StateProperty) is PickerState state)
        {
            state.Refresh();
            state.Highlight();
        }
    }

    private static async Task LoadFolderAsync(DependencyObject element)
    {
        var folder = GetFolder(element);
        if (WorkspaceIndex.For(folder) is { } index)
        {
            await index.GetFilesAsync().ConfigureAwait(false);
            await element.Dispatcher.InvokeAsync(() =>
            {
                if (GetFolder(element) == folder && element.GetValue(StateProperty) is PickerState state)
                {
                    state.Highlight();
                }
            });
        }
    }

    /// <summary>Used by file-tree drops as well as completion; paths containing spaces are quoted.</summary>
    public static void InsertResource(TextBox textBox, string relativePath)
    {
        var prefix = textBox.SelectionStart > 0 && !char.IsWhiteSpace(textBox.Text[textBox.SelectionStart - 1]) ? " " : string.Empty;
        InsertSelection(textBox, prefix + ResourceMention(relativePath) + " ");
        textBox.Focus();
    }

    public static string ResourceMention(string relativePath) =>
        relativePath.Any(char.IsWhiteSpace) ? $"@\"{relativePath}\"" : $"@{relativePath}";

    private static void InsertSelection(TextBox textBox, string text)
    {
        var start = textBox.SelectionStart;
        textBox.SelectedText = text;
        textBox.Select(start + text.Length, 0);
    }

    /// <summary>
    /// The conversation whose non-active branches are offered after friends ("会话分支" group, §7.1). Picking one
    /// removes the typed "@…" and adds an inline chip to the composer instead of text.
    /// </summary>
    public static readonly DependencyProperty BranchSourceProperty = DependencyProperty.RegisterAttached(
        "BranchSource",
        typeof(ViewModels.GroupViewModel),
        typeof(MentionPicker),
        new PropertyMetadata(null, OnBranchSourceChanged));

    private static void OnBranchSourceChanged(DependencyObject element, DependencyPropertyChangedEventArgs eventArgs)
    {
        if (element.GetValue(StateProperty) is PickerState state)
        {
            state.AttachGroup(eventArgs.NewValue as ViewModels.GroupViewModel);
            state.Refresh();
        }
    }

    public static ViewModels.GroupViewModel? GetBranchSource(DependencyObject element) => (ViewModels.GroupViewModel?)element.GetValue(BranchSourceProperty);

    public static void SetBranchSource(DependencyObject element, ViewModels.GroupViewModel? value) => element.SetValue(BranchSourceProperty, value);

    /// <summary>Optional desktop UI host used for local Key Vault website settings shortcuts ("@key_vault.A").</summary>
    public static readonly DependencyProperty WebsiteSettingsHostProperty = DependencyProperty.RegisterAttached(
        "WebsiteSettingsHost",
        typeof(ViewModels.IChatHost),
        typeof(MentionPicker),
        new PropertyMetadata(null, (element, _) =>
        {
            if (element.GetValue(StateProperty) is PickerState state) state.Refresh();
        }));

    public static ViewModels.IChatHost? GetWebsiteSettingsHost(DependencyObject element) =>
        (ViewModels.IChatHost?)element.GetValue(WebsiteSettingsHostProperty);

    public static void SetWebsiteSettingsHost(DependencyObject element, ViewModels.IChatHost? value) =>
        element.SetValue(WebsiteSettingsHostProperty, value);

    private static readonly DependencyPropertyKey IsOpenPropertyKey = DependencyProperty.RegisterAttachedReadOnly(
        "IsOpen",
        typeof(bool),
        typeof(MentionPicker),
        new PropertyMetadata(false));

    /// <summary>True while the suggestion list is showing; Enter then picks instead of sending.</summary>
    public static readonly DependencyProperty IsOpenProperty = IsOpenPropertyKey.DependencyProperty;

    public static bool GetIsOpen(DependencyObject element) => (bool)element.GetValue(IsOpenProperty);

    private static readonly DependencyProperty StateProperty = DependencyProperty.RegisterAttached(
        "State",
        typeof(PickerState),
        typeof(MentionPicker));

    private static void OnMembersChanged(DependencyObject element, DependencyPropertyChangedEventArgs eventArgs)
    {
        if (element is not TextBox textBox)
        {
            return;
        }

        if (textBox.GetValue(StateProperty) is PickerState existing)
        {
            // New members: recognised names may have changed.
            existing.Highlight();
            existing.Refresh();
            return;
        }

        var state = new PickerState(textBox);
        textBox.SetValue(StateProperty, state);
        textBox.TextChanged += (_, _) =>
        {
            if (state.MayHaveQuery()) state.Refresh();
            state.Highlight();
        };
        textBox.Loaded += (_, _) =>
        {
            state.AttachHighlight();
            state.AttachGroup(GetBranchSource(textBox));
            state.Refresh();
        };
        textBox.SizeChanged += (_, _) => state.Highlight();
        textBox.AddHandler(ScrollViewer.ScrollChangedEvent, new ScrollChangedEventHandler((_, _) => state.Highlight()));
        if (textBox.IsLoaded)
        {
            state.AttachHighlight();
        }

        textBox.SelectionChanged += (_, _) =>
        {
            state.RefreshForCaret();

            // A selected mention falls back to the TextBox's own rendering so the selection shows.
            state.Highlight();
        };
        textBox.PreviewKeyDown += state.OnPreviewKeyDown;
        TextCompositionManager.AddPreviewTextInputUpdateHandler(textBox, state.OnCompositionChanged);
        TextCompositionManager.AddPreviewTextInputHandler(textBox, state.OnCompositionChanged);
        textBox.LostKeyboardFocus += (_, focus) =>
        {
            // Clicking an entry moves focus into the popup; anything else closes it.
            if (focus.NewFocus is not DependencyObject target || !state.Contains(target))
            {
                state.Close();
            }
        };
        textBox.Unloaded += (_, _) =>
        {
            state.Close();
            state.AttachGroup(null);
        };
    }

    private sealed class PickerState
    {
        private readonly TextBox textBox;
        private readonly Popup popup;
        private readonly ListBox list;
        private readonly TextBlock hint;
        private int anchor = -1;
        private MentionHighlightAdorner? highlight;
        private ColorEmojiAdorner? emoji;
        private int refreshVersion;
        private int closeVersion;
        private System.Windows.Threading.DispatcherOperation? highlightOperation;
        private bool highlightVisible;
        private ViewModels.GroupViewModel? observedGroup;

        public PickerState(TextBox textBox)
        {
            this.textBox = textBox;
            AttachGroup(GetBranchSource(textBox));
            list = new ListBox
            {
                ItemTemplate = (DataTemplate)Application.Current.FindResource("MentionItemTemplate"),
                Style = (Style)Application.Current.FindResource("MentionList"),
                Focusable = false
            };
            System.Windows.Automation.AutomationProperties.SetName(list, Loc.T("Chat.0010"));
            list.PreviewMouseLeftButtonUp += (_, args) =>
            {
                if (ItemsControl.ContainerFromElement(list, (DependencyObject)args.OriginalSource) is ListBoxItem item)
                {
                    Pick((MentionCandidate)item.DataContext);
                    args.Handled = true;
                }
            };

            hint = new TextBlock { Style = (Style)Application.Current.FindResource("Text.Caption"), Margin = new Thickness(10, 6, 10, 4) };
            LiveRegion.SetIsLive(hint, true);

            var panel = new DockPanel();
            DockPanel.SetDock(hint, Dock.Top);
            panel.Children.Add(hint);
            panel.Children.Add(list);

            popup = new Popup
            {
                Child = new Border { Style = (Style)Application.Current.FindResource("MentionPopupCard"), Child = panel },
                PlacementTarget = textBox,
                Placement = PlacementMode.Top,
                AllowsTransparency = true,
                StaysOpen = true,
                Focusable = false
            };
        }

        public void AttachHighlight()
        {
            if (highlight is not null || AdornerLayer.GetAdornerLayer(textBox) is not { } layer)
            {
                return;
            }

            // Friends and, once listed, the folder's files ("@client/Foo.cs") are both drawn as mentions.
            highlight = new MentionHighlightAdorner(textBox, () =>
            {
                var names = MentionText.NamesOf(GetMembers(textBox));
                if (WorkspaceIndex.For(GetFolder(textBox)) is { IsLoaded: true } index)
                {
                    return names.Concat(index.MentionNamesIn(textBox.Text)).OrderByDescending(name => name.Length).ToList();
                }

                return names;
            });
            layer.Add(highlight);
            // Colour emoji ride on the same refresh as mentions (text, scroll, layout).
            emoji = new ColorEmojiAdorner(textBox);
            layer.Add(emoji);
        }

        /// <summary>Redraws after layout, so character positions are current.</summary>
        public void Highlight()
        {
            var text = textBox.Text;
            var needed = text.IndexOf('@') >= 0 || ColorEmoji.MayContainEmoji(text);
            if (!needed && !highlightVisible && highlightOperation is null) return;
            highlightVisible = needed;
            if (highlightOperation is { Status: System.Windows.Threading.DispatcherOperationStatus.Pending }) return;
            highlightOperation = textBox.Dispatcher.BeginInvoke(() =>
            {
                highlightOperation = null;
                highlight?.InvalidateVisual();
                emoji?.InvalidateVisual();
            }, System.Windows.Threading.DispatcherPriority.Render);
        }

        public bool MayHaveQuery() => popup.IsOpen || textBox.Text.IndexOf('@') >= 0;

        public bool Contains(DependencyObject element) =>
            // Hyperlinks receive keyboard focus as ContentElements, not Visuals. They are
            // outside this picker; passing them to IsAncestorOf would crash the UI thread.
            popup.Child is { } child && (element == child || element is Visual && child.IsAncestorOf(element));

        public void Refresh() => _ = RefreshAsync();

        public void AttachGroup(ViewModels.GroupViewModel? next)
        {
            if (ReferenceEquals(observedGroup, next)) return;
            if (observedGroup is not null) observedGroup.PropertyChanged -= OnGroupPropertyChanged;
            observedGroup = next;
            if (observedGroup is not null) observedGroup.PropertyChanged += OnGroupPropertyChanged;
        }

        private void OnGroupPropertyChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName is not (nameof(ViewModels.GroupViewModel.SupportsBuiltinExtensionMentions)
                or nameof(ViewModels.GroupViewModel.SupportsUnifiedExtensions)))
            {
                return;
            }

            void RefreshIfOpen()
            {
                if (popup.IsOpen && textBox.IsLoaded) Refresh();
            }

            if (textBox.Dispatcher.CheckAccess()) RefreshIfOpen();
            else _ = textBox.Dispatcher.InvokeAsync(RefreshIfOpen);
        }

        public void RefreshForCaret()
        {
            if (!MayHaveQuery()) return;
            // TextChanged can arrive before the new caret position. Moving into an existing @ query
            // must discover it even while closed, but ordinary caret movement needs no candidate matching.
            if (popup.IsOpen || FindQuery() is not null) Refresh();
        }

        private async Task RefreshAsync()
        {
            var version = ++refreshVersion;
            if (!textBox.IsLoaded)
            {
                return;
            }

            // Uncommitted pinyin must not replace or dismiss an already-open candidate list.
            if (ChatInput.GetIsComposing(textBox))
            {
                return;
            }

            var query = FindQuery();
            if (query is null)
            {
                Close();
                return;
            }

            if (KeyVaultShortcutText.TryParseQuery(query, out var shortcutLabel))
            {
                var shortcutMatches = new List<MentionCandidate>();
                if (ResolveWebsiteSettingsHost()?.CanOpenWebsiteSettings == true)
                {
                    shortcutMatches.Add(MentionCandidate.ForKeyVaultShortcut(shortcutLabel));
                }

                ShowResult(shortcutMatches, query);
                return;
            }

            var matches = MatchMembers(query);
            AddExtensions(matches, query, version);
            if (version != refreshVersion)
            {
                return;
            }

            AddBranches(matches, query, version);
            if (version != refreshVersion)
            {
                return;
            }

            if (KeyVaultShortcutText.IsPrefixQuery(query) && ResolveWebsiteSettingsHost()?.CanOpenWebsiteSettings == true)
            {
                matches.Add(MentionCandidate.ForKeyVaultShortcut(null));
            }

            if (GetRemoteSource(textBox) is { } remote && query.Length > 0)
            {
                await FindRemoteMatchesAsync(remote, matches, query, version);
                return;
            }

            var index = WorkspaceIndex.For(GetFolder(textBox));
            if (index is not null && query.Length > 0)
            {
                // Keep keyboard handling active while a large directory is scanned, so Enter
                // cannot accidentally send the partially typed mention.
                ShowMatches(matches, query, loading: true);
                var resources = await index.GetResourcesAsync().ConfigureAwait(false);
                var paths = await Task.Run(() => resources
                    .TakeWhile(_ => version == Volatile.Read(ref refreshVersion))
                    .Select(path => (Path: path, Score: FuzzyPath.Score(query, path.TrimEnd('/'))))
                    .Where(scored => scored.Score is not null)
                    .OrderByDescending(scored => scored.Score)
                    .ThenBy(scored => scored.Path.Length)
                    .Select(scored => MentionCandidate.File(scored.Path))
                    .ToArray()).ConfigureAwait(false);
                await textBox.Dispatcher.InvokeAsync(() =>
                {
                    if (version != refreshVersion || FindQuery() != query || !textBox.IsLoaded || ChatInput.GetIsComposing(textBox))
                    {
                        return;
                    }

                    matches.AddRange(paths);
                    Highlight();
                    ShowResult(matches, query);
                });
                return;
            }

            if (version != refreshVersion)
            {
                return;
            }

            ShowResult(matches, query);
        }

        private async Task FindRemoteMatchesAsync(RemoteResourceSource source, List<MentionCandidate> matches, string query, int version)
        {
            ShowMatches(matches, query, loading: true);
            // Coalesce committed keystrokes before sending a request to the receiver.
            await Task.Delay(180);
            if (version != refreshVersion) return;
            if (!source.IsCurrent)
            {
                ShowResult(matches, query);
                return;
            }

            string? notice;
            try
            {
                var result = await source.FindMentionsAsync(query);
                matches.AddRange(result.Paths.Select(MentionCandidate.File));
                notice = result.Notice;
            }
            catch (OperationCanceledException)
            {
                if (version == refreshVersion) ShowResult(matches, query);
                return;
            }
            catch (IOException exception) { notice = exception.Message; }

            if (version != refreshVersion || !source.IsCurrent || GetRemoteSource(textBox) != source ||
                !textBox.IsLoaded || ChatInput.GetIsComposing(textBox) || FindQuery() != query)
            {
                return;
            }

            if (matches.Count == 0) notice ??= Loc.T("Chat.0011");
            ShowMatches(matches, query, loading: false, notice);
        }

        private void AddExtensions(List<MentionCandidate> matches, string query, int version)
        {
            if (GetBranchSource(textBox) is not { } group) return;
            if (!group.SupportsBuiltinExtensionMentions && !group.SupportsLocalExtensionMentions) return;

            bool MatchesQuery(ViewModels.Chat.ExtensionReferenceViewModel ext) =>
                query.Length == 0
                || ext.DisplayName.Contains(query, StringComparison.OrdinalIgnoreCase)
                || ext.ExtensionId.Contains(query, StringComparison.OrdinalIgnoreCase)
                || (ext.Description is { Length: > 0 } desc && desc.Contains(query, StringComparison.OrdinalIgnoreCase))
                || (ext.SourceLabel is { Length: > 0 } source && source.Contains(query, StringComparison.OrdinalIgnoreCase))
                || ext.KindLabel.Contains(query, StringComparison.OrdinalIgnoreCase);

            if (group.SupportsBuiltinExtensionMentions)
            {
                var builtins = ViewModels.Chat.ExtensionReferenceViewModel.BuiltinCandidates()
                    .Where(MatchesQuery)
                    .Take(20)
                    .ToList();
                for (var index = 0; index < builtins.Count; index++)
                    matches.Add(MentionCandidate.ForExtension(builtins[index], index == 0));
            }

            if (!group.SupportsLocalExtensionMentions) return;

            if (group.NeedsExtensionsRefresh && group.CanLoadExtensions)
            {
                var previousItems = group.AvailableExtensions;
                var loadTask = group.RefreshExtensionsIfNeededAsync();
                if (!loadTask.IsCompleted)
                {
                    _ = CompleteExtensionsLoadAsync(group, loadTask, previousItems, version);
                }
            }

            var available = group.AvailableExtensions;
            if (available.Count == 0) return;

            var mcps = available.Where(ext => ext.IsMcp && MatchesQuery(ext)).Take(20).ToList();
            var mcpDupes = mcps.GroupBy(ext => ext.DisplayName, StringComparer.OrdinalIgnoreCase)
                .Where(g => g.Count() > 1).Select(g => g.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
            for (var index = 0; index < mcps.Count; index++)
                matches.Add(MentionCandidate.ForExtension(mcps[index], index == 0, mcpDupes.Contains(mcps[index].DisplayName)));

            var skills = available.Where(ext => ext.IsSkill && MatchesQuery(ext)).Take(20).ToList();
            var skillDupes = skills.GroupBy(ext => ext.DisplayName, StringComparer.OrdinalIgnoreCase)
                .Where(g => g.Count() > 1).Select(g => g.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
            for (var index = 0; index < skills.Count; index++)
                matches.Add(MentionCandidate.ForExtension(skills[index], index == 0, skillDupes.Contains(skills[index].DisplayName)));
        }

        private async Task CompleteExtensionsLoadAsync(
            ViewModels.GroupViewModel group,
            Task<bool> loadTask,
            IReadOnlyList<ViewModels.Chat.ExtensionReferenceViewModel> previousItems,
            int version)
        {
            var loaded = await loadTask.ConfigureAwait(false);
            if (!loaded)
            {
                return;
            }

            await textBox.Dispatcher.InvokeAsync(() =>
            {
                if (version != refreshVersion
                    || !textBox.IsLoaded
                    || ChatInput.GetIsComposing(textBox)
                    || !ReferenceEquals(GetBranchSource(textBox), group)
                    || !group.SupportsLocalExtensionMentions
                    || !group.ExtensionsLoaded
                    || ExtensionCatalogEquals(previousItems, group.AvailableExtensions))
                {
                    return;
                }

                Refresh();
            });
        }

        private static bool ExtensionCatalogEquals(
            IReadOnlyList<ViewModels.Chat.ExtensionReferenceViewModel> left,
            IReadOnlyList<ViewModels.Chat.ExtensionReferenceViewModel> right)
        {
            if (ReferenceEquals(left, right)) return true;
            if (left.Count != right.Count) return false;
            for (var index = 0; index < left.Count; index++)
            {
                var a = left[index];
                var b = right[index];
                if (!string.Equals(a.Kind, b.Kind, StringComparison.Ordinal)
                    || a.Id != b.Id
                    || a.Version != b.Version
                    || !string.Equals(a.DefinitionVersion, b.DefinitionVersion, StringComparison.Ordinal)
                    || !string.Equals(a.ExtensionId, b.ExtensionId, StringComparison.Ordinal)
                    || !string.Equals(a.DisplayName, b.DisplayName, StringComparison.Ordinal)
                    || !string.Equals(a.Description, b.Description, StringComparison.Ordinal)
                    || !string.Equals(a.SourceLabel, b.SourceLabel, StringComparison.Ordinal))
                {
                    return false;
                }
            }

            return true;
        }

        /// <summary>Non-active branches whose title contains the query, after friends; reads the list once on demand.</summary>
        private void AddBranches(List<MentionCandidate> matches, string query, int version)
        {
            if (GetBranchSource(textBox)?.Branches is not { IsSupported: true } branches) return;
            if (!branches.IsListLoaded)
            {
                var loadTask = branches.EnsureListAsync();
                if (!loadTask.IsCompleted)
                {
                    _ = CompleteBranchesLoadAsync(branches, loadTask, version);
                    return;
                }

                if (!branches.IsListLoaded)
                {
                    return;
                }
            }

            var found = branches.ReferenceCandidates
                .Where(branch => query.Length == 0 || branch.Title.Contains(query, StringComparison.OrdinalIgnoreCase))
                .Take(20)
                .ToList();
            for (var index = 0; index < found.Count; index++)
            {
                matches.Add(MentionCandidate.ForBranch(found[index], index == 0));
            }
        }

        private async Task CompleteBranchesLoadAsync(
            ViewModels.Branches.ConversationBranchesViewModel branches,
            Task loadTask,
            int version)
        {
            try
            {
                await loadTask.ConfigureAwait(false);
            }
            catch
            {
                return;
            }

            await textBox.Dispatcher.InvokeAsync(() =>
            {
                if (version == refreshVersion
                    && textBox.IsLoaded
                    && !ChatInput.GetIsComposing(textBox)
                    && ReferenceEquals(GetBranchSource(textBox)?.Branches, branches)
                    && branches.IsListLoaded)
                {
                    Refresh();
                }
            });
        }

        private void ShowResult(List<MentionCandidate> matches, string query)
        {
            if (matches.Count == 0)
            {
                HidePopup();
                return;
            }

            ShowMatches(matches, query, loading: false);
        }

        private void ShowMatches(List<MentionCandidate> matches, string query, bool loading, string? notice = null)
        {
            var keep = list.SelectedItem as MentionCandidate;
            list.ItemsSource = matches.ToArray();
            list.SelectedItem = keep is not null && matches.Any(candidate => SameTarget(candidate, keep)) ? matches.First(candidate => SameTarget(candidate, keep)) : matches.FirstOrDefault();
            hint.Text = loading ? Loc.T("Chat.0012")
                : notice is null ? HintFor(matches, query)
                : matches.Count == 0 ? Loc.F("Chat.0013", notice) : $"{notice} · {HintFor(matches, query)}";
            var caret = textBox.GetRectFromCharacterIndex(Math.Max(anchor, 0));
            popup.PlacementRectangle = caret.IsEmpty ? Rect.Empty : new Rect(caret.Left, caret.Top - 4, 1, 1);
            if (!popup.IsOpen)
            {
                popup.IsOpen = true;
                textBox.SetValue(IsOpenPropertyKey, true);
            }
        }

        private void HidePopup()
        {
            anchor = -1;
            if (popup.IsOpen)
            {
                popup.IsOpen = false;
            }

            textBox.SetValue(IsOpenPropertyKey, false);
        }

        public void Close()
        {
            refreshVersion++;
            closeVersion++;
            HidePopup();
        }

        public void OnPreviewKeyDown(object sender, KeyEventArgs eventArgs)
        {
            // Keys that drive an open IME candidate window belong to the IME.
            if (!popup.IsOpen || eventArgs.ImeProcessedKey != Key.None || (bool)textBox.GetValue(ChatInput.IsComposingProperty))
            {
                return;
            }

            var count = list.Items.Count;
            if (count == 0 && eventArgs.Key is Key.Up or Key.Down or Key.Enter or Key.Tab)
            {
                eventArgs.Handled = true;
                return;
            }
            switch (eventArgs.Key)
            {
                case Key.Down:
                    list.SelectedIndex = (list.SelectedIndex + 1) % count;
                    list.ScrollIntoView(list.SelectedItem);
                    eventArgs.Handled = true;
                    break;
                case Key.Up:
                    list.SelectedIndex = (list.SelectedIndex - 1 + count) % count;
                    list.ScrollIntoView(list.SelectedItem);
                    eventArgs.Handled = true;
                    break;
                case Key.Enter when Keyboard.Modifiers == ModifierKeys.None:
                case Key.Tab when Keyboard.Modifiers == ModifierKeys.None:
                    if (list.SelectedItem is MentionCandidate candidate)
                    {
                        Pick(candidate);
                        eventArgs.Handled = true;
                    }

                    break;
                case Key.Escape:
                    // Only closes the list; the dialog or panel around the composer stays open.
                    Close();
                    eventArgs.Handled = true;
                    break;
            }
        }

        public void OnCompositionChanged(object sender, TextCompositionEventArgs eventArgs)
        {
            if (!MayHaveQuery()) return;
            // ChatInput and the TextBox finish handling this event before matching committed text.
            // Also handles an empty composition update used by IMEs to cancel a composition.
            var version = closeVersion;
            textBox.Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Input, () =>
            {
                if (version == closeVersion && textBox.IsLoaded && !ChatInput.GetIsComposing(textBox) && MayHaveQuery()) Refresh();
            });
        }

        /// <summary>The text between an "@" and the caret, when the caret sits in a mention being typed.</summary>
        private string? FindQuery()
        {
            if (textBox.SelectionLength > 0)
            {
                return null;
            }

            var text = textBox.Text;
            var caret = textBox.CaretIndex;
            for (var index = caret - 1; index >= 0; index--)
            {
                var c = text[index];
                if (c == '@')
                {
                    if (HarnessHub.Contracts.Queries.SelfMention.IsQuotedLineAt(text, index))
                    {
                        return null;
                    }

                    // "@" must start a word, so e-mail addresses do not open the list.
                    if (index > 0 && !char.IsWhiteSpace(text[index - 1]) && !char.IsPunctuation(text[index - 1]))
                    {
                        return null;
                    }

                    anchor = index;
                    var query = text.Substring(index + 1, caret - index - 1);
                    if (query.StartsWith('"'))
                    {
                        return query[1..].IndexOfAny(['"', '\r', '\n']) < 0 ? query[1..] : null;
                    }

                    return query.Any(char.IsWhiteSpace) ? null : query;
                }

                if (c is '\r' or '\n')
                {
                    return null;
                }
            }

            return null;
        }

        private List<MentionCandidate> MatchMembers(string query)
        {
            var members = (GetMembers(textBox) ?? Array.Empty<MemberViewModel>())
                .OfType<MemberViewModel>()
                .Where(member => member.AgentId is not null)
                .ToList();
            var result = new List<MentionCandidate>();
            if (query.Length == 0)
            {
                // Nothing typed yet: friends first, files only once there is something to narrow them down.
                result.AddRange(members.Select(MentionCandidate.Friend));
                return result;
            }

            // Prefix matches first, then names that merely contain the text.
            result.AddRange(members
                .Where(member => member.Name.Contains(query, StringComparison.OrdinalIgnoreCase))
                .OrderBy(member => member.Name.StartsWith(query, StringComparison.OrdinalIgnoreCase) ? 0 : 1)
                .Select(MentionCandidate.Friend));

            return result;
        }

        private ViewModels.IChatHost? ResolveWebsiteSettingsHost() =>
            GetWebsiteSettingsHost(textBox) ?? textBox.DataContext as ViewModels.IChatHost;

        private static bool SameTarget(MentionCandidate left, MentionCandidate right) =>
            left.IsFile == right.IsFile && left.IsBranch == right.IsBranch && left.IsExtension == right.IsExtension
            && left.IsKeyVaultShortcut == right.IsKeyVaultShortcut && (left.IsFile
                ? string.Equals(left.RelativePath, right.RelativePath, StringComparison.OrdinalIgnoreCase)
                : left.IsBranch ? left.Branch!.BranchId == right.Branch!.BranchId
                : left.IsExtension ? left.Extension!.Kind == right.Extension!.Kind
                    && left.Extension.Id == right.Extension.Id
                    && string.Equals(left.Extension.DefinitionVersion, right.Extension.DefinitionVersion, StringComparison.Ordinal)
                : left.IsKeyVaultShortcut ? true
                : ReferenceEquals(left.Member, right.Member));

        private string HintFor(List<MentionCandidate> matches, string query)
        {
            if (matches.Count == 1 && matches[0].IsKeyVaultShortcut)
            {
                return Loc.T("Chat.0806");
            }

            var friends = matches.Count(candidate => candidate.IsFriend);
            var builtinCount = matches.Count(candidate => candidate.IsBuiltin);
            var mcpCount = matches.Count(candidate => candidate.IsMcp);
            var skillCount = matches.Count(candidate => candidate.IsSkill);
            var branchCount = matches.Count(candidate => candidate.IsBranch);
            var keyVaultCount = matches.Count(candidate => candidate.IsKeyVaultShortcut);
            var files = matches.Count - friends - builtinCount - mcpCount - skillCount - branchCount - keyVaultCount;
            var parts = new List<string>();
            if (friends > 0) parts.Add(Loc.F("Chat.0014", friends));
            if (builtinCount > 0) parts.Add(Loc.F("Chat.0814", builtinCount));
            if (mcpCount > 0) parts.Add(Loc.F("Chat.0015", mcpCount));
            if (skillCount > 0) parts.Add(Loc.F("Chat.0016", skillCount));
            if (branchCount > 0) parts.Add(Loc.F("Chat.0017", branchCount));
            if (keyVaultCount > 0) parts.Add(Loc.F("Chat.0807", keyVaultCount));
            if (files > 0) parts.Add(Loc.F("Chat.0018", files));
            var counts = string.Join(" · ", parts);
            var tip = query.Length == 0 && (GetRemoteSource(textBox) is not null || GetFolder(textBox) is { Length: > 0 })
                ? Loc.T("Chat.0019") : string.Empty;
            return Loc.F("Chat.0020", counts, tip);
        }

        private void Pick(MentionCandidate candidate)
        {
            if (anchor < 0 || anchor > textBox.Text.Length)
            {
                Close();
                return;
            }

            var caret = textBox.CaretIndex;
            var start = anchor;
            if (candidate.IsKeyVaultShortcut)
            {
                var text = textBox.Text;
                var deleteEnd = caret;
                if ((start == 0 || text[start - 1] == ' ') && deleteEnd < text.Length && text[deleteEnd] == ' ')
                {
                    deleteEnd++;
                }

                var host = ResolveWebsiteSettingsHost();
                textBox.Select(start, Math.Max(0, deleteEnd - start));
                InsertSelection(textBox, string.Empty);
                Close();
                textBox.Focus();
                Views.Settings.AllSettingsWindow.SetPendingReturnFocusWindow(Window.GetWindow(textBox));
                host?.OpenWebsiteSettings(accountLabel: candidate.KeyVaultShortcutLabel);
                return;
            }
            if (candidate.Extension is { } extension)
            {
                // An extension reference is structured (extension_mentions: id + version), so the typed "@…" becomes a chip, not text.
                textBox.Select(start, caret - start);
                InsertSelection(textBox, string.Empty);
                GetBranchSource(textBox)?.AddExtensionReference(extension);
                Close();
                textBox.Focus();
                return;
            }
            if (candidate.Branch is { } branch)
            {
                // A branch reference is structured (context_branch_ids), so the typed "@…" becomes a chip, not text.
                textBox.Select(start, caret - start);
                InsertSelection(textBox, string.Empty);
                GetBranchSource(textBox)?.AddBranchReference(branch.BranchId, branch.Title);
                Close();
                textBox.Focus();
                return;
            }

            var insert = (candidate.IsFile ? ResourceMention(candidate.InsertText) : $"@{candidate.InsertText}") + " ";
            textBox.Select(start, caret - start);
            InsertSelection(textBox, insert);
            Close();
            textBox.Focus();
        }
    }
}
