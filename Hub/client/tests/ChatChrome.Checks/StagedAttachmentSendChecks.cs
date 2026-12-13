using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using HarnessHub.Client.Behaviors;
using HarnessHub.Client.ViewModels.Branches;
using HarnessHub.Client.ViewModels.Members;
using HarnessHub.Client.Views.Chat;
using HarnessHub.Contracts.Branches;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using HarnessHub.Client.Data;
using HarnessHub.Client.Data.Connection;
using HarnessHub.Client.ViewModels;
using HarnessHub.Client.ViewModels.Chat;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Attachments;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Desktop;
using HarnessHub.Contracts.Serialization;
using HarnessHub.Remote;

internal static class StagedAttachmentSendChecks
{
    private const int AttachmentBytes = 10 * 1024 * 1024;

    public static void Run()
    {
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
        var folder = Path.Combine(Path.GetTempPath(), "HarnessHub-staging-checks-" + Guid.NewGuid().ToString("N"));
        var previousSnapshotDirectory = ComposerAttachmentReader.StagingDirectory;
        Directory.CreateDirectory(folder);
        ComposerAttachmentReader.StagingDirectory = Path.Combine(folder, "staged");
        try { Pump(CheckAsync(folder)); }
        finally
        {
            ComposerAttachmentReader.StagingDirectory = previousSnapshotDirectory;
            try { Directory.Delete(folder, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
        Console.WriteLine("PASS: desktop staged send of 12 × 10 MiB, interrupted upload, commit replay after branch/thread detach and cancel");
    }

    private static async Task CheckAsync(string folder)
    {
        var projectId = Guid.NewGuid();
        var branchId = Guid.NewGuid();
        var viewedBranchId = branchId;
        var paths = new List<string>();
        var hashes = new List<string>();
        for (var index = 0; index < 12; index++)
        {
            var image = index < 6;
            var path = Path.Combine(folder, $"check-{index}." + (image ? "png" : "txt"));
            using (var file = File.Create(path))
            {
                if (image)
                {
                    var pixels = new byte[16];
                    Array.Fill(pixels, (byte)(0xf0 + index));
                    var bitmap = BitmapSource.Create(2, 2, 96, 96, PixelFormats.Bgra32, null, pixels, 8);
                    new PngBitmapEncoder { Frames = { BitmapFrame.Create(bitmap) } }.Save(file);
                }
                else file.WriteByte((byte)index);
                file.SetLength(AttachmentBytes);
                file.Position = 0;
                hashes.Add(Convert.ToHexStringLower(SHA256.HashData(file)));
            }
            paths.Add(path);
        }

        await CheckFirstQuestionAsync([paths[0], paths[6]], [hashes[0], hashes[6]]);
        using var server = new TestServer(projectId, branchId, hashes);
        using var http = new HttpClient(server, disposeHandler: false);
        using var factory = new RemoteServiceFactory(new DesktopConnectionOptions
        {
            ServerUrl = "http://127.0.0.1:6184",
            AccessToken = "synthetic-test-only"
        }, http);
        _ = await factory.ProbeAsync();
        var set = new ServiceSet(1, null, factory, factory.Create<IQueryService>(), factory.Create<ICommandService>(),
            factory.Create<IAdminService>(), factory.Events, null);
        var channel = new ProjectMessageChannel(new ServiceGateway(() => set, null), projectId, () => viewedBranchId);
        var group = new GroupViewModel("Staging check", "Synthetic", [Colors.CadetBlue, Colors.SteelBlue], [], channel);
        group.Composer.ApplyLimit(12);
        var chips = group.Composer.AddFiles(paths);
        await WaitAsync(() => chips.All(chip => !chip.IsReading));
        Assert(chips.Count == 12 && chips.All(chip => chip.IsReady && chip.ByteSize == AttachmentBytes)
            && chips.Count(chip => chip.HasThumbnail) == 6, "twelve mixed 10 MiB files must be ready with their local previews");

        // The committed bytes are the files the composer accepted, even if the originals change before Send.
        foreach (var path in paths) File.WriteAllText(path, "changed");
        group.Draft = "Synthetic body";
        group.SendCommand.Execute(null);
        var outgoing = group.Items.OfType<MessageItemViewModel>().Single();
        await WaitAsync(() => server.CommitCount == 1);
        // A branch change replaces the visible timeline while the original commit is still in flight.
        group.ResetTimeline();
        viewedBranchId = Guid.NewGuid();
        server.LoseCommitAcknowledgement();
        await WaitAsync(() => group.HasDetachedAttachmentSends);
        Assert(outgoing.IsFailed && outgoing.Outgoing.Count == 12 && server.CommitCount == 1 && server.BeginCount == 2
            && server.ResumedItem && outgoing.MessageId is null && group.Draft.Length == 0 && !group.Composer.HasItems,
            "an unconfirmed detached commit must preserve its original id without becoming a new draft");
        Assert(group.RetryDetachedAttachmentSendsCommand.CanExecute(null), "detached commit must remain retryable");
        group.RetryDetachedAttachmentSendsCommand.Execute(null);
        await WaitAsync(() => !group.HasDetachedAttachmentSends);
        Assert(outgoing.MessageId == server.StoredMessageId && outgoing.Outgoing.Count == 0
            && server.CommitCount == 2 && server.BeginCount == 2, "retry must replay the same commit without beginning a new upload");

        viewedBranchId = branchId;
        server.HoldUpload = true;
        group.Composer.AddFiles([paths[6]]);
        await WaitAsync(() => group.Composer.HasReady);
        group.Draft = "Cancel this upload";
        group.SendCommand.Execute(null);
        var canceled = group.Items.OfType<MessageItemViewModel>().Last();
        await WaitAsync(() => server.UploadWaiting);
        Assert(canceled.IsPending && canceled.CanCancelAttachmentUpload, "upload must have a cancellable sender-only pending state");
        canceled.CancelAttachmentUploadCommand.Execute(null);
        await WaitAsync(() => !group.Items.Contains(canceled));
        Assert(server.DeleteCount == 1 && server.CommitCount == 2 && group.Draft == "Cancel this upload"
            && group.Composer.Items.Count == 1 && group.Composer.HasReady, "cancel must delete the upload and restore the draft");

        await CheckClosedThreadAsync();
    }

    private static async Task CheckFirstQuestionAsync(string[] paths, string[] hashes)
    {
        using var hub = new ConversationBranchChecks.BranchHub();
        var member = new MemberViewModel("阿澈", "", Colors.Teal, Colors.Blue, default, "", []) { AgentId = hub.Agent("阿澈") };
        var start = new StartSideQuestionInput
        {
            SourceBranchId = hub.B1, SourceMessageId = hub.Messages[hub.B1][0].MessageId, RecipientAgentId = member.AgentId
        };
        var committed = hub.Branches[0] with
        {
            BranchId = Guid.NewGuid(), IsSideQuestion = true, SideQuestionSourceBranchId = hub.B1,
            SideQuestionSourceMessageId = start.SourceMessageId, SideQuestionRecipientAgentId = member.AgentId,
            MessageCount = 1, IsActive = false
        };
        using var server = new TestServer(hub.ProjectId, hub.B1, hashes, start, committed) { HoldUpload = true };
        using var http = new HttpClient(server, disposeHandler: false);
        using var factory = new RemoteServiceFactory(new DesktopConnectionOptions
        {
            ServerUrl = "http://127.0.0.1:6184", AccessToken = "synthetic-test-only"
        }, http);
        _ = await factory.ProbeAsync();
        var set = new ServiceSet(1, null, factory, hub.Queries, hub.Commands, hub.Admin, hub.Events, null);
        var gateway = new ServiceGateway(() => set, null);
        var group = new GroupViewModel("Synthetic", "", [Colors.Teal], [member], new ProjectMessageChannel(gateway, hub.ProjectId))
            { ProjectId = hub.ProjectId };
        using var branches = new ConversationBranchesViewModel(gateway, hub.ProjectId, group);
        group.SetBranches(branches);
        branches.ApplyProject(hub.B1, hub.Revision);
        await WaitAsync(() => branches.IsListLoaded);
        var owner = new Window { ShowActivated = false, ShowInTaskbar = false };
        owner.Show();
        try
        {
            SideQuestionWindow.Open(owner, branches, member, hub.B1, start.SourceMessageId);
            var dialog = owner.OwnedWindows.OfType<SideQuestionWindow>().Single();
            var composer = (TextBox)dialog.FindName("Composer");
            var send = (Button)dialog.FindName("SendButton");
            var cancel = (Button)dialog.FindName("CancelButton");
            var tray = ComposerAttachmentInput.GetPasteTarget(composer)!;
            tray.AddFiles([paths[0]]);
            composer.Text = "Synthetic body";
            await WaitAsync(() => send.IsEnabled);
            send.Command.Execute(null);
            await WaitAsync(() => server.UploadWaiting && cancel.IsEnabled);
            Assert(!branches.HasSideQuestions && !send.IsEnabled && composer.IsReadOnly, "side published before upload");
            cancel.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await WaitAsync(() => server.DeleteCount == 1 && send.IsEnabled);
            Assert(!branches.HasSideQuestions && server.CommitCount == 0 && tray.HasReady && composer.Text == "Synthetic body"
                && !composer.IsReadOnly && dialog.IsLoaded, "cancelling staged question lost the draft or exposed a side");

            server.HoldUpload = false;
            tray.AddFiles([paths[1]]);
            await WaitAsync(() => send.IsEnabled);
            send.Command.Execute(null);
            await WaitAsync(() => server.CommitCount == 1);
            Assert(!branches.HasSideQuestions && !cancel.IsEnabled, "question visible or cancellable during commit");
            server.LoseCommitAcknowledgement();
            await WaitAsync(() => send.IsEnabled);
            Assert(composer.IsReadOnly && tray.Items.Count == 2 && !branches.HasSideQuestions
                && !((Button)dialog.FindName("AttachFileButton")).IsEnabled, "uncertain question lost its frozen attachments");
            send.Command.Execute(null);
            await WaitAsync(() => !dialog.IsLoaded);
            Assert(branches.SideQuestions.Single().BranchId == committed.BranchId && server.BeginCount == 1
                && server.CommitCount == 2 && group.RailBranches.All(row => !row.IsSideQuestion),
                "side commit replay changed upload, visibility or branch");
            Console.WriteLine("PASS: first question staged image and file, cancellation, held commit, lost receipt and replay");
        }
        finally { owner.Close(); }
    }

    private static async Task CheckClosedThreadAsync()
    {
        var channel = new HeldReplyCommit();
        var group = new GroupViewModel("Closed reply check", "Synthetic", [Colors.CadetBlue, Colors.SteelBlue], [], channel);
        var root = new MessageItemViewModel(null, "Synthetic root", DateTimeOffset.UtcNow) { MessageId = Guid.NewGuid() };
        group.Thread = new ThreadViewModel(root, group.Name, channel, _ => [], () => group.Thread is not null);
        group.Thread.Send("Synthetic reply", [new OutgoingAttachment("check.txt", "text/plain", false, [5, 7, 9])], []);
        group.Thread = null;
        channel.LoseAcknowledgement.SetResult(new SendOutcome(SendState.Failed, Error: "Synthetic lost acknowledgement"));
        await WaitAsync(() => group.HasDetachedAttachmentSends);
        Assert(group.Draft.Length == 0 && !group.Composer.HasItems, "closing a thread must not recompose an unconfirmed reply");
        group.RetryDetachedAttachmentSendsCommand.Execute(null);
        await WaitAsync(() => !group.HasDetachedAttachmentSends);
        Assert(channel.Replayed && channel.Message?.MessageId is not null && channel.Message.ParentMessageId == root.MessageId,
            "a detached reply must remain retryable into its original thread");
    }

    private static async Task WaitAsync(Func<bool> condition)
    {
        var stopAt = DateTime.UtcNow.AddSeconds(20);
        while (!condition())
        {
            if (DateTime.UtcNow >= stopAt) throw new InvalidOperationException("Desktop staged upload check timed out");
            await Task.Delay(10);
        }
    }

    private static void Pump(Task task)
    {
        var frame = new DispatcherFrame();
        _ = task.ContinueWith(_ => frame.Continue = false, TaskScheduler.Default);
        Dispatcher.PushFrame(frame);
        task.GetAwaiter().GetResult();
    }

    private static void Assert(bool condition, string failure)
    {
        if (!condition) throw new InvalidOperationException(failure);
    }

    private sealed class HeldReplyCommit : IMessageChannel
    {
        private readonly Guid branchId = Guid.NewGuid();
        private readonly Guid uploadId = Guid.NewGuid();
        public TaskCompletionSource<SendOutcome> LoseAcknowledgement { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public MessageItemViewModel? Message { get; private set; }
        public bool Replayed { get; private set; }

        public Task<SendOutcome> SendAsync(MessageItemViewModel message)
        {
            if (Message is null)
            {
                Message = message;
                message.ExpectedBranchId = branchId;
                message.AttachmentUploadId = uploadId;
                message.AttachmentCommitStarted = true;
                message.AttachmentCommitUnconfirmed = true;
                return LoseAcknowledgement.Task;
            }

            Assert(ReferenceEquals(Message, message) && message.ExpectedBranchId == branchId
                && message.AttachmentUploadId == uploadId && message.AttachmentCommitStarted, "reply retry changed its commit identity");
            Replayed = true;
            message.AttachmentCommitUnconfirmed = false;
            return Task.FromResult(new SendOutcome(SendState.Received, Guid.NewGuid()));
        }
    }

    private sealed class TestServer(Guid projectId, Guid branchId, IReadOnlyList<string> hashes,
        StartSideQuestionInput? start = null, ConversationBranchView? committed = null) : HttpMessageHandler
    {
        private const int InterruptedIndex = 4;
        private const int PrefixLength = 128 * 1024;
        private readonly Guid uploadId = Guid.NewGuid();
        private readonly Guid canceledUploadId = Guid.NewGuid();
        private readonly long[] received = new long[hashes.Count];
        private string? canceledKey;
        private IncrementalHash? partial;
        private string? messageKey;
        private readonly TaskCompletionSource loseAcknowledgement = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Guid StoredMessageId { get; } = Guid.NewGuid();
        public int BeginCount { get; private set; }
        public int CommitCount { get; private set; }
        public int DeleteCount { get; private set; }
        public bool ResumedItem { get; private set; }
        public bool HoldUpload { get; set; }
        public bool UploadWaiting { get; private set; }

        public void LoseCommitAcknowledgement() => loseAcknowledgement.SetResult();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var route = request.RequestUri!.AbsolutePath;
            if (route == "/desktop/v1/connection")
            {
                Assert(request.Headers.GetValues(AttachmentUploadProtocol.Header).Single() == AttachmentUploadProtocol.Version,
                    "capability handshake must opt in");
                return Json(Probe());
            }

            var prefix = $"/desktop/v1/projects/{projectId:D}/attachment-uploads";
            Assert(route.StartsWith(prefix, StringComparison.Ordinal), "desktop send used a wrong project or the inline route");
            if (route == prefix)
            {
                var begin = (await request.Content!.ReadFromJsonAsync<BeginAttachmentUploadRequest>(HarnessJson.Options, token))!;
                Guid? target = start is null ? branchId : null;
                Assert(begin.SideQuestion == start && begin.BranchId == target && begin.ExpectedBranchId == target,
                    "wrong first question or ordinary branch in begin");
                if (HoldUpload) canceledKey = begin.ClientMessageId;
                else Assert(begin.ClientMessageId != canceledKey, "retry reused a cancelled stage");
                if (HoldUpload)
                    return Data(new AttachmentUploadView { UploadId = canceledUploadId, ExpiresAt = DateTimeOffset.UtcNow.AddHours(1),
                        Items = [new AttachmentUploadItemView { Index = 0, ReceivedBytes = 0, State = "pending" }] });
                BeginCount++;
                messageKey ??= begin.ClientMessageId;
                Assert(begin.ClientMessageId == messageKey && begin.Items.Select(item => item.Sha256).SequenceEqual(hashes)
                    && begin.Items.All(item => item.ByteSize == AttachmentBytes), "begin must carry the same immutable ordered manifest");
                return Data(new AttachmentUploadView { UploadId = uploadId, ExpiresAt = DateTimeOffset.UtcNow.AddHours(1),
                    Items = Enumerable.Range(0, hashes.Count).Select(Item).ToArray() });
            }

            if (HoldUpload)
            {
                if (request.Method == HttpMethod.Delete)
                {
                    Assert(route == $"{prefix}/{canceledUploadId:D}", "cancel must delete only its own staged upload");
                    DeleteCount++;
                    return Data(new { });
                }
                Assert(route == $"{prefix}/{canceledUploadId:D}/items/0" && request.Method == HttpMethod.Put, "canceled upload cannot commit");
                UploadWaiting = true;
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
                throw new InvalidOperationException("Expected upload cancellation");
            }

            if (route == $"{prefix}/{uploadId:D}/commit")
            {
                var commit = (await request.Content!.ReadFromJsonAsync<AttachmentUploadCommitRequest>(HarnessJson.Options, token))!;
                Guid? target = start is null ? branchId : null;
                Assert(commit.Message.ClientMessageId == messageKey && commit.Message.BranchId == target
                    && commit.Message.ExpectedBranchId == target && commit.Message.SideQuestion == start
                    && commit.Message.SteerActiveTurn is null && commit.Message.Body == "Synthetic body"
                    && commit.Message.Attachments is null && commit.Items.Select(item => item.Sha256).SequenceEqual(hashes)
                    && request.Headers.GetValues("Idempotency-Key").Single() == $"msg-{messageKey}"
                    && received.All(bytes => bytes == AttachmentBytes), "commit must follow upload and retain the original message identity and order");
                CommitCount++;
                if (CommitCount == 1)
                {
                    await loseAcknowledgement.Task.WaitAsync(token);
                    throw new HttpRequestException("Synthetic lost commit response");
                }
                return Json(new CommandResult<SendMessageResult>
                {
                    RequestId = "req-synthetic", CommandId = Guid.NewGuid(),
                    Data = new SendMessageResult { MessageId = StoredMessageId, ThreadId = StoredMessageId,
                        CreatedAt = DateTimeOffset.UtcNow, BranchId = committed?.BranchId, Branch = committed }
                });
            }

            Assert(request.Method == HttpMethod.Put && route.StartsWith($"{prefix}/{uploadId:D}/items/", StringComparison.Ordinal),
                "unexpected staged upload request");
            var index = int.Parse(route[(route.LastIndexOf('/') + 1)..], System.Globalization.CultureInfo.InvariantCulture);
            var content = request.Content!;
            var offset = received[index];
            Assert(content.Headers.ContentLength == AttachmentBytes - offset, "PUT must declare only one file's remaining size");
            await using var body = await content.ReadAsStreamAsync(token);
            if (index == InterruptedIndex && offset == 0)
            {
                var buffer = new byte[PrefixLength];
                await body.ReadExactlyAsync(buffer, token);
                partial = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                partial.AppendData(buffer);
                received[index] = PrefixLength;
                throw new HttpRequestException("Synthetic interrupted PUT");
            }

            using var digest = offset > 0 ? partial! : IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            if (offset > 0)
            {
                Assert(content.Headers.ContentRange is { } range && range.From == PrefixLength
                    && range.To == AttachmentBytes - 1 && range.Length == AttachmentBytes, "a resumed PUT must start at the server's offset");
                ResumedItem = true;
                partial = null;
            }
            var chunk = new byte[64 * 1024];
            for (var read = await body.ReadAsync(chunk, token); read > 0; read = await body.ReadAsync(chunk, token))
            {
                received[index] += read;
                digest.AppendData(chunk.AsSpan(0, read));
            }
            Assert(received[index] == AttachmentBytes && Convert.ToHexStringLower(digest.GetHashAndReset()) == hashes[index],
                "streamed attachment bytes differ from the selected file snapshot");
            return Data(Item(index));
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) partial?.Dispose();
            base.Dispose(disposing);
        }

        private AttachmentUploadItemView Item(int index) => new()
        {
            Index = index, ReceivedBytes = received[index], State = received[index] == AttachmentBytes ? "ready" : "pending"
        };

        private static DesktopProbeResult Probe() => new(new MetaView
        {
            ProductName = "Synthetic", ApplicationVersion = "1", ContractVersion = ContractInfo.Version,
            ServerTime = DateTimeOffset.UtcNow, UiCapabilities = [], ProtocolSupport = [],
            Entries = new() { Http = true, Mcp = false, A2a = false, EventStream = false, AttachmentStaging = true, SideQuestionStart = true },
            Limits = new()
            {
                PageDefault = 20, PageMax = 100, TeamMembers = 8, ActiveRunsPerProject = 8, RootTaskDescendants = 10,
                SpanDepth = 8, SpansPerRun = 100, CommandBodyBytes = 64 * 1024 * 1024, AttachmentsPerMessage = 12,
                StagedAttachmentsPerMessage = 12, StagedAttachmentBytes = AttachmentBytes, StagedTotalBytes = 12 * AttachmentBytes
            }
        }, new ApplicationInfo("Synthetic", ContractInfo.Version));

        private static HttpResponseMessage Data<T>(T value) => Json(new { request_id = "req-synthetic", data = value });
        private static HttpResponseMessage Json<T>(T value) => new(HttpStatusCode.OK)
        {
            Content = JsonContent.Create(value, options: HarnessJson.Options)
        };
    }
}
