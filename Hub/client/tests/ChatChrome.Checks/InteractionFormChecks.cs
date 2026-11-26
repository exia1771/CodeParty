using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using HarnessHub.Client.Controls;
using HarnessHub.Client.Data;
using HarnessHub.Client.Mvvm;
using HarnessHub.Client.ViewModels;
using HarnessHub.Client.ViewModels.Chat;
using HarnessHub.Client.Views;
using HarnessHub.Client.Views.Chat;
using HarnessHub.Contracts.Interactions;
using HarnessHub.Contracts.Queries;

internal static class InteractionFormChecks
{
    public static void Run(string? output)
    {
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
        VerifyOrderedMultiChoice();
        VerifyMultiStepBackAndForthAndLegacy();
        VerifyRenderedThemesAndNarrow(output);
        Console.WriteLine("PASS: ordered_multi_choice numbering/renumbering, multi_step round-trip editing, submitted/legacy compatibility, and Light/Dark/HighContrast card visuals");
    }

    private static void VerifyOrderedMultiChoice()
    {
        var calls = new List<RespondInteractionCommand>();
        var interactionId = Guid.NewGuid();
        var messageId = Guid.NewGuid();
        var options = new[]
        {
            new InteractionOption { OptionId = "a", Label = "方案 A", Description = "首选项 A" },
            new InteractionOption { OptionId = "b", Label = "方案 B" },
            new InteractionOption { OptionId = "c", Label = "方案 C" }
        };
        InteractionView MakeView(string state, InteractionResponseView? response = null) => new()
        {
            InteractionId = interactionId, ProjectId = Guid.NewGuid(), MessageId = messageId,
            RequesterAgentId = Guid.NewGuid(), RequesterConnectorId = Guid.NewGuid(),
            Kind = InteractionKinds.OrderedMultiChoice,
            Title = "确定执行优先级", Body = "按希望先后执行的顺位点击。",
            Options = options, MinSelections = 1, MaxSelections = 3, AllowText = true,
            State = state, Version = state == InteractionStates.Pending ? 1 : 2,
            CreatedAt = DateTimeOffset.UtcNow, ExpiresAt = DateTimeOffset.UtcNow.AddHours(1),
            Response = response
        };

        var card = new InteractionCardViewModel(interactionId, messageId, null, "优先级", DateTimeOffset.UtcNow,
            (_, cmd) => { calls.Add(cmd); return Task.CompletedTask; });
        card.Apply(MakeView(InteractionStates.Pending));

        Assert(card.IsOrderedMultiChoice && card.KindChipText == "有序多选" && !card.CanSubmit, "initial ordered state mismatch");
        card.Options[2].IsSelected = true; // C -> 1
        card.Options[0].IsSelected = true; // A -> 2
        card.Options[1].IsSelected = true; // B -> 3
        Assert(card.Options[2].SelectionOrderText == "1" && card.Options[0].SelectionOrderText == "2" && card.Options[1].SelectionOrderText == "3",
            "selection order badges did not assign 1, 2, 3");

        // Cancel C ("1") -> remaining renumber to A=1, B=2!
        card.Options[2].IsSelected = false;
        Assert(card.Options[2].SelectionOrder == 0 && card.Options[0].SelectionOrderText == "1" && card.Options[1].SelectionOrderText == "2",
            "deselecting middle item did not renumber remaining options");

        // Now add C back -> A=1, B=2, C=3
        card.Options[2].IsSelected = true;
        card.AnswerText = "优先推进 A 和 B";
        card.Apply(MakeView(InteractionStates.Pending)); // Refresh while pending
        Assert(card.Options[0].SelectionOrderText == "1" && card.Options[1].SelectionOrderText == "2"
            && card.Options[2].SelectionOrderText == "3" && card.AnswerText == "优先推进 A 和 B",
            "pending refresh lost ordered selections or note");

        card.SubmitCommand.Execute(null);
        Drain();
        Assert(calls.Count == 1 && calls[0].OptionIds is { Count: 3 } && calls[0].OptionIds!.SequenceEqual(["a", "b", "c"])
            && calls[0].Text == "优先推进 A 和 B" && calls[0].StepAnswers is null,
            "submitted ordered_multi_choice payload lost order");

        card.Apply(MakeView(InteractionStates.Answered, new InteractionResponseView
        {
            AnsweredBy = "local_user", AnsweredAt = DateTimeOffset.UtcNow,
            OptionIds = ["a", "b", "c"], Text = "优先推进 A 和 B"
        }));
        Assert(!card.IsPending && card.Options[0].SelectionOrderText == "1" && card.Options[2].SelectionOrderText == "3"
            && card.AnswerSummary is { } summary && summary.Contains("1. 方案 A → 2. 方案 B → 3. 方案 C"),
            "answered ordered_multi_choice did not display ordered summary or badges");
    }

