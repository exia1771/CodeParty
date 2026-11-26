using System.Net;
using System.Text.Json;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Admin;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Interactions;
using HarnessHub.Contracts.Queries;
using HarnessHub.Contracts.Serialization;
using Xunit;

namespace HarnessHub.Server.Tests;

/// <summary>Harness questions / approvals answered on a chat card (docs/contracts/harness-interactions.md).</summary>
public sealed class InteractionTests : IClassFixture<ServerTestFixture>
{
    private readonly ServerTestFixture fixture;

    public InteractionTests(ServerTestFixture fixture)
    {
        this.fixture = fixture;
    }

    private ICommandService Desktop => fixture.GetService<ICommandService>();

    [Fact]
    public async Task Choice_is_answered_on_the_desktop_and_only_the_requester_reads_the_answer()
    {
        var world = await fixture.CreateWorldAsync();
        var created = await CreateAsync(world.Developer, world.Project.ProjectId, Choice());

        Assert.Equal(InteractionStates.Pending, created.State);
        Assert.Equal("native-1", created.NativeRef);

        // The card has a place in the group timeline.
        var messages = await fixture.GetService<IQueryService>().GetMessagesAsync(world.Project.ProjectId, null, null);
        var card = Assert.Single(messages.Items, message => message.InteractionId == created.InteractionId);
        Assert.Equal("interaction", card.Kind);
        Assert.Equal(created.MessageId, card.MessageId);

        var answered = await Desktop.RespondInteractionAsync(
            world.Project.ProjectId,
            new RespondInteractionCommand { InteractionId = created.InteractionId, ExpectedVersion = created.Version, OptionIds = ["b"] },
            fixture.Options());
        Assert.Equal(InteractionStates.Answered, answered.Data.State);
        Assert.Equal(InteractionDeliveryStates.PendingDelivery, answered.Data.DeliveryState);
        Assert.Null(answered.Data.NativeRef);

        var mine = await GetAsync(world.Developer, world.Project.ProjectId, created.InteractionId);
        Assert.Equal(["b"], mine.Response!.OptionIds);
        Assert.Equal("local_user", mine.Response.AnsweredBy);
        Assert.Equal("native-1", mine.NativeRef);

        var theirs = await GetAsync(world.Lead, world.Project.ProjectId, created.InteractionId);
        Assert.Null(theirs.Response);
        Assert.Null(theirs.NativeRef);
        Assert.Equal(InteractionStates.Answered, theirs.State);

        // Answered once; a second answer is refused rather than overwriting.
        var again = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() => Desktop.RespondInteractionAsync(
            world.Project.ProjectId,
            new RespondInteractionCommand { InteractionId = created.InteractionId, ExpectedVersion = answered.Data.Version, OptionIds = ["a"] },
            fixture.Options()));
        Assert.Equal(BusinessErrorCodes.InteractionClosed, again.Code);
    }

    [Fact]
    public async Task Delivery_moves_forward_only_and_only_for_the_requesting_connector()
    {
        var world = await fixture.CreateWorldAsync();
        var projectId = world.Project.ProjectId;
        var created = await CreateAsync(world.Developer, projectId, Choice());
        var early = await PostAsync(world.Developer, projectId, CommandOperations.InteractionsDelivery,
            new ReportInteractionDeliveryCommand { InteractionId = created.InteractionId, State = "received" });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, early.StatusCode);
        Assert.Equal(BusinessErrorCodes.InvalidTransition, await ErrorCode(early));

        await Desktop.RespondInteractionAsync(projectId,
            new RespondInteractionCommand { InteractionId = created.InteractionId, ExpectedVersion = created.Version, OptionIds = ["a"] },
            fixture.Options());

        var stranger = await PostAsync(world.Lead, projectId, CommandOperations.InteractionsDelivery,
            new ReportInteractionDeliveryCommand { InteractionId = created.InteractionId, State = "received" });
        Assert.Equal(HttpStatusCode.Forbidden, stranger.StatusCode);

        var received = await fixture.SendCommandAsync<InteractionView>(world.Developer.Client, projectId, CommandOperations.InteractionsDelivery,
            new ReportInteractionDeliveryCommand { InteractionId = created.InteractionId, State = "received" });
        Assert.Equal(InteractionDeliveryStates.Received, received.Data.DeliveryState);

        var applied = await fixture.SendCommandAsync<InteractionView>(world.Developer.Client, projectId, CommandOperations.InteractionsDelivery,
            new ReportInteractionDeliveryCommand { InteractionId = created.InteractionId, State = "applied", Detail = "native request resumed" });
        Assert.Equal(InteractionDeliveryStates.Applied, applied.Data.DeliveryState);

        var backwards = await PostAsync(world.Developer, projectId, CommandOperations.InteractionsDelivery,
            new ReportInteractionDeliveryCommand { InteractionId = created.InteractionId, State = "received" });
        Assert.Equal(BusinessErrorCodes.InvalidTransition, await ErrorCode(backwards));
    }

    [Fact]
    public async Task Answers_must_match_the_request_shape()
    {
        var world = await fixture.CreateWorldAsync();
        var projectId = world.Project.ProjectId;
        var multi = await CreateAsync(world.Developer, projectId, Choice() with
        {
            Kind = InteractionKinds.MultiChoice,
            Options = [Option("a"), Option("b"), Option("c")],
            MaxSelections = 2
        });

        foreach (var bad in new[]
        {
            new RespondInteractionCommand { InteractionId = multi.InteractionId, ExpectedVersion = multi.Version, OptionIds = ["z"] },
            new RespondInteractionCommand { InteractionId = multi.InteractionId, ExpectedVersion = multi.Version, OptionIds = ["a", "a"] },
            new RespondInteractionCommand { InteractionId = multi.InteractionId, ExpectedVersion = multi.Version, OptionIds = ["a", "b", "c"] },
            new RespondInteractionCommand { InteractionId = multi.InteractionId, ExpectedVersion = multi.Version, OptionIds = [] },
            new RespondInteractionCommand { InteractionId = multi.InteractionId, ExpectedVersion = multi.Version, OptionIds = ["a"], Decision = "approve" },
            new RespondInteractionCommand { InteractionId = multi.InteractionId, ExpectedVersion = multi.Version, OptionIds = ["a"], Text = "note not allowed" }
        })
        {
            var error = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() => Desktop.RespondInteractionAsync(projectId, bad, fixture.Options()));
            Assert.Equal(BusinessErrorCodes.ValidationError, error.Code);
        }

        var stale = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() => Desktop.RespondInteractionAsync(projectId,
            new RespondInteractionCommand { InteractionId = multi.InteractionId, ExpectedVersion = multi.Version + 1, OptionIds = ["a"] },
            fixture.Options()));
        Assert.Equal(BusinessErrorCodes.VersionConflict, stale.Code);

        var text = await CreateAsync(world.Developer, projectId, new CreateInteractionCommand
        {
            Kind = InteractionKinds.Text,
            Title = "Which port?",
            NativeRef = "native-text",
            ExpiresInSeconds = 600
        });
        var empty = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() => Desktop.RespondInteractionAsync(projectId,
            new RespondInteractionCommand { InteractionId = text.InteractionId, ExpectedVersion = text.Version, Text = "  " },
            fixture.Options()));
        Assert.Equal(BusinessErrorCodes.ValidationError, empty.Code);
    }

    [Fact]
    public async Task Tool_approval_needs_execution_permission_and_is_never_answered_remotely()
    {
        var world = await fixture.CreateWorldAsync();
        var projectId = world.Project.ProjectId;
        var approval = new CreateInteractionCommand
        {
            Kind = InteractionKinds.ToolApproval,
            Title = "Run migrations",
            NativeRef = "perm-7",
            ExpiresInSeconds = 600,
            Action = new InteractionAction { Tool = "shell", Summary = "dotnet ef database update", Fingerprint = "sha256:abc" }
        };

        // A chat-and-review member can ask questions but not ask for tool approval.
        var refused = await PostAsync(world.Reviewer!, projectId, CommandOperations.InteractionsCreate, approval);
        Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);

        var missingAction = await PostAsync(world.Developer, projectId, CommandOperations.InteractionsCreate, approval with { Action = null });
        Assert.Equal(BusinessErrorCodes.ValidationError, await ErrorCode(missingAction));

        var created = await CreateAsync(world.Developer, projectId, approval);
        Assert.Equal("sha256:abc", created.Action!.Fingerprint);
        Assert.Null(created.Action.Scope);

        // The answer is a desktop-only operation: HTTP does not route it at all.
        var remote = await PostAsync(world.Lead, projectId, CommandOperations.InteractionsRespond,
            new RespondInteractionCommand { InteractionId = created.InteractionId, ExpectedVersion = created.Version, Decision = "approve" });
        Assert.False(remote.IsSuccessStatusCode);

        var rejected = await Desktop.RespondInteractionAsync(projectId,
            new RespondInteractionCommand { InteractionId = created.InteractionId, ExpectedVersion = created.Version, Decision = "reject" },
            fixture.Options());
        Assert.Equal(InteractionDecisions.Reject, rejected.Data.Response!.Decision);

        var reviewerQuestion = await CreateAsync(world.Reviewer!, projectId, Choice());
        Assert.Equal(InteractionStates.Pending, reviewerQuestion.State);
    }

    [Fact]
    public async Task Requester_can_withdraw_or_replace_its_own_pending_request()
    {
        var world = await fixture.CreateWorldAsync();
        var projectId = world.Project.ProjectId;
        var first = await CreateAsync(world.Developer, projectId, Choice());

        var foreign = await PostAsync(world.Lead, projectId, CommandOperations.InteractionsWithdraw,
            new WithdrawInteractionCommand { InteractionId = first.InteractionId, ExpectedVersion = first.Version });
        Assert.Equal(HttpStatusCode.Forbidden, foreign.StatusCode);

        var second = await CreateAsync(world.Developer, projectId, Choice() with { NativeRef = "native-2", SupersedesInteractionId = first.InteractionId });
        var replaced = await GetAsync(world.Developer, projectId, first.InteractionId);
        Assert.Equal(InteractionStates.Closed, replaced.State);
        Assert.Equal(InteractionCloseReasons.Superseded, replaced.CloseReason);

        var withdrawn = await fixture.SendCommandAsync<InteractionView>(world.Developer.Client, projectId, CommandOperations.InteractionsWithdraw,
            new WithdrawInteractionCommand { InteractionId = second.InteractionId, ExpectedVersion = second.Version, Reason = "native prompt cancelled" });
        Assert.Equal(InteractionCloseReasons.Withdrawn, withdrawn.Data.CloseReason);

        var late = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() => Desktop.RespondInteractionAsync(projectId,
            new RespondInteractionCommand { InteractionId = second.InteractionId, ExpectedVersion = withdrawn.Data.Version, OptionIds = ["a"] },
            fixture.Options()));
        Assert.Equal(BusinessErrorCodes.InteractionClosed, late.Code);
    }

    [Fact]
    public async Task Request_of_a_removed_member_reads_closed_and_cannot_be_answered()
    {
        var world = await fixture.CreateWorldAsync();
        var projectId = world.Project.ProjectId;
        var created = await CreateAsync(world.Developer, projectId, Choice());

        await fixture.GetService<IAdminService>().RemoveProjectMemberAsync(projectId, world.Developer.Agent.AgentId, fixture.Options());

        var view = await fixture.GetService<IQueryService>().GetInteractionAsync(projectId, created.InteractionId);
        Assert.Equal(InteractionStates.Closed, view.State);
        Assert.Equal(InteractionCloseReasons.RequesterLeft, view.CloseReason);

        var pending = await fixture.GetService<IQueryService>().GetInteractionsAsync(projectId, InteractionStates.Pending, null);
        Assert.DoesNotContain(pending.Items, item => item.InteractionId == created.InteractionId);

        var error = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() => Desktop.RespondInteractionAsync(projectId,
            new RespondInteractionCommand { InteractionId = created.InteractionId, ExpectedVersion = created.Version, OptionIds = ["a"] },
            fixture.Options()));
        Assert.Equal(BusinessErrorCodes.InteractionClosed, error.Code);
    }

    [Fact]
    public async Task Same_create_key_replays_one_card()
    {
        var world = await fixture.CreateWorldAsync();
        var projectId = world.Project.ProjectId;
        var key = Guid.NewGuid().ToString("N");
        var first = await fixture.SendCommandAsync<InteractionView>(world.Developer.Client, projectId, CommandOperations.InteractionsCreate, Choice(), key);
        var second = await fixture.SendCommandAsync<InteractionView>(world.Developer.Client, projectId, CommandOperations.InteractionsCreate, Choice(), key);
        Assert.Equal(first.Data.InteractionId, second.Data.InteractionId);

        var all = await fixture.GetService<IQueryService>().GetInteractionsAsync(projectId, null, null);
        Assert.Single(all.Items);
    }

    [Fact]
    public async Task Cards_work_in_a_direct_conversation_without_a_task()
    {
        var world = await fixture.CreateWorldAsync();
        var direct = await fixture.GetService<IAdminService>().OpenDirectConversationAsync(
            world.Developer.Agent.AgentId,
            new OpenDirectConversationCommand { ConnectorId = world.Developer.Connector.ConnectorId },
            fixture.Options());
        var projectId = direct.Data.ProjectId;

        // The chosen connector is the friend's selected end, so writes carry the current membership.
        var members = await fixture.GetService<IQueryService>().GetMembersAsync(projectId);
        var membershipId = Assert.Single(members.Members).MembershipId;
        var created = await CreateAsync(world.Developer, projectId, Choice() with { MembershipId = membershipId });
        var answered = await Desktop.RespondInteractionAsync(projectId,
            new RespondInteractionCommand { InteractionId = created.InteractionId, ExpectedVersion = created.Version, OptionIds = ["a"] },
            fixture.Options());
        Assert.Equal(InteractionStates.Answered, answered.Data.State);

        var withTask = await PostAsync(world.Developer, projectId, CommandOperations.InteractionsCreate, Choice() with { TaskId = Guid.NewGuid(), MembershipId = membershipId });
        Assert.False(withTask.IsSuccessStatusCode);
    }

    private static CreateInteractionCommand Choice() => new()
    {
        Kind = InteractionKinds.SingleChoice,
        Title = "Pick a storage engine",
        Body = "Both work; which do you prefer?",
        Options = [Option("a"), Option("b")],
        NativeRef = "native-1",
        ExpiresInSeconds = 600
    };

    [Fact]
    public async Task Ordered_choice_and_multi_step_submit_once_in_display_order()
    {
        var world = await fixture.CreateWorldAsync();
        var projectId = world.Project.ProjectId;
        var ordered = await CreateAsync(world.Developer, projectId, new CreateInteractionCommand
        {
            Kind = InteractionKinds.OrderedMultiChoice,
            Title = "Order these",
            Options = [Option("a"), Option("b"), Option("c")],
            MinSelections = 2,
            MaxSelections = 3,
            NativeRef = "native-ordered",
            ExpiresInSeconds = 600
        });
        var orderedAnswer = await Desktop.RespondInteractionAsync(projectId, new RespondInteractionCommand
        {
            InteractionId = ordered.InteractionId,
            ExpectedVersion = ordered.Version,
            OptionIds = ["c", "a"]
        }, fixture.Options());
        Assert.Equal(["c", "a"], orderedAnswer.Data.Response!.OptionIds);

        var form = await CreateAsync(world.Developer, projectId, new CreateInteractionCommand
        {
            Kind = InteractionKinds.MultiStep,
            Title = "A small form",
            NativeRef = "native-form",
            ExpiresInSeconds = 600,
            Steps =
            [
                new() { StepId = "first", Kind = InteractionKinds.SingleChoice, Title = "First", Options = [Option("x"), Option("y")] },
                new() { StepId = "order", Kind = InteractionKinds.OrderedMultiChoice, Title = "Order",
                    Options = [Option("a"), Option("b"), Option("c")], MinSelections = 2, MaxSelections = 2 },
                new() { StepId = "note", Kind = InteractionKinds.Text, Title = "Note", Required = false }
            ]
        });
        var answered = await Desktop.RespondInteractionAsync(projectId, new RespondInteractionCommand
        {
            InteractionId = form.InteractionId,
            ExpectedVersion = form.Version,
            StepAnswers =
            [
                new() { StepId = "first", OptionIds = ["y"] },
                new() { StepId = "order", OptionIds = ["b", "a"] }
            ]
        }, fixture.Options());
        Assert.Equal(["first", "order"], answered.Data.Response!.StepAnswers!.Select(answer => answer.StepId));
        Assert.Equal(["b", "a"], answered.Data.Response.StepAnswers!.Single(answer => answer.StepId == "order").OptionIds);

        var missingForm = await CreateAsync(world.Developer, projectId, new CreateInteractionCommand
        {
            Kind = InteractionKinds.MultiStep,
            Title = "A required form",
            NativeRef = "native-form-2",
            ExpiresInSeconds = 600,
            Steps =
            [
                new() { StepId = "first", Kind = InteractionKinds.SingleChoice, Title = "First", Options = [Option("x"), Option("y")] },
                new() { StepId = "note", Kind = InteractionKinds.Text, Title = "Note" }
            ]
        });
        var missing = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() => Desktop.RespondInteractionAsync(projectId,
            new RespondInteractionCommand
            {
                InteractionId = missingForm.InteractionId,
                ExpectedVersion = missingForm.Version,
                StepAnswers = [new() { StepId = "first", OptionIds = ["y"] }]
            }, fixture.Options()));
        Assert.Equal(BusinessErrorCodes.ValidationError, missing.Code);
    }

    private static InteractionOption Option(string id) => new() { OptionId = id, Label = "Option " + id };

    private async Task<InteractionView> CreateAsync(Member member, Guid projectId, CreateInteractionCommand command)
    {
        var result = await fixture.SendCommandAsync<InteractionView>(member.Client, projectId, CommandOperations.InteractionsCreate, command);
        return result.Data;
    }

    private async Task<InteractionView> GetAsync(Member member, Guid projectId, Guid interactionId)
    {
        using var response = await member.Client.GetAsync($"/api/v1/projects/{projectId}/interactions/{interactionId}");
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, text);
        using var document = JsonDocument.Parse(text);
        return document.RootElement.GetProperty("data").Deserialize<InteractionView>(HarnessJson.Options)!;
    }

    private Task<HttpResponseMessage> PostAsync(Member member, Guid projectId, string operation, object payload) =>
        fixture.PostCommandRawAsync(member.Client, projectId, operation, JsonSerializer.SerializeToElement(payload, HarnessJson.Options));

    private static async Task<string> ErrorCode(HttpResponseMessage response)
    {
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return document.RootElement.GetProperty("error").GetProperty("code").GetString() ?? string.Empty;
    }
}
