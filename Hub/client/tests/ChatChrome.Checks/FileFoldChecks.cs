using System.Windows.Media;
using HarnessHub.Client.ViewModels;
using HarnessHub.Client.ViewModels.Members;
using HarnessHub.Client.ViewModels.Overview.Work;
using HarnessHub.Contracts.Receivers;
using static WorkPanelChecks;

/// <summary>Fixed synthetic reports; no receiver, filesystem, or UI state is read.</summary>
internal static class FileFoldChecks
{
    public static void Run()
    {
        KnownSharedGroupKeepsFold();
        BranchAndUnixPathIdentity();
        UnknownSourcesStaySeparate();
        WindowsSpellingKeepsFold();
        Console.WriteLine("PASS: file folds retain shared-owner refreshes, isolate branch/path/unknown sources, normalize Windows spelling, and notify accessibility state");
    }

    private static void KnownSharedGroupKeepsFold()
    {
        var a = Friend("合成文件甲", Colors.CadetBlue, Colors.SteelBlue);
        var b = Friend("合成文件乙", Colors.Teal, Colors.CornflowerBlue);
        var work = new ConversationWorkViewModel { HostOf = _ => "shared-host" };
        var first = Report(a, 1, Change("a.cs", "/repo/shared", "main"));
        work.Apply(List(first), Owners(a, b));
        var header = Headers(work).Single();
        var accessibilityChanged = false;
        header.PropertyChanged += (_, args) => accessibilityChanged |= args.PropertyName == nameof(header.AccessibleName);
        header.ToggleCommand.Execute(null);
        Assert(accessibilityChanged && header.AccessibleName.Contains("已收起", StringComparison.Ordinal),
            "fold did not notify its accessibility state");
        Assert(Headers(work).Single().IsExpanded == false && !work.FileRows.OfType<WorkFileViewModel>().Any(),
            "fold left file rows projected");

        // A second friend joins the exact same reported checkout; membership is not the fold identity.
        work.Apply(List(first with { Revision = 2 }, Report(b, 1, Change("b.cs", "/repo/shared", "main"))), Owners(a, b));
        header = Headers(work).Single();
        Assert(header.Owners.Count == 2 && !header.IsExpanded && work.FileRows.Count == 1,
            "shared checkout owner gain reset its remembered fold");
        work.Apply(List(Report(b, 2, Change("b.cs", "/repo/shared", "main"))), Owners(a, b));
        header = Headers(work).Single();
        Assert(header.Owners.Single().AgentId == b.AgentId && !header.IsExpanded,
            "shared checkout owner removal reset its fold");
        header.ToggleCommand.Execute(null);
        Assert(work.FileRows.OfType<WorkFileViewModel>().Single().Owner.AgentId == b.AgentId,
            "reopening after refresh did not show the current files");
    }

    private static void BranchAndUnixPathIdentity()
    {
        var member = Friend("合成分支好友", Colors.CadetBlue, Colors.SteelBlue);
        var work = new ConversationWorkViewModel { HostOf = _ => "linux-host" };
        ReceiverWorkFile[] files =
        [
            Change("a.cs", "/repo/worktree", "main"),
            Change("b.cs", "/repo/worktree", "Main"),
            Change("c.cs", "/repo/other", "main"),
            Change("d.cs", "/repo/Worktree", "main")
        ];
        work.Apply(List(Report(member, 1, files)), Owners(member));
        Assert(Headers(work).Length == 4, "Git branch case, Linux path case, or different worktrees were merged");
        Headers(work).Single(header => header.Worktree is { Path: "/repo/worktree", Branch: "main" }).ToggleCommand.Execute(null);
        work.Apply(List(Report(member, 2, files)), Owners(member));
        Assert(Headers(work).Count(header => !header.IsExpanded) == 1
            && !Headers(work).Single(header => header.Worktree is { Path: "/repo/worktree", Branch: "main" }).IsExpanded,
            "fold leaked between branch/path identities or was lost on refresh");
        Assert(work.FileRows.OfType<WorkFileViewModel>().Count() == 3, "fold hid files from a different checkout");
    }