    private static void VerifyMultiStepBackAndForthAndLegacy()
    {
        var calls = new List<RespondInteractionCommand>();
        var interactionId = Guid.NewGuid();
        var messageId = Guid.NewGuid();
        var steps = new InteractionStep[]
        {
            new()
            {
                StepId = "mode", Kind = InteractionKinds.SingleChoice, Title = "部署方式",
                Options = [new InteractionOption { OptionId = "local", Label = "本机" }, new InteractionOption { OptionId = "remote", Label = "远端" }],
                Required = true
            },
            new()
            {
                StepId = "order", Kind = InteractionKinds.OrderedMultiChoice, Title = "检查顺序",
                Body = "**Markdown** 步骤说明", BodyFormat = "markdown",
                Options =
                [
                    new InteractionOption { OptionId = "lint", Label = "静态检查" },
                    new InteractionOption { OptionId = "unit", Label = "单元测试" },
                    new InteractionOption { OptionId = "ui", Label = "截图回归" }
                ],
                MinSelections = 1, MaxSelections = 3, AllowText = true, Required = true
            },
            new()
            {
                StepId = "confirm_opt", Kind = InteractionKinds.Confirm, Title = "可选确认",
                Required = false
            },
            new()
            {
                StepId = "note", Kind = InteractionKinds.Text, Title = "补充备注",
                Required = true
            }
        };

        InteractionView MakeStepView(string state, InteractionResponseView? response = null) => new()
        {
            InteractionId = interactionId, ProjectId = Guid.NewGuid(), MessageId = messageId,
            RequesterAgentId = Guid.NewGuid(), RequesterConnectorId = Guid.NewGuid(),
            Kind = InteractionKinds.MultiStep,
            Title = "发布前多步确认", Body = "支持往返切换保留填写。", Options = [], AllowText = false, Steps = steps,
            State = state, Version = state == InteractionStates.Pending ? 1 : 2,
            CreatedAt = DateTimeOffset.UtcNow, ExpiresAt = DateTimeOffset.UtcNow.AddHours(1),
            Response = response
        };

        var card = new InteractionCardViewModel(interactionId, messageId, null, "多步", DateTimeOffset.UtcNow,
            (_, cmd) => { calls.Add(cmd); return Task.CompletedTask; });
        card.Apply(MakeStepView(InteractionStates.Pending));

        Assert(card.IsMultiStep && card.Steps.Count == 4 && card.CurrentStep?.StepId == "mode"
            && !card.CanGoPrevStep && card.CanGoNextStep && !card.CanSubmit, "initial multi_step state invalid");

        // Step 1: SingleChoice
        card.CurrentStep!.Options[1].IsSelected = true;
        card.NextStepCommand.Execute(null);
        Assert(card.CurrentStep.StepId == "order", "NextStep did not advance to step 2");

        // Step 2: OrderedMultiChoice + AllowText
        card.CurrentStep.Options[2].IsSelected = true; // ui -> 1
        card.CurrentStep.Options[0].IsSelected = true; // lint -> 2
        card.CurrentStep.AnswerText = "先看截图";
        card.NextStepCommand.Execute(null);
        Assert(card.CurrentStep.StepId == "confirm_opt" && card.NextStepLabel == "跳过此步", "optional step did not show skip label");

        // Skip Step 3 (`required=false`), fill Step 4 (`text`)
        card.NextStepCommand.Execute(null);
        Assert(card.CurrentStep.StepId == "note" && !card.CanGoNextStep && card.ShowsSubmitButton, "last step did not expose submit button");
        card.CurrentStep.AnswerText = "全部通过后通知";

        // Go back to Step 2 and adjust order! Verify Step 1 and Step 4 preserved.
        card.SelectStepCommand.Execute(card.Steps[1]);
        Assert(card.CurrentStep.StepId == "order" && card.CurrentStep.Options[2].SelectionOrderText == "1"
            && card.CurrentStep.Options[0].SelectionOrderText == "2" && card.CurrentStep.AnswerText == "先看截图",
            "navigating back to step 2 did not preserve ordered selections or text");
        card.CurrentStep.Options[2].IsSelected = false; // remove ui -> lint becomes 1
        card.CurrentStep.Options[1].IsSelected = true;  // add unit -> 2
        card.Apply(MakeStepView(InteractionStates.Pending)); // refresh while on step 2
        Assert(card.CurrentStep.StepId == "order" && card.CurrentStep.Options[0].SelectionOrderText == "1"
            && card.CurrentStep.Options[1].SelectionOrderText == "2" && card.Steps[3].AnswerText == "全部通过后通知",
            "pending refresh lost active step or step answers");

        Assert(card.CanSubmit, "valid multi_step form should be submittable");
        card.SubmitCommand.Execute(null);
        Drain();
        Assert(calls.Count == 1 && calls[0].StepAnswers is { Count: 3 }, "skipped optional step should be omitted from step_answers");
        var answers = calls[0].StepAnswers!;
        Assert(answers[0].StepId == "mode" && answers[0].OptionIds!.SequenceEqual(["remote"]), "step 1 answer mismatch");
        Assert(answers[1].StepId == "order" && answers[1].OptionIds!.SequenceEqual(["lint", "unit"]) && answers[1].Text == "先看截图", "step 2 answer mismatch");
        Assert(answers[2].StepId == "note" && answers[2].Text == "全部通过后通知", "step 4 answer mismatch");

        // Answered compatibility
        card.Apply(MakeStepView(InteractionStates.Answered, new InteractionResponseView
        {
            AnsweredBy = "local_user", AnsweredAt = DateTimeOffset.UtcNow, OptionIds = [],
            StepAnswers = answers
        }));
        Assert(!card.IsPending && card.Steps[1].IsReadOnly && card.Steps[1].Options[0].SelectionOrderText == "1"
            && card.AnswerSummary is { } multiSummary && multiSummary.Contains("1. 静态检查 → 2. 单元测试"),
            "answered multi_step summary or read-only inspection mismatch");

        // Legacy single_choice regression check
        var legacyCalls = new List<RespondInteractionCommand>();
        var legacyId = Guid.NewGuid();
        var legacyMsgId = Guid.NewGuid();
        var legacyCard = new InteractionCardViewModel(legacyId, legacyMsgId, null, "旧单选", DateTimeOffset.UtcNow,
            (_, cmd) => { legacyCalls.Add(cmd); return Task.CompletedTask; });
        legacyCard.Apply(new InteractionView
        {
            InteractionId = legacyId, ProjectId = Guid.NewGuid(), MessageId = legacyMsgId,
            RequesterAgentId = Guid.NewGuid(), RequesterConnectorId = Guid.NewGuid(),
            Kind = InteractionKinds.SingleChoice, Title = "旧卡片", Options = [new InteractionOption { OptionId = "x", Label = "X" }],
            AllowText = false, State = InteractionStates.Pending, Version = 1,
            CreatedAt = DateTimeOffset.UtcNow, ExpiresAt = DateTimeOffset.UtcNow.AddHours(1)
        });
        legacyCard.Options[0].IsSelected = true;
        legacyCard.SubmitCommand.Execute(null);
        Drain();
        Assert(legacyCalls.Count == 1 && legacyCalls[0].StepAnswers is null && legacyCalls[0].OptionIds!.SequenceEqual(["x"]),
            "legacy single_choice submit payload regressed");
    }

