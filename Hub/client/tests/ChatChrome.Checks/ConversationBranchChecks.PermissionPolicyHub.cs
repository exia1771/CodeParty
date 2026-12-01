using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Receivers;

internal static partial class ConversationBranchChecks
{
    internal sealed partial class BranchHub
    {
        public readonly Dictionary<Guid, BranchPermissionSettingsView> PermissionPolicies = [];
        public readonly List<(SetBranchPermissionDefaultCommand Command, string Key)> DefaultPolicyWrites = [];
        public readonly List<(SetBranchMemberPermissionOverrideCommand Command, string Key)> MemberPolicyWrites = [];
        private readonly Dictionary<string, CommandResult<BranchPermissionSettingsView>> policyReplays = [];
        public Func<Guid, Task<BranchPermissionSettingsView>>? PolicyReadOverride;
        public TaskCompletionSource<bool>? HoldPolicyWrite;
        public bool LoseNextPolicyReply;
        public bool UnsupportedPolicy;
        public int AppliedPolicyWrites;

        public BranchPermissionSettingsView Policy(Guid branch)
        {
            lock (members)
            {
                if (PermissionPolicies.TryGetValue(branch, out var policy)) return policy;
                var data = members.Select(member => new BranchMemberPermissionSettingView
                {
                    MembershipId = member.MembershipId, AgentId = member.AgentId, AgentName = member.Name,
                    FollowsSession = true, EffectivePermissionMode = ReceiverPermissionModes.WorkspaceWrite,
                    IsOnline = member.Receiver?.Status == ReceiverStatuses.Live, HasNativeSession = false,
                    LiveChangeAvailable = false, State = BranchPermissionStates.NextSession, ReasonCode = "session_not_opened"
                }).ToArray();
                return PermissionPolicies[branch] = new BranchPermissionSettingsView
                {
                    BranchId = branch, DefaultPermissionMode = ReceiverPermissionModes.WorkspaceWrite, Version = 0,
                    FollowerCount = data.Length, OverrideCount = 0, UnavailableCount = 0, Members = data
                };
            }
        }

        private Task<BranchPermissionSettingsView> ReadPermissionPolicy(Guid branch)
        {
            if (UnsupportedPolicy) throw new NotSupportedException("Synthetic old Hub");
            return PolicyReadOverride?.Invoke(branch) ?? Task.FromResult(Policy(branch));
        }

        private async Task<CommandResult<BranchPermissionSettingsView>> WritePermissionPolicy(SetBranchPermissionDefaultCommand command, CommandOptions options)
        {
            lock (members) DefaultPolicyWrites.Add((command, options.IdempotencyKey));
            if (HoldPolicyWrite is { } hold) await hold.Task;
            return ApplyPermissionPolicy(command.BranchId, command.ExpectedVersion, null, command.PermissionMode, options.IdempotencyKey, command.ResetMemberOverrides);
        }

        private async Task<CommandResult<BranchPermissionSettingsView>> WritePermissionOverride(SetBranchMemberPermissionOverrideCommand command, CommandOptions options)
        {
            lock (members) MemberPolicyWrites.Add((command, options.IdempotencyKey));
            if (HoldPolicyWrite is { } hold) await hold.Task;
            return ApplyPermissionPolicy(command.BranchId, command.ExpectedVersion, command.MembershipId, command.PermissionMode, options.IdempotencyKey);
        }

        private CommandResult<BranchPermissionSettingsView> ApplyPermissionPolicy(Guid branch, long version, Guid? membership, string? mode, string key,
            bool resetMemberOverrides = false)
        {
            lock (members)
            {
                if (policyReplays.TryGetValue(key, out var replay)) return replay;
                var before = Policy(branch);
                if (before.Version != version) throw new HarnessHubBusinessException(BusinessErrorCodes.BranchConflict, "Synthetic policy version conflict");
                var common = membership is null ? mode! : before.DefaultPermissionMode;
                var data = before.Members.Select(member =>
                {
                    var overridden = resetMemberOverrides ? null : member.MembershipId == membership ? mode : member.OverridePermissionMode;
                    var effective = overridden ?? common;
                    return member with
                    {
                        OverridePermissionMode = overridden, FollowsSession = overridden is null, EffectivePermissionMode = effective,
                        State = member.State == BranchPermissionStates.Unavailable ? member.State
                            : !member.HasNativeSession ? BranchPermissionStates.NextSession : BranchPermissionStates.Pending
                    };
                }).ToArray();
                var after = before with { DefaultPermissionMode = common, Version = version + 1, Members = data,
                    FollowerCount = data.Count(member => member.FollowsSession), OverrideCount = data.Count(member => !member.FollowsSession) };
                PermissionPolicies[branch] = after;
                AppliedPolicyWrites++;
                var result = new CommandResult<BranchPermissionSettingsView> { RequestId = "synthetic", CommandId = Guid.NewGuid(), Data = after };
                policyReplays[key] = result;
                if (LoseNextPolicyReply)
                {
                    LoseNextPolicyReply = false;
                    throw new HarnessHub.Remote.DesktopTransportException(HarnessHub.Remote.DesktopTransportError.Timeout, usesProxy: false, retryable: true);
                }
                return result;
            }
        }
    }
}