    private static void UnknownSourcesStaySeparate()
    {
        var a = Friend("合成未知甲", Colors.CadetBlue, Colors.SteelBlue);
        var b = Friend("合成未知乙", Colors.Teal, Colors.CornflowerBlue);
        foreach (var unknownWorktree in new[] { false, true })
        {
            var work = new ConversationWorkViewModel { HostOf = _ => unknownWorktree ? "shared-host" : null };
            var path = unknownWorktree ? null : "/repo/shared";
            var first = Report(a, 1, Change("a.cs", path, "main"));
            var second = Report(b, 1, Change("b.cs", path, "main"));
            work.Apply(List(first, second), Owners(a, b));
            Assert(Headers(work).Length == 2, "unknown host/worktree merged independent friends");
            Headers(work).Single(header => header.Owners.Single().AgentId == a.AgentId).ToggleCommand.Execute(null);
            work.Apply(List(first with { Revision = 2 }, second with { Revision = 2 }), Owners(a, b));
            Assert(!Headers(work).Single(header => header.Owners.Single().AgentId == a.AgentId).IsExpanded
                && Headers(work).Single(header => header.Owners.Single().AgentId == b.AgentId).IsExpanded
                && work.FileRows.OfType<WorkFileViewModel>().Single().Owner.AgentId == b.AgentId,
                "unknown-source fold did not persist per friend or hid another friend's files");
        }

        // Known distinct computers must also remain apart despite equal path and Git branch.
        var known = new ConversationWorkViewModel { HostOf = id => id == a.AgentId ? "host-a" : "host-b" };
        known.Apply(List(Report(a, 1, Change("a.cs", "/repo/shared", "main")),
            Report(b, 1, Change("b.cs", "/repo/shared", "main"))), Owners(a, b));
        Assert(Headers(known).Length == 2, "same checkout path on different known hosts was merged");
    }

    private static void WindowsSpellingKeepsFold()
    {
        var member = Friend("合成 Windows 好友", Colors.CadetBlue, Colors.SteelBlue);
        var host = "desktop";
        var work = new ConversationWorkViewModel { HostOf = _ => host };
        work.Apply(List(Report(member, 1, Change("a.cs", "C:/Repo/Worktree", "feature/Foo"))), Owners(member));
        Headers(work).Single().ToggleCommand.Execute(null);
        host = "DESKTOP";
        work.Apply(List(Report(member, 2, Change("a.cs", @"c:\repo\WORKTREE\", "feature/Foo"))), Owners(member));
        Assert(!Headers(work).Single().IsExpanded, "Windows host/path spelling reset a remembered fold");
        work.Apply(List(Report(member, 3, Change("a.cs", "C:/Repo/Worktree", "feature/foo"))), Owners(member));
        Assert(Headers(work).Single().IsExpanded, "Windows path normalization made Git refs case-insensitive");
        work.Apply(List(Report(member, 4, Change("a.cs", "C:/Repo/Worktree", "feature/Foo"))), Owners(member));
        Assert(!Headers(work).Single().IsExpanded, "returning to the original Git branch lost its fold");
    }

    private static ReceiverWorkFile Change(string file, string? worktree, string branch) =>
        File(file, ReceiverWorkFileChanges.Modified, 1, 0, 1) with
        {
            Worktree = worktree is null ? null : new ReceiverWorktreeView { Path = worktree, Branch = branch }
        };

    private static ReceiverWorkView Report(MemberViewModel member, long revision, params ReceiverWorkFile[] files) =>
        View(member, "synthetic-file-fold-session", revision, true, files, [], []);

    private static WorkFileGroupHeader[] Headers(ConversationWorkViewModel work) => work.FileRows.OfType<WorkFileGroupHeader>().ToArray();
    private static void Assert(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
}