    private static void VerifyRenderedThemesAndNarrow(string? output)
    {
        var group = new GroupViewModel("卡片视觉检查", "固定测试", [Colors.Teal], [], new NoOpChannel());

        var orderedCard = new InteractionCardViewModel(Guid.NewGuid(), Guid.NewGuid(), null, "有序多选", DateTimeOffset.UtcNow, (_, _) => Task.CompletedTask);
        orderedCard.Apply(new InteractionView
        {
            InteractionId = orderedCard.InteractionId, ProjectId = Guid.NewGuid(), MessageId = orderedCard.MessageId,
            RequesterAgentId = Guid.NewGuid(), RequesterConnectorId = Guid.NewGuid(), Kind = InteractionKinds.OrderedMultiChoice,
            Title = "按顺位排布执行项", Body = "选中后会标出 1、2、3 顺位。",
            Options =
            [
                new InteractionOption { OptionId = "o1", Label = "先排查主窗滚动", Description = "验证长历史定位" },
                new InteractionOption { OptionId = "o2", Label = "再修复独立窗封面" },
                new InteractionOption { OptionId = "o3", Label = "最后补齐新功能" }
            ],
            MinSelections = 1, MaxSelections = 3, AllowText = true,
            State = InteractionStates.Pending, Version = 1, CreatedAt = DateTimeOffset.UtcNow, ExpiresAt = DateTimeOffset.UtcNow.AddHours(1)
        });
        orderedCard.Options[1].IsSelected = true;
        orderedCard.Options[0].IsSelected = true;

        var multiStepCard = new InteractionCardViewModel(Guid.NewGuid(), Guid.NewGuid(), null, "多步骤", DateTimeOffset.UtcNow, (_, _) => Task.CompletedTask);
        multiStepCard.Apply(new InteractionView
        {
            InteractionId = multiStepCard.InteractionId, ProjectId = Guid.NewGuid(), MessageId = multiStepCard.MessageId,
            RequesterAgentId = Guid.NewGuid(), RequesterConnectorId = Guid.NewGuid(), Kind = InteractionKinds.MultiStep,
            Title = "多步骤核对卡", Options = [], AllowText = false,
            Steps =
            [
                new InteractionStep
                {
                    StepId = "s1", Kind = InteractionKinds.OrderedMultiChoice, Title = "排序选择",
                    Options = [new InteractionOption { OptionId = "a", Label = "项目一" }, new InteractionOption { OptionId = "b", Label = "项目二" }],
                    MinSelections = 1, MaxSelections = 2, Required = true
                },
                new InteractionStep { StepId = "s2", Kind = InteractionKinds.Text, Title = "补充意见", Required = false }
            ],
            State = InteractionStates.Pending, Version = 1, CreatedAt = DateTimeOffset.UtcNow, ExpiresAt = DateTimeOffset.UtcNow.AddHours(1)
        });
        multiStepCard.CurrentStep!.Options[0].IsSelected = true;
        group.Append(orderedCard);
        group.Append(multiStepCard);

        foreach (var theme in new[] { "Light", "Dark", "HighContrast" })
        {
            var width = theme == "HighContrast" ? 460.0 : 920.0;
            var view = new ChatView { DataContext = new ChatFixture(group) };
            view.Resources.MergedDictionaries.Add(new ResourceDictionary
                { Source = new Uri($"pack://application:,,,/HarnessHub.Client;component/Themes/Palette.{theme}.xaml") });
            var window = new Window { Content = view, Width = width, Height = 1060, ShowActivated = false, ShowInTaskbar = false };
            try
            {
                window.Show();
                WaitUntil(() => !((ChatHistoryHost)view.FindName("MessageHistory")!).IsPreparing, 3000, $"card visual {theme}");
                Drain();
                var host = (ChatHistoryHost)view.FindName("MessageHistory")!;
                Assert(host.ActiveList is { Items.Count: 2 }, $"cards missing in visual tree for {theme}");
                if (output is not null && host.ActiveList is { } activeList)
                {
                    Directory.CreateDirectory(output);
                    activeList.ScrollIntoView(orderedCard);
                    Drain();
                    view.UpdateLayout();
                    var bmp = new RenderTargetBitmap((int)Math.Ceiling(view.ActualWidth), (int)Math.Ceiling(view.ActualHeight), 96, 96, PixelFormats.Pbgra32);
                    bmp.Render(view);
                    var png = new PngBitmapEncoder();
                    png.Frames.Add(BitmapFrame.Create(bmp));
                    using var stream = File.Create(Path.Combine(output, $"interaction-cards-{theme.ToLowerInvariant()}.png"));
                    png.Save(stream);

                    if (theme == "Light" && multiStepCard.NextStepCommand.CanExecute(null))
                    {
                        multiStepCard.NextStepCommand.Execute(null);
                        Drain();
                        activeList.ScrollIntoView(multiStepCard);
                        Drain();
                        view.UpdateLayout();
                        var stepBmp = new RenderTargetBitmap((int)Math.Ceiling(view.ActualWidth), (int)Math.Ceiling(view.ActualHeight), 96, 96, PixelFormats.Pbgra32);
                        stepBmp.Render(view);
                        var stepPng = new PngBitmapEncoder();
                        stepPng.Frames.Add(BitmapFrame.Create(stepBmp));
                        using var stepStream = File.Create(Path.Combine(output, "interaction-cards-text-step-light.png"));
                        stepPng.Save(stepStream);
                        multiStepCard.PrevStepCommand.Execute(null);
                        Drain();
                    }
                }
            }
            finally { window.Close(); }
        }
    }

    private sealed class NoOpChannel : IMessageChannel
    {
        public Task<SendOutcome> SendAsync(MessageItemViewModel message) => Task.FromResult(new SendOutcome(SendState.Received, Guid.NewGuid()));
    }

    private static void WaitUntil(Func<bool> cond, int ms, string msg)
    {
        var until = DateTime.UtcNow.AddMilliseconds(ms);
        while (DateTime.UtcNow < until)
        {
            if (cond()) return;
            var frame = new DispatcherFrame();
            var timer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher.CurrentDispatcher) { Interval = TimeSpan.FromMilliseconds(20) };
            timer.Tick += (_, _) => { timer.Stop(); frame.Continue = false; };
            timer.Start();
            Dispatcher.PushFrame(frame);
        }
        if (!cond()) throw new InvalidOperationException(msg);
    }

    private static void Drain()
    {
        var frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.ContextIdle, new DispatcherOperationCallback(_ => { frame.Continue = false; return null; }), null);
        Dispatcher.PushFrame(frame);
    }

    private static void Assert(bool cond, string msg) { if (!cond) throw new InvalidOperationException(msg); }
}
