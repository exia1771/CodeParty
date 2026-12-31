using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using HarnessHub.Client.Behaviors;
using HarnessHub.Client.Controls;
using HarnessHub.Client.Data;
using HarnessHub.Client.Localization;
using HarnessHub.Client.ViewModels;
using HarnessHub.Client.ViewModels.Chat;
using HarnessHub.Client.ViewModels.Members;
using HarnessHub.Client.Views.Chat;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Events;
using HarnessHub.Contracts.Receivers;

internal static partial class ModelPickerWindowChecks
{
    internal static void RunTrackVisualAcceptance(string? screenshots, bool measure = false)
    {
        SynchronizationContext.SetSynchronizationContext(new System.Windows.Threading.DispatcherSynchronizationContext());
        var project = Guid.NewGuid();
        var branch = Guid.NewGuid();
        var settings = new Dictionary<Guid, RouteModelSettingsView>();
        var gateway = new ServiceGateway(
            SearchChecksProxy.Make<IQueryService>((method, _) => throw new NotSupportedException(method.Name)),
            SearchChecksProxy.Make<ICommandService>((method, _) => throw new NotSupportedException(method.Name)),
            SearchChecksProxy.Make<IAdminService>((method, args) =>
                method.Name == nameof(IAdminService.GetRouteModelSettingsAsync) ? Task.FromResult(settings[(Guid)args![1]!])
                    : throw new NotSupportedException(method.Name)),
            SearchChecksProxy.Make<IEventStreamService>((method, _) => throw new NotSupportedException(method.Name)));
        var pickers = new Dictionary<Guid, RouteModelPickerViewModel>();
        var friends = new List<MemberViewModel>();
        const string longName = "long-custom-model-0123456789-abcdefghijklmnopqrstuvwxyz-0123456789-abcdefghijklmnopqrstuvwxyz";

        void Add(string name, Color color, string provider, string modelId, string effort, string[] steps, string? speed = null)
        {
            var member = new MemberViewModel(name, "developer", color, Colors.SlateBlue, Presence.Idle, "", [])
            {
                AgentId = Guid.NewGuid(), MembershipId = Guid.NewGuid()
            };
            member.UpdateConnection(1, DateTimeOffset.UtcNow, true);
            var id = member.MembershipId!.Value;
            friends.Add(member);
            var catalog = new ReceiverModelCatalog
            {
                Version = "row-fixture",
                Models =
                [
                    new ReceiverModelOption { Provider = provider, ModelId = modelId, ReasoningEfforts = steps,
                        ServiceTiers = speed is null ? null : [ModelServiceTiers.Fast, ModelServiceTiers.Ultrafast] },
                    new ReceiverModelOption { Provider = provider, ModelId = "alternate", ReasoningEfforts = ["low", "medium", "high"] },
                    new ReceiverModelOption { Provider = "custom", ModelId = longName, ReasoningEfforts = ["none", "", "other"] },
                    ..Enumerable.Range(0, 12).Select(j => new ReceiverModelOption
                        { Provider = "custom", ModelId = $"example-{j}", ReasoningEfforts = [] })
                ]
            };
            settings[id] = MakeRouteState(project, id, branch, member.AgentId!.Value, Guid.NewGuid(), catalog, provider,
                modelId, effort, speed, "applied", speed);
            var picker = new RouteModelPickerViewModel(gateway, project);
            picker.SetBranch(branch);
            picker.SetRoute(id);
            PumpTask(picker.RefreshAsync());
            pickers.Add(id, picker);
        }

        Add("Astra", Colors.MediumPurple, "openai", "gpt-6.3-astra", "ultra",
            ["low", "medium", "high", "xhigh", "max", "ultra", "persistent"], ModelServiceTiers.Fast);
        Add("哈基米", Colors.SlateBlue, "google", "gemini-4-neon", "high", ["minimal", "low", "medium", "high"]);
        Add("大肥鱼", Colors.DodgerBlue, "deepseek", "deepseek-v4-flash", "standard", ["standard", "deep"]);
        Add("小海螺", Colors.Coral, "minimax", "MiniMax-M4", "balanced", ["light", "balanced", "deep"]);
        Add("龙娘", Colors.Teal, "openai", "gpt-6.2-sol", "xhigh", ["low", "medium", "high", "xhigh", "max"], ModelServiceTiers.Standard);
        if (measure) friends.RemoveRange(3, friends.Count - 3);
        var group = new GroupViewModel("Synthetic rows", "", [Colors.CadetBlue, Colors.SteelBlue], friends, new NullChannel())
        {
            ProjectId = project, MemberModelPickerProvider = m => pickers[m.MembershipId!.Value]
        };
        if (measure)
        {
            try { MeasureOpen(group); }
            finally { foreach (var picker in pickers.Values) picker.Dispose(); }
            return;
        }
        using var model = new ModelPickerPopupViewModel(group);
        var view = new ModelPickerPopupView { DataContext = model };
        var window = ShowPicker(view);
        var oldMotion = Motion.IsReduced;
        var language = AppLocalization.Current.Choice;
        var temp = System.IO.Directory.CreateTempSubdirectory("model-row-checks-");
        try
        {
            var list = view.MemberList;
            var tracks = Descendants<ModelEffortTrack>(list).ToArray();
            var firstButton = Descendants<Button>(list).First(b => b.Name == "PickModel");
            firstButton.Focus();
            Drain();
            var surfaces = Descendants<Border>(list).Where(b => b.Name == "RowSurface").ToArray();
            Assert(surfaces.Length == 5 && surfaces.All(b => b.Background == Brushes.Transparent)
                && view.Paper.Background is SolidColorBrush paper && paper.Color == Colors.White,
                "a friend row or the light picker surface was tinted");
            Assert(tracks.Length == 5 && tracks.Select(t => t.EffortStepsList.Children.Count).SequenceEqual([7,4,2,3,5]),
                "each member must expose its own ordered effort choices");
            Assert(tracks[0].Tone is { Note: "A4" } && tracks[2].Tone is { Note: "C4" }
                && tracks[0].SpeedBolt.Kind == "LightningFast" && tracks[4].SpeedBolt.Kind == "Lightning"
                && tracks.Skip(1).Take(3).All(t => !t.ModelSpeedButton.IsVisible), "speed capabilities or per-row notes leaked");
            Assert(model.Members.Select(m => m.Row.Brand).SequenceEqual(["OpenAI","Gemini","DeepSeek","MiniMax","OpenAI"]),
                "row icons do not match the receiver model");
            Assert(Descendants<ContentControl>(list).Count(c => c.Name == "Brand" && c.IsVisible) == 5, "missing model marks");
            foreach (var name in new[] { "NoteName", "TempoName", "TempoBpm" })
            {
                var labels = Descendants<TextBlock>(list).Where(t => t.Name == name).ToArray();
                var x = labels.Select(t => t.TranslatePoint(new Point(), list).X).ToArray();
                Assert(x.Length == 5 && x.Max() - x.Min() <= 1 && labels.All(t => !string.IsNullOrEmpty(t.Text)),
                    $"{name} moved horizontally between tempo names");
            }
            CheckAlignment();
            void CheckAlignment()
            {
                foreach (var track in Descendants<ModelEffortTrack>(list))
                {
                    var index = track.State?.SelectedIndex ?? -1;
                    if (index < 0) continue;
                    var mark = (Button)track.EffortStepsList.Children[index];
                    var x = mark.TranslatePoint(new Point(mark.ActualWidth / 2, 0), track).X;
                    var handle = track.EffortThumb.TranslatePoint(new Point(track.EffortThumb.ActualWidth / 2, 0), track).X;
                    Assert(Math.Abs(x - handle) < 2, $"misaligned tick at {x} vs. thumb at {handle}");
                    if (!SystemParameters.HighContrast)
                    {
                        var centers = track.Wave.Centers;
                        Assert(track.Wave.SpectrumBrush is { IsFrozen: true, MappingMode: BrushMappingMode.Absolute } gradient
                            && (centers.Length < 2 || gradient.GradientStops.Any(stop => stop.Color == EffortWave.ColorAt(3, 7).Color))
                            && Enumerable.Range(0, centers.Length).All(i => gradient.GradientStops.Any(stop =>
                                Math.Abs(stop.Offset * gradient.EndPoint.X - centers[i]) < .1 && stop.Color == EffortWave.ColorAt(i, centers.Length).Color))
                            && mark.Background == EffortWave.TintAt(index, centers.Length) && mark.Foreground == track.Note.Ink,
                            "the profile gradient must follow each picker's own scale, note and selected label");
                    }
                }
            }
            SaveElement(view, screenshots, "model-picker-expanded.png");
            var store = new AvatarStore(temp.FullName);
            var png = System.IO.Path.Combine(temp.FullName, "test.png");
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(BitmapSource.Create(2, 2, 96, 96, PixelFormats.Bgra32, null,
                new uint[] { 0xff19865c, 0xff3499de, 0xffe15c34, 0xff877aec }, 8)));
            using (var file = System.IO.File.Create(png)) encoder.Save(file);
            var imported = store.ImportAsync(png);
            PumpTask(imported);
            friends[0].SetAvatar(imported.Result.AvatarRef, store);
            Drain();
            var avatar = Descendants<Avatar>(list).First();
            Assert(avatar.ImageSource is not null && ReferenceEquals(avatar.ImageSource, friends[0].AvatarImage),
                "the row did not follow the member's loaded avatar");
            friends[0].SetAvatar(null, store);
            Drain();
            Assert(avatar.ImageSource is null, "removed avatar persisted");
            CheckNotes();

            model.SelectedMember = model.Members[1];
            Drain();
            view.FriendSearch.Focus();
            view.FriendSearch.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(view), 0, Key.Enter)
                { RoutedEvent = Keyboard.PreviewKeyDownEvent });
            Drain();
            Assert(view.CatalogCard.IsVisible && model.SelectedMember == model.Members[1]
                && model.ProviderGroups.First().Header == "google", "Enter on the empty filter changed the selected friend");
            PressEscape(view.SearchBox, window);
            Drain();

            // Force the dense scale to scroll even on the roomier default surface.
            view.ApplyHostBounds(660, 560);
            Drain();
            var firstId = friends[0].MembershipId!.Value;
            var original = settings[firstId];
            var mixed = original.Catalog!.Models[0] with { ModelId = "deepseek-v4-flash" };
            settings[firstId] = original with
            {
                Catalog = original.Catalog with { Models = [original.Catalog.Models[0], mixed] }
            };
            PumpTask(pickers[firstId].RefreshAsync());
            Drain();
            var modelButton = Descendants<Button>(list).First(b => b.Name == "PickModel");
            var logo = Descendants<ContentControl>(modelButton).Single(c => c.Name == "Brand");
            foreach (var (id, brand) in new[] { ("deepseek-v4-flash", "DeepSeek"), ("gpt-6.3-astra", "OpenAI") })
            {
                InvokePickerAction(modelButton);
                var option = Descendants<Button>(view.ProviderGroupsList)
                    .Single(b => b.DataContext is ModelOptionItem choice && choice.ModelId == id);
                var icon = Descendants<ContentControl>(option).Single(c => c.Name == "OptionBrand");
                Assert(Equals(icon.Content, brand) && icon.ContentTemplate == view.FindResource(brand),
                    "one compatible provider forced the wrong brand on an option");
                InvokePickerAction(option);
                Drain();
                Assert(Equals(logo.Content, brand) && logo.ContentTemplate == view.FindResource(brand)
                    && model.Members[0].Picker.DraftModelId == id && model.Members[0].Picker.DraftProvider == "openai",
                    $"model switch {id} resolved {logo.Content}, template match={logo.ContentTemplate == view.FindResource(brand)}, " +
                    $"draft={model.Members[0].Picker.DraftModelId} provider={model.Members[0].Picker.DraftProvider}");
            }
            Assert(ModelPickerRowState.ResolveBrand("openai", "router/deepseek-v4", "codex") == "DeepSeek"
                && ModelPickerRowState.ResolveBrand("deepseek", "chatgpt-4o-latest", "dsh-acp") == "OpenAI",
                "brand detection ignored a qualified model ID or ChatGPT");
            pickers[firstId].ResetDraft();
            var dense = original.Catalog.Models[0] with
            {
                ReasoningEfforts = ["a", "b", "c", "d", "e", "f", "g", "h", "i"]
            };
            settings[firstId] = original with
            {
                Catalog = original.Catalog with { Models = [dense] },
                Effective = original.Effective with { ReasoningEffort = "e" }
            };
            PumpTask(pickers[firstId].RefreshAsync());
            Drain();
            var denseTrack = tracks[0];
            WaitForCondition(() => Math.Abs(Canvas.GetLeft(denseTrack.Handle) + 12 - denseTrack.Wave.X(4)) < .3, "dense scale layout");
            var hit = denseTrack.Rail.InputHitTest(new Point(denseTrack.Wave.X(5), denseTrack.Rail.ActualHeight / 2));
            Assert(denseTrack.State?.SelectedIndex == 4 && denseTrack.ModelSpeedButton.IsVisible
                && denseTrack.TrackScroll.ScrollableWidth > 0 && hit is not null
                && !ModelPickerPopupHost.IsWithin(denseTrack.ModelSpeedButton, hit as DependencyObject),
                "the bolt intercepts the next tick of a nine-level scale");
            settings[firstId] = original;
            PumpTask(pickers[firstId].RefreshAsync());
            view.ApplyHostBounds(900, 640);
            Drain();

            var first = tracks[0];
            var glyphs = Descendants<Canvas>(list).Where(e => e.Name == "NoteGlyph").ToArray();
            var notes = Descendants<TextBlock>(list).Where(e => e.Name == "NoteName").ToArray();
            Assert(glyphs.Length == 5 && notes.Length == 5 && ReferenceEquals(glyphs[0].RenderTransform, first.Note.Transform)
                && ReferenceEquals(notes[0].Foreground, first.Note.Ink), "the note was not bound to its own row");
            if (!SystemParameters.HighContrast)
                Assert(first.Note.Fill == EffortWave.ColorAt(5, 7) && first.Note.Fill != tracks[2].Note.Fill
                    && ((SolidColorBrush)notes[0].Foreground).Color != ((SolidColorBrush)notes[2].Foreground).Color,
                    "the glyph and pitch labels did not follow the effort palette");
            if (!Motion.IsReduced && !SystemParameters.HighContrast)
            {
                var tilt = (RotateTransform)first.Note.Transform.Children[0];
                var angle = tilt.Angle;
                WaitForCondition(() => Math.Abs(tilt.Angle - angle) > 1, "the note did not move to the beat");
                first.Note.Pulse();
                Assert(first.Note.Transform.Children[2].HasAnimatedProperties, "audition did not accent the note");
                var before = first.SpeedFlowOffset;
                var bars = Enumerable.Range(0, 56).Select(first.Wave.Amplitude).ToArray();
                WaitForCondition(() => first.IsSpeedFlowActive && first.SpeedFlowOffset - before > .1, "speed waveform");
                foreach (var range in Enumerable.Range(0, bars.Length).Chunk(14))
                    Assert(range.Count(i => Math.Abs(first.Wave.Amplitude(i) - bars[i]) > .001) > 7,
                        "the speed waveform only moved in part of the track");
                Assert(tracks[4].Wave.Amplitude(10) == 0, "standard speed should not oscillate");
                SaveElement(view, screenshots, "model-picker-wave.png");

                // Change both the number of levels and the availability of the speed button.
                var from = first.Wave.CurrentX;
                InvokePickerAction(modelButton);
                InvokePickerAction(Descendants<Button>(view.ProviderGroupsList)
                    .Single(b => b.DataContext is ModelOptionItem { ModelId: "alternate" }));
                var to = first.Wave.X(1);
                Assert(first.State is { SelectedIndex: 1, HasSpeed: false } && first.Wave.Centers.Length == 3 && from > to,
                    "model choice did not switch to a shorter scale");
                WaitForCondition(() => first.Wave.CurrentX < from && first.Wave.CurrentX > to
                    && first.SpeedBackground.Width is > 24 and < 46, "intermediate model-switch frame");
                Assert(Math.Abs(Canvas.GetLeft(first.Handle) + 12 - first.Wave.CurrentX) < .1,
                    "the effort thumb and highlighted rail travelled separately");
                WaitForCondition(() => first.Wave.CurrentX == to && first.SpeedBackground.Opacity == 0,
                    "shorter scale endpoint");
                pickers[firstId].ResetDraft();
                Drain();
                WaitForCondition(() => first.Wave.CurrentX > to && first.Wave.CurrentX < from,
                    "return to the longer scale");
                var intermediate = first.Wave.CurrentX;
                pickers[firstId].SetDraftModel("openai", "alternate", "low");
                Assert(Math.Abs(first.Wave.CurrentX - intermediate) < .1, "quick model changes jumped to a stale endpoint");
                Motion.SetUserReduced(true);
                Drain();
                Assert(first.Wave.CurrentX == first.Wave.X(0) && first.EffortStepsList.Opacity == 1
                    && first.SpeedBackground.Opacity == 0, "reduced motion left an incomplete model transition");
                pickers[firstId].ResetDraft();
                Drain();
                Assert(first.Wave.CurrentX == first.Wave.X(5) && first.SpeedBackground.Width == 46,
                    "reduced motion did not immediately restore the full speed switch");
                Motion.SetUserReduced(false);
                window.SetActivated(false);
                Drain();
                Assert(!first.IsSpeedFlowActive && !tilt.HasAnimatedProperties, "inactive window still animating");
                window.SetActivated(true);
                WaitForCondition(() => first.IsSpeedFlowActive, "active window resumed");
            }
            Motion.SetUserReduced(true);
            Drain();
            Assert(!first.IsSpeedFlowActive && first.Wave.Amplitude(10) == 0
                && tracks.All(t => t.Note.Transform.Children.All(c => !c.HasAnimatedProperties)),
                "reduced motion ignored");
            SaveElement(view, screenshots, "model-picker-reduced.png");
            InvokePickerAction((Button)tracks[2].EffortStepsList.Children[1]);
            Assert(model.SelectedMember == model.Members[2] && model.ActivePicker!.DraftEffort == "deep"
                && !model.Members[0].HasDraft && tracks[2].Tone?.Note == "D4", "changing an unselected row targeted another friend");
            if (!SystemParameters.HighContrast)
                Assert(tracks[2].Note.Fill == EffortWave.ColorAt(1, 2) && first.Note.Fill == EffortWave.ColorAt(5, 7),
                    "a level change did not recolor just its own note");
            InvokePickerAction(tracks[4].ModelSpeedButton);
            Assert(model.SelectedMember == model.Members[4] && model.ActivePicker!.DraftServiceTier == ModelServiceTiers.Fast,
                "speed action targeted the wrong row");
            InvokePickerAction(first.EffortThumb);
            Assert(view.ChoicePanel.Children.Count == 7, "wrong level palette");
            InvokePickerAction((Button)view.ChoicePanel.Children[1]);
            Assert(first.Tone?.Note == "D4" && model.ActivePicker?.DraftEffort == "medium", "palette did not update the row");
            InvokePickerAction(first.EffortThumb);
            model.Members[0].Picker.SetDraftModel("openai", "alternate", "medium");
            Drain();
            Assert(!view.ChoiceCard.IsVisible && first.EffortStepsList.Children.Count == 3 && !first.ModelSpeedButton.IsVisible,
                "a stale level palette or speed control survived a catalog switch");
            first.Rail.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left)
            {
                RoutedEvent = Mouse.PreviewMouseDownEvent
            });
            Assert(first.Rail.IsMouseCaptured, "a drag did not capture the rail");
            model.Members[0].Picker.SetDraftModel("openai", "gpt-6.3-astra", "medium");
            Drain();
            Assert(!first.Rail.IsMouseCaptured && first.EffortStepsList.Children.Count == 7 && first.Tone?.Note == "D4",
                "changing from a shorter to a longer scale during drag did not reset the preview");
            view.FriendSearch.Text = "哈基";
            Drain();
            Assert(list.Items.Count == 1 && list.Items[0] == model.Members[1], "friend search lost its route");
            InvokePickerAction(Descendants<Button>(list).Single(b => b.Name == "PickModel"));
            Assert(view.SearchBox.IsVisible && view.SearchBoxFrame.IsAncestorOf(view.RefreshCatalogButton)
                && model.SelectedMember == model.Members[1] && model.ProviderGroups.Count == 2, "catalog did not follow the filtered friend");
            Assert(view.CatalogScroll.ScrollableHeight > 0, "long model list does not scroll");
            var models = Descendants<Button>(view.ProviderGroupsList).Where(b => b.DataContext is ModelOptionItem).ToArray();
            Assert(models.Count(b => ((ModelOptionItem)b.DataContext).IsHighlighted) == 1, "selected model was not unique");
            var selected = models.Single(b => ((ModelOptionItem)b.DataContext).IsHighlighted);
            Assert(Descendants<ContentControl>(selected).Any(c => c.Name == "OptionBrand" && c.IsVisible && Equals(c.Content, "Gemini"))
                && Descendants<TextBlock>(selected).Any(t => t.IsVisible && t.Text == "Gemini 4 Neon")
                && Descendants<TextBlock>(selected).Any(t => t.IsVisible && t.Text == "gemini-4-neon")
                && Descendants<HubIcon>(selected).Any(i => i.Name == "SelectionCheck" && i.IsVisible),
                "selected model did not show its icon, title, original ID and check mark");
            var longButton = models.Single(b => ((ModelOptionItem)b.DataContext).ModelId == longName);
            Assert(Descendants<TextBlock>(longButton).Any(t => t.Text == longName && t.TextWrapping == TextWrapping.Wrap),
                "long catalog model must wrap without losing its ID");
            view.SearchBox.Text = "Gemini 4";
            Drain();
            Assert(model.ProviderGroups.Single() is { HasHeader: false } options
                && options.Models.Single().ModelId == "gemini-4-neon", "title search or redundant single-provider heading");
            SaveElement(view, screenshots, "model-picker-options.png");
            view.SearchBox.Text = "missing";
            Drain();
            Assert(view.EmptyCatalogTextBlock.IsVisible && model.ProviderGroups.Count == 0, "missing no-results feedback");
            view.SearchBox.Text = "alternate";
            Drain();
            SaveElement(view, screenshots, "model-picker-search.png");
            InvokePickerAction(Descendants<Button>(view.ProviderGroupsList).Single(b => b.DataContext is ModelOptionItem));
            Assert(!view.CatalogCard.IsVisible && model.ActivePicker!.DraftModelId == "alternate" && Track(view).EffortStepsList.Children.Count == 3,
                "choosing a model did not redraw only its own scale");
            view.FriendSearch.Clear();
            Drain();
            Assert(model.DraftCount == 4, "friend search lost other drafts");
            model.Members[1].Picker.SetDraftModel("custom", longName, "other");
            Drain();
            Assert(Descendants<MarqueeText>(list).Any(m => m.IsOverflowing && m.Child is TextBlock { Text: longName }),
                "long model has no marquee");
            view.ApplyHostBounds(405, 430);
            Drain();
            Assert(view.IsNarrow && Descendants<ScrollViewer>(list).First().ScrollableHeight > 0
                && Descendants<Avatar>(list).All(a => a.ActualWidth >= 28), "compact list lost scrolling or avatars");
            SaveElement(view, screenshots, "model-picker-narrow.png");
            view.ApplyHostBounds(900, 640);
            foreach (var entry in model.Members) entry.Picker.ResetDraft();
            Drain();
            CheckAlignment();
            foreach (var palette in new[] { "Dark", "HighContrast" })
            {
                var theme = new ResourceDictionary
                {
                    Source = new Uri($"pack://application:,,,/HarnessHub.Client;component/Themes/Palette.{palette}.xaml")
                };
                view.Resources.MergedDictionaries.Add(theme);
                Drain();
                SaveElement(view, screenshots, $"model-picker-{palette}.png");
                view.Resources.MergedDictionaries.Remove(theme);
            }
            AppLocalization.Current.Apply(LanguageChoice.EnUs);
            Drain();
            Assert(Descendants<Button>(Track(view).EffortStepsList).First().Content as string == "Low", "effort labels did not change language");
            CheckAlignment();
            SaveElement(view, screenshots, "model-picker-english.png");
            view.DataContext = null;
            Drain();
            Assert(!first.IsSpeedFlowActive, "detached row retained its timer");
        }
        finally
        {
            AppLocalization.Current.Apply(language);
            Motion.SetUserReduced(oldMotion && SystemParameters.ClientAreaAnimation);
            window.Close();
            foreach (var picker in pickers.Values) picker.Dispose();
            temp.Delete(recursive: true);
        }
        Console.WriteLine("PASS: multi-member picker, catalog and filter, linked controls, tone synthesis, adaptive layout and motion");
    }

    private static void MeasureOpen(GroupViewModel group)
    {
        var chat = new ChatView { DataContext = new ChatFixture(group) };
        var window = new Window { Width = 1024, Height = 715, ShowInTaskbar = false, Content = chat };
        window.Show();
        try
        {
            Drain();
            var button = (Button)chat.FindName("ModelButton");
            var opens = new List<double>();
            var ready = new List<double>();
            var realized = new List<int>();
            var tracks = new HashSet<ModelEffortTrack>();
            var timer = new System.Diagnostics.Stopwatch();
            for (int i = 0; i < 9; ++i)
            {
                timer.Restart();
                button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                opens.Add(timer.Elapsed.TotalMilliseconds);
                realized.Add(Descendants<ModelEffortTrack>(chat.ModelPickerView!).Count(t => t.IsVisible));
                Assert(realized[^1] == 3, "opening returned before all three rows were ready");
                tracks.UnionWith(Descendants<ModelEffortTrack>(chat.ModelPickerView!));
                Drain();
                var picker = chat.ModelPickerView ?? throw new InvalidOperationException("picker not visible");
                ready.Add(timer.Elapsed.TotalMilliseconds);
                Assert(Descendants<ModelEffortTrack>(picker).Count(t => t.IsVisible) == 3, "missing realized rows");
                if (i == 8) break;
                chat.CloseModelPickerPopup(false);
                Drain();
            }
            Assert(tracks.Count == 3, "the picker recreated rows on reopen");
            Console.WriteLine("tracks: " + tracks.Count + ", visible rows at return: " + string.Join(",", realized));
            var track = Track(chat.ModelPickerView!);
            var idle = Track(chat.ModelPickerView!, 1);
            Assert(track.IsSpeedFlowActive == (!Motion.IsReduced && !SystemParameters.HighContrast),
                "accelerated row did not respect motion settings");
            var phase = track.SpeedFlowOffset;
            var frames = 0;
            var updates = 0;
            var previous = TimeSpan.MinValue;
            void Frame(object? sender, EventArgs args)
            {
                var time = ((RenderingEventArgs)args).RenderingTime;
                if (time == previous) return;
                previous = time;
                frames++;
                if (track.SpeedFlowOffset != phase) updates++;
                phase = track.SpeedFlowOffset;
            }
            timer.Restart();
            CompositionTarget.Rendering += Frame;
            try { WaitForCondition(() => timer.ElapsedMilliseconds >= 1200, "frame sample"); }
            finally { CompositionTarget.Rendering -= Frame; }
            var seconds = timer.Elapsed.TotalSeconds;
            static double ReopenMedian(List<double> samples) => samples.Skip(1).Order().Skip(3).Take(2).Average();
            Console.WriteLine($"picker first {opens[0]:F1}ms / idle {ready[0]:F1}ms, " +
                $"reopen {ReopenMedian(opens):F1}ms / idle {ReopenMedian(ready):F1}ms, tier {RenderCapability.Tier >> 16}, " +
                $"rendering {frames/seconds:F1}/s wave {updates/seconds:F1}/s");
            Assert(!track.IsSpeedFlowActive || updates > 0, "active rail did not advance");
            Assert(!idle.IsAnimating || idle.Rail.IsMouseOver, "a standard-speed rail refreshed when idle");
            chat.CloseModelPickerPopup(false);
            Drain();
            Assert(!track.IsAnimating && !idle.IsAnimating, "closed picker kept rendering");
        }
        finally { window.Close(); }
    }

    private static void CheckNotes()
    {
        double[] expected = [261.626, 293.665, 329.628, 349.228, 391.995, 440, 493.883, 523.251];
        for (var i = 0; i < expected.Length; i++)
        {
            var tone = EffortTone.At(i, expected.Length);
            using var stream = EffortTonePlayer.Render(tone);
            using var reader = new System.IO.BinaryReader(stream);
            Assert(reader.ReadUInt32() == 0x46464952 && reader.ReadInt32() == stream.Length - 8, "invalid RIFF header");
            stream.Position = 44;
            var crossings = new List<long>();
            int previous = 0, peak = 0;
            while (stream.Position < stream.Length)
            {
                var value = reader.ReadInt16();
                // Ignore the quantized near-silence at the end of the fade.
                if (stream.Position < stream.Length / 2 && value > 0 && previous <= 0) crossings.Add(stream.Position);
                peak = Math.Max(peak, Math.Abs((int)value));
                previous = value;
            }
            Assert(crossings.Count > 2, "preview contains no pitched signal");
            var hz = (crossings.Count - 1) * 96000d / (crossings[^1] - crossings[0]);
            Assert(Math.Abs(hz - expected[i]) < 2 && peak is > 3000 and < 5500 && previous == 0,
                $"wrong note or envelope at level {i + 1}: {hz} Hz, peak {peak}, end {previous}");
        }
        Assert(EffortTone.At(14, 15).Note == "C6", "pitch did not advance a second octave");
    }
}
