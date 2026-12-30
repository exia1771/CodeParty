using System.Text.RegularExpressions;
using HarnessHub.Contracts.Localization;

namespace HarnessHub.Application.Localization;

/// <summary>Bilingual (zh-CN / en) server copy catalog preserving null-language baseline defaults.</summary>
public static partial class ServerText
{
    public static string LocalizeError(string message, string? language = null)
    {
        if (string.IsNullOrEmpty(message)) return message;
        var target = HarnessLanguage.Normalize(language ?? RequestLanguageContext.Current);
        if (target is null) return message;

        if (target == HarnessLanguage.En)
        {
            if (ZhToEn.TryGetValue(message, out var en)) return en;
            return message;
        }

        if (EnToZh.TryGetValue(message, out var zh)) return zh;
        return TranslatePatternToZh(message) ?? message;
    }

    public static string NotFound(string resource, string? language = null)
    {
        var target = HarnessLanguage.Normalize(language ?? RequestLanguageContext.Current);
        if (target is null) return $"{resource} does not exist in this project.";
        if (target == HarnessLanguage.En) return $"{resource} does not exist in this project.";
        return $"当前项目中不存在{TranslateResourceZh(resource)}。";
    }

    public static string DepartedFriend(string? language = null) =>
        HarnessLanguage.Normalize(language ?? RequestLanguageContext.Current) == HarnessLanguage.En
            ? "Departed friend"
            : "已离开的好友";

    public static IReadOnlyList<string> UsageDashboardNotes(int unknownDatesExcluded, bool emptyEntries, string? language = null)
    {
        var target = HarnessLanguage.Normalize(language ?? RequestLanguageContext.Current);
        if (target != HarnessLanguage.ZhCn)
        {
            var notes = new List<string>
            {
                "Tokens come from completed Receiver turns; lifetime cost is estimated separately and is not filtered by date or model.",
                "A task project's activity already covered by Run telemetry is not counted from the ledger."
            };
            if (unknownDatesExcluded > 0)
            {
                notes.Add($"{unknownDatesExcluded} completed turns have no native completion time and are outside the selected date range.");
            }
            if (emptyEntries)
            {
                notes.Add("No completed-turn usage matches this query; unknown is not zero.");
            }
            return notes;
        }

        var zhNotes = new List<string>
        {
            "Token 统计来自已完成的接收端轮次；累计费用估算单独统计，不受日期或模型筛选条件影响。",
            "已由 Run 遥测统计的委托任务活动不会从台账重复计入。"
        };
        if (unknownDatesExcluded > 0)
        {
            zhNotes.Add($"另有 {unknownDatesExcluded} 条已完成轮次缺少原生完成时间，未计入所选日期范围。");
        }
        if (emptyEntries)
        {
            zhNotes.Add("当前筛选条件下没有匹配的已完成轮次用量；未知不代表 0。");
        }
        return zhNotes;
    }

    public static (string TokenBasis, string DateBasis, string CostBasis) UsageDashboardBases(string? language = null, bool clientTimeZone = false) =>
        HarnessLanguage.Normalize(language ?? RequestLanguageContext.Current) == HarnessLanguage.ZhCn
            ? (
                "统计为已上报输入 + 输出 Token；缓存读取与推理输出属于其子集，不会重复累加",
                clientTimeZone
                    ? "台账按轮次完成日期统计，Run 按开始日期统计；缺少时间的数据归入未知日期"
                    : "台账以原生轮次完成时间（UTC）为准；Run 来源以开始时间 started_at（UTC）为准；null 表示日期未知",
                "有数据时按接收端单轮估算价格计算；累计估算单独统计"
            )
            : (
                "reported input + output; cached input and reasoning output are subsets and never added again",
                clientTimeZone
                    ? "ledger: turn completion date; run: start date; timestamps missing are grouped under unknown date"
                    : "ledger: native turn completion time (UTC); run source: run started_at (UTC); null = unknown date",
                "per-turn Receiver price estimate when available; lifetime estimates are separate"
            );

    private static string TranslateResourceZh(string resource) => resource switch
    {
        "Project" => "项目",
        "Conversation" => "会话",
        "Branch" or "Conversation branch" => "会话分支",
        "Branch session" => "分支会话",
        "Membership" or "Member" => "成员",
        "Friend" => "好友",
        "Team" => "团队",
        "Task" => "任务",
        "Dependency task" => "依赖任务",
        "Run" => "执行记录",
        "Message" => "消息",
        "Parent message" => "父消息",
        "Interaction" => "交互卡片",
        "Artifact" => "成果",
        "Attachment" => "附件",
        "Attachment file" => "附件文件",
        "Attachment upload" => "附件上传任务",
        "Attachment upload item" => "附件上传项",
        "Proposal" => "委托提案",
        "Execution approval" => "执行授权申请",
        "Question" => "提问",
        "Handoff" => "交接申请",
        "Decision provider" => "裁决提供方",
        "Decision preset" => "裁决预设",
        "Discovered receiver" => "待认领接收端",
        "Execution span" => "执行阶段",
        "Shared MCP" => "共享 MCP",
        "Shared Skill" => "共享 Skill",
        "Skill request" => "Skill 安装请求",
        "Background helper" => "后台帮手",
        "Turn stop request" => "停止轮次请求",
        "Receiver" => "接收端",
        "Receiver credential" => "接收端凭据",
        "Receiver event failure" => "接收端投递失败记录",
        "Access token" => "访问令牌",
        "File" => "文件",
        "Clone" => "分身实例",
        "Task conversation" => "任务会话",
        "Source event" => "源事件",
        "Source delivery" => "源投递记录",
        "A reply of this action" => "该操作对应的回复",
        "Desktop service" => "桌面端服务",
        _ => resource
    };

    private static string? TranslatePatternToZh(string message)
    {
        var match = NotFoundRegex().Match(message);
        if (match.Success) return $"当前项目中不存在{TranslateResourceZh(match.Groups[1].Value)}。";

        match = NotFoundLegacyRegex().Match(message);
        if (match.Success) return $"未找到{TranslateResourceZh(match.Groups[1].Value)}。";

        match = MemberLacksRegex().Match(message);
        if (match.Success) return $"当前已认证成员缺少 {match.Groups[1].Value} 权限。";

        match = TargetLacksRegex().Match(message);
        if (match.Success) return $"目标成员缺少 {match.Groups[1].Value} 权限。";

        match = EventRedeliverRegex().Match(message);
        if (match.Success) return $"此事件无法重新投递：{match.Groups[1].Value}";

        match = DecisionHttpStatusRegex().Match(message);
        if (match.Success) return $"Google Decisions API 返回了 HTTP {match.Groups[1].Value}。";

        match = DecisionMaxQuestionsRegex().Match(message);
        if (match.Success) return $"Google Decisions API 单次请求最多支持 {match.Groups[1].Value} 个问题。";

        match = DecisionMissingRegex().Match(message);
        if (match.Success) return $"Google Decisions API 响应缺少 {match.Groups[1].Value}。";

        match = DecisionInvalidRegex().Match(message);
        if (match.Success) return $"Google Decisions API 返回了无效的 {match.Groups[1].Value}。";

        match = ChoiceRangeRegex().Match(message);
        if (match.Success) return $"选择题必须提供 {match.Groups[1].Value} 到 {match.Groups[2].Value} 个选项。";

        match = ScoreRangeRegex().Match(message);
        if (match.Success) return $"评分题必须提供 {match.Groups[1].Value} 到 {match.Groups[2].Value} 个等级。";

        match = DecisionFieldLenRegex().Match(message);
        if (match.Success) return $"该字段长度必须在 1–{match.Groups[1].Value} 个字符之间。";

        match = ExecutionStateRegex().Match(message);
        if (match.Success) return $"该执行授权申请当前已处于 {match.Groups[1].Value} 状态。";

        match = ProposalStateRegex().Match(message);
        if (match.Success) return $"该委托提案当前已处于 {match.Groups[1].Value} 状态。";

        match = DeliveryTransitionRegex().Match(message);
        if (match.Success) return $"投递状态不能从 {match.Groups[1].Value} 流转到 {match.Groups[2].Value}。";

        match = FieldRangeNoCtrlRegex().Match(message);
        if (match.Success) return $"{match.Groups[1].Value} 必须为 {match.Groups[2].Value}–{match.Groups[3].Value} 个字符，且不能包含控制字符。";

        match = FieldMaxNoCtrlRegex().Match(message);
        if (match.Success) return $"{match.Groups[1].Value} 最多为 {match.Groups[2].Value} 个字符，且不能包含控制字符。";

        match = FieldAsciiRegex().Match(message);
        if (match.Success) return $"{match.Groups[1].Value} 必须为 1–{match.Groups[2].Value} 个可见 ASCII 字符。";

        match = FieldRangeRegex().Match(message);
        if (match.Success) return $"{match.Groups[1].Value} 必须为 {match.Groups[2].Value}–{match.Groups[3].Value} 个字符。";

        match = FieldMaxRegex().Match(message);
        if (match.Success) return $"{match.Groups[1].Value} 最多为 {match.Groups[2].Value} 个字符。";

        match = ChooseOptionsRegex().Match(message);
        if (match.Success) return $"请选择 {match.Groups[1].Value}–{match.Groups[2].Value} 个选项。";

        match = RequiredStepRegex().Match(message);
        if (match.Success) return $"缺少必填步骤“{match.Groups[1].Value}”。";

        match = RequiredCheckArtifactRegex().Match(message);
        if (match.Success) return $"当前成果未满足必需检查项 {match.Groups[1].Value}。";

        match = RequiredCheckRegex().Match(message);
        if (match.Success) return $"尚未满足必需检查项 {match.Groups[1].Value}。";

        match = OperationUnavailableRegex().Match(message);
        if (match.Success) return $"当前入口不支持操作“{match.Groups[1].Value}”。";

        match = UnknownPermRegex().Match(message);
        if (match.Success) return $"未知权限：{match.Groups[1].Value}。";

        match = ActivePermsRegex().Match(message);
        if (match.Success) return $"权限必须是有效键值：{match.Groups[1].Value}。";

        match = MultiStepCountRegex().Match(message);
        if (match.Success) return $"多步交互需要 1–{match.Groups[1].Value} 个步骤。";

        match = OptionsCountRegex().Match(message);
        if (match.Success) return $"选项列表必须包含 2–{match.Groups[1].Value} 项。";

        match = ExpiryRangeRegex().Match(message);
        if (match.Success) return $"expires_in_seconds 必须在 {match.Groups[1].Value}–{match.Groups[2].Value} 之间。";

        match = TtlRangeRegex().Match(message);
        if (match.Success) return $"ttl_seconds 必须在 {match.Groups[1].Value}–{match.Groups[2].Value} 之间。";

        match = ChunkCountRegex().Match(message);
        if (match.Success) return $"chunk_count 必须在 0–{match.Groups[1].Value} 之间。";

        match = ActiveRunsLimitRegex().Match(message);
        if (match.Success) return $"该项目已达到 {match.Groups[1].Value} 个运行中任务的上限。";

        match = TeamMembersLimitRegex().Match(message);
        if (match.Success) return $"团队成员数量不能超过 {match.Groups[1].Value} 人。";

        match = ProjectMembersLimitRegex().Match(message);
        if (match.Success) return $"项目成员数量不能超过 {match.Groups[1].Value} 人。";

        match = BranchesLimitRegex().Match(message);
        if (match.Success) return $"单个会话最多保留 {match.Groups[1].Value} 个分支。";

        match = RootDescendantsLimitRegex().Match(message);
        if (match.Success) return $"根委托的子任务数量不能超过 {match.Groups[1].Value} 个。";

        match = SpansPerRunLimitRegex().Match(message);
        if (match.Success) return $"单次执行最多包含 {match.Groups[1].Value} 个执行阶段。";

        match = SpanDepthLimitRegex().Match(message);
        if (match.Success) return $"执行阶段嵌套深度不能超过 {match.Groups[1].Value} 层。";

        match = SkillFilesCountRegex().Match(message);
        if (match.Success) return $"Skill 包必须包含 1 到 {match.Groups[1].Value} 个文件。";

        match = SkillBundleBytesRegex().Match(message);
        if (match.Success) return $"Skill 包总大小超过 {match.Groups[1].Value} 字节限制。";

        match = SharedSkillsLimitRegex().Match(message);
        if (match.Success) return $"单个团队最多只能配置 {match.Groups[1].Value} 个共享 Skill 定义。";

        match = ActiveCredsLimitRegex().Match(message);
        if (match.Success) return $"单个团队最多只能持有 {match.Groups[1].Value} 个有效的接收端凭据。";

        match = AttachmentCountRegex().Match(message);
        if (match.Success) return $"attachments 最多只能包含 {match.Groups[1].Value} 项。";

        match = RegisterAttachmentsMaxRegex().Match(message);
        if (match.Success) return $"单次最多注册 {match.Groups[1].Value} 个附件。";

        match = AttachmentIdsMaxRegex().Match(message);
        if (match.Success) return $"attachment_ids 最多只能包含 {match.Groups[1].Value} 个唯一 ID。";

        match = MentionsMaxRegex().Match(message);
        if (match.Success) return $"mentions 最多只能包含 {match.Groups[1].Value} 个成员 ID。";

        match = ExtensionMentionsMaxRegex().Match(message);
        if (match.Success) return $"每条消息最多允许包含 {match.Groups[1].Value} 个扩展引用。";

        match = AcceptanceMaxRegex().Match(message);
        if (match.Success) return $"验收条件必须包含 1–{match.Groups[1].Value} 项。";

        match = OpenItemsMaxRegex().Match(message);
        if (match.Success) return $"open_items 最多只能包含 {match.Groups[1].Value} 项。";

        match = ContextBranchesMaxRegex().Match(message);
        if (match.Success) return $"context_branch_ids 最多只能包含 1–{match.Groups[1].Value} 项。";

        match = CapabilitiesMaxRegex().Match(message);
        if (match.Success) return $"capabilities 最多只能包含 {match.Groups[1].Value} 项。";

        match = ThoughtSummaryIdsMaxRegex().Match(message);
        if (match.Success) return $"每次调用最多查询 {match.Groups[1].Value} 个消息 ID。";

        match = ForegroundBranchesAllRegex().Match(message);
        if (match.Success) return $"跨桌面客户端的前台会话分支合计最多为 {match.Groups[1].Value} 个。";

        match = ForegroundBranchesRegex().Match(message);
        if (match.Success) return $"前台会话分支最多只能选择 {match.Groups[1].Value} 个。";

        match = SnapshotFilesMaxRegex().Match(message);
        if (match.Success) return $"每次工作快照最多包含 {match.Groups[1].Value} 个文件。";

        match = SnapshotStepsMaxRegex().Match(message);
        if (match.Success) return $"每次工作快照最多包含 {match.Groups[1].Value} 个步骤。";

        match = SnapshotPlanMaxRegex().Match(message);
        if (match.Success) return $"每次工作快照最多包含 {match.Groups[1].Value} 条计划项。";

        match = ItemsPerGroupMaxRegex().Match(message);
        if (match.Success) return $"每组最多包含 {match.Groups[1].Value} 个工作条目。";

        match = PathsPerItemMaxRegex().Match(message);
        if (match.Success) return $"每条工作条目最多包含 {match.Groups[1].Value} 个路径。";

        match = TasksMaxRegex().Match(message);
        if (match.Success) return $"每次快照最多包含 {match.Groups[1].Value} 个后台任务。";

        match = OperationsPerTaskMaxRegex().Match(message);
        if (match.Success) return $"每个任务最多保留 {match.Groups[1].Value} 条操作记录。";

        match = OperationFilesMaxRegex().Match(message);
        if (match.Success) return $"每次操作最多包含 {match.Groups[1].Value} 个文件目标。";

        match = RouteReceiptsMaxRegex().Match(message);
        if (match.Success) return $"单次同步最多包含 {match.Groups[1].Value} 条路由回执。";

        match = ScopeEntriesMaxRegex().Match(message);
        if (match.Success) return $"scope 最多包含 {match.Groups[1].Value} 项。";

        match = ContractVersionRegex().Match(message);
        if (match.Success) return $"仅支持契约版本 {match.Groups[1].Value}。";

        match = IdempotencyMustBeRegex().Match(message);
        if (match.Success) return $"此接收端命令的 idempotency_key 必须为“{match.Groups[1].Value}”。";

        match = IdempotencyPrefixRegex().Match(message);
        if (match.Success) return $"receivers.thoughts 的 idempotency_key 必须以“{match.Groups[1].Value}”开头。";

        match = SkillDuplicatePathRegex().Match(message);
        if (match.Success) return $"Skill 文件路径重复或存在大小写冲突：{match.Groups[1].Value}。";

        match = SkillCasingConflictRegex().Match(message);
        if (match.Success) return $"Skill 目录大小写冲突：{match.Groups[1].Value} 与 {match.Groups[2].Value}。";

        match = SkillDirConflictRegex().Match(message);
        if (match.Success) return $"Skill 文件路径与目录名称冲突：{match.Groups[1].Value}。";

        match = SkillReservedNameRegex().Match(message);
        if (match.Success) return $"Skill 文件路径包含 Windows 保留名称：{match.Groups[1].Value}。";

        match = ReceiverTelemetryFieldRequiredRegex().Match(message);
        if (match.Success) return $"{match.Groups[1].Value} 为必填项。";

        match = CapabilityUnknownRegex().Match(message);
        if (match.Success) return $"{match.Groups[1].Value} 不是已知的接收端能力标识。";

        match = CumulativeDowngradeRegex().Match(message);
        if (match.Success) return $"{match.Groups[1].Value} 不能从已上报值降级为估算值。";

        match = CumulativeUnknownRegex().Match(message);
        if (match.Success) return $"{match.Groups[1].Value} 已有累计值后不能回退为未知。";

        match = CumulativeDecreaseRegex().Match(message);
        if (match.Success) return $"{match.Groups[1].Value} 的已上报累计值不能减少。";

        match = CapabilityStateRegex().Match(message);
        if (match.Success) return $"{match.Groups[1].Value}.state 无效。";

        match = CapabilityReasonRegex().Match(message);
        if (match.Success) return $"{match.Groups[1].Value}.reason 与当前状态不匹配。";

        match = CoverageSelfUnsupportedRegex().Match(message);
        if (match.Success) return $"{match.Groups[1].Value}.coverage 必须为 self 或 unsupported。";

        return null;
    }

    private static readonly Dictionary<string, string> ZhToEn = new(StringComparer.Ordinal)
    {
        ["已有聊天记录，文件夹已锁定"] = "The folder is locked because messages already exist.",
        ["接收端设置已更新，请重新打开后再选择。"] = "Receiver settings changed; reopen the picker before selecting.",
        ["请从会话的文件夹入口更改自动选端所用的目录。"] = "Change the directory used for automatic receiver selection from the conversation folder settings.",
        ["在锁定接收端的群聊中，请通过邀请好友授予接入权限。"] = "In a receiver-locked group conversation, grant receiver access when inviting the friend.",
        ["向这个群聊邀请好友时需要指定接收端。"] = "Specify a receiver when inviting a friend to this group conversation.",
        ["请选择已上线的接收端。"] = "Select an online receiver.",
        ["请选择接收端上的绝对目录。"] = "Select an absolute directory on the receiver.",
        ["接收端尚未确认支持此分支。请等接收端就绪后再发送。"] = "The receiver has not confirmed support for this branch yet. Wait until the receiver is ready before sending.",
        ["能访问此文件夹的接收端当前离线。"] = "The receiver with access to this folder is currently offline.",
        ["多个接收端能访问此文件夹，请在会话中指定一个。"] = "Multiple receivers can access this folder; specify one in this conversation.",
        ["请先给此会话选择文件夹，或手动指定接收端。"] = "Select a folder for this conversation first, or choose a receiver manually.",
        ["此文件夹没有匹配的接收端。请检查好友的本机工作目录设置。"] = "No receiver matches this folder. Check the friend's local workspace settings.",
        ["这个群聊的接收端在选定后锁定。"] = "Receivers in this group conversation are locked once selected.",
        ["请先结束该好友在此会话中的执行。"] = "Finish or stop the friend's active execution in this conversation first.",
        ["请先处理该接收端待确认的卡片。"] = "Resolve pending interaction cards for this receiver before switching.",
        ["请等当前接收端空闲后再切换。"] = "Wait until the current receiver is idle before switching.",
        ["该接入 Token 已配对到另一安装实例。请在好友资料生成新的 Token。"] = "This access token is already paired to another installation. Generate a new token in the friend's profile.",
        ["接收端还没有有效的租约，请重新连接。"] = "The receiver does not have an active lease yet; reconnect and try again.",
        ["分支专属好友暂不支持在独立旁问分支中接收消息。"] = "Branch-scoped friends do not support receiving messages in a separate side-question branch.",
        ["创建旁问请直接随首条消息提交，不再创建空旁问分支。"] = "Start a side question with its first message instead of creating an empty side-question branch.",
        ["旁问只能发给选定的好友。"] = "A side question can only be sent to the selected friend.",
        ["旁问只能发给当前私聊好友。"] = "A side question in a direct conversation can only be sent to that friend.",
        ["请为旁问选择一位好友。"] = "Select a friend for this side question."
    };

    private static readonly Dictionary<string, string> EnToZh = new(StringComparer.Ordinal)
    {
        ["The folder is locked because messages already exist."] = "已有聊天记录，文件夹已锁定",
        ["An unexpected server error occurred."] = "服务端发生未知错误。",
        ["The request body is not valid contract JSON."] = "请求体不是有效的契约 JSON。",
        ["The request could not be read."] = "无法读取请求内容。",
        ["The Host header is not allowed."] = "不允许使用该 Host 请求头。",
        ["The browser origin is not allowed."] = "不允许来自该浏览器源（Origin）的请求。",
        ["The request Host or browser Origin is not allowed."] = "不允许该请求的 Host 或浏览器 Origin。",
        ["A bearer token is required."] = "需要提供访问令牌（Bearer Token）。",
        ["The bearer token is not recognized."] = "无法识别该访问令牌。",
        ["A bearer credential is required."] = "需要提供访问凭据。",
        ["A receiver credential is required."] = "需要提供接收端凭据。",
        ["The receiver credential is not recognized."] = "无法识别该接收端凭据。",
        ["The receiver credential is revoked."] = "该接收端凭据已被吊销。",
        ["The receiver credential of this discovery is revoked."] = "此发现请求对应的接收端凭据已被吊销。",
        ["Announce requires a receiver credential."] = "声明接口需要接收端凭据。",
        ["The access token is revoked or expired."] = "访问令牌已被吊销或已过期。",
        ["The connector credential is revoked or expired."] = "接入端凭据已被吊销或已过期。",
        ["The connector is revoked."] = "接入端已被吊销。",
        ["The connector or friend is no longer active."] = "该接入端或好友已停用。",
        ["This rule set contains free-text friend targets. Upgrade the desktop client before editing it."] = "该规则集包含自由文本推荐好友，请升级桌面客户端后再编辑。",
        ["This group has free-text friend targets that cannot be overwritten by an older desktop client. Upgrade the desktop client before replacing rules."] = "该群聊规则包含自由文本推荐好友，请升级桌面客户端后再执行替换导入。",
        ["This preset contains free-text friend targets. Upgrade the desktop client before importing it."] = "该预设包含自由文本推荐好友，请升级桌面客户端后再导入。",
        ["A rule cannot specify both agent_id and target_text."] = "单条规则不能同时指定好友 ID 与自由文本目标。",
        ["The member is archived."] = "该好友成员已归档。",
        ["The connector principal is incomplete."] = "接入端身份信息不完整。",
        ["The server is busy storing data. Retry the request."] = "服务端数据库正忙，请稍后重试。",
        ["The Idempotency-Key header is required."] = "缺少必填的 Idempotency-Key 请求头。",
        ["The command envelope is required."] = "请求中缺少命令体。",
        ["payload is required."] = "缺少 payload 字段。",
        ["payload must be a JSON object."] = "payload 必须是 JSON 对象。",
        ["Desktop protocol version 1 is required."] = "需要桌面端协议版本 1。",
        ["Desktop service not found."] = "未找到对应的桌面端服务。",
        ["A desktop call is required."] = "缺少桌面端调用内容。",
        ["The desktop method is not supported."] = "当前不支持该桌面端方法。",
        ["The desktop argument count is invalid."] = "桌面端调用参数数量无效。",
        ["A required desktop argument is null."] = "桌面端必填调用参数为 null。",
        ["A desktop connection session is required."] = "需要提供桌面端连接会话标识。",
        ["A desktop session identifier is required."] = "需要提供桌面端会话标识符。",
        ["The desktop protocol version is incompatible."] = "桌面端协议版本不兼容。",
        ["Administration is available only inside the desktop host."] = "管理功能仅限桌面端本机调用。",
        ["This action is only available to the local administrator."] = "此操作仅限本机管理员执行。",
        ["Only the local Hub may run maintenance."] = "仅本机 Hub 可以执行维护操作。",
        ["Only the desktop user may browse inactive conversation branches."] = "仅桌面端用户可浏览非当前会话分支。",
        ["Only the desktop user may read personal message marks."] = "仅桌面端用户可读取个人消息标记。",
        ["Only the desktop user may request workspace resources."] = "仅桌面端用户可请求工作区资源。",
        ["Only the desktop user may view browser previews."] = "仅桌面端用户可查看浏览器预览。",
        ["Only the desktop administrator can browse a receiver."] = "仅桌面端管理员可浏览接收端目录。",
        ["Only the desktop administrator can verify a receiver directory."] = "仅桌面端管理员可校验接收端目录。",
        ["Only the desktop can read receiver event failures."] = "仅桌面端可读取接收端事件投递失败记录。",
        ["Only the desktop may read branch permission settings."] = "仅桌面端可读取分支权限设置。",
        ["Decision configuration is available only to the desktop administrator."] = "裁决器配置仅限桌面端管理员使用。",
        ["Task history is available only on the desktop."] = "任务历史记录仅限桌面端查看。",
        ["The desktop does not specify a membership."] = "桌面端不应指定 membership。",

        // Workspace / branch / receiver errors
        ["Create a conversation branch first."] = "请先创建一个会话分支。",
        ["The conversation's active branch has changed; refresh before continuing."] = "当前活动会话分支已变更，请刷新后重试。",
        ["This card belongs to another branch."] = "该交互卡片属于其他会话分支。",
        ["The branch is already active."] = "该分支已是当前活动分支。",
        ["The branch changed since it was read; refresh before renaming."] = "读取后该分支已发生变更，请刷新后再重命名。",
        ["The branch changed since it was read; refresh before changing its settings."] = "读取后该分支已发生变更，请刷新后再修改设置。",
        ["The branch changed since it was read; refresh before deleting."] = "读取后该分支已发生变更，请刷新后再删除。",
        ["The branch permission settings changed; refresh before saving."] = "分支权限设置已变更，请刷新后再保存。",
        ["A direct conversation has no group message settings."] = "私聊不支持群消息设置。",
        ["A direct conversation has no group policies to change."] = "私聊没有可修改的群组策略。",
        ["The idle-close threshold is a group setting."] = "空闲关闭阈值仅适用于群聊。",
        ["Finish or stop the active execution before changing the conversation branch."] = "请先完成或停止当前运行中的执行，再切换会话分支。",
        ["Finish or stop the active execution before starting a new session."] = "请先完成或停止当前运行中的执行，再启动新会话。",
        ["A member's receiver does not support workspace sessions, so it cannot follow a branch change."] = "部分成员的接收端不支持工作区会话，无法跟随切换会话分支。",
        ["The selected receiver does not support workspace sessions."] = "所选接收端不支持工作区会话。",
        ["The selected receiver does not support branch sessions."] = "所选接收端不支持多分支会话。",
        ["The selected receiver does not support session permissions."] = "所选接收端不支持会话权限切换。",
        ["The selected receiver does not support stopping the current turn."] = "所选接收端不支持停止当前轮次。",
        ["The receiver does not support changing permissions in the current session."] = "该接收端不支持在当前会话中切换权限模式。",
        ["The receiver does not support workspace resource reads."] = "该接收端不支持读取工作区资源。",
        ["The receiver must be connected before starting a new session."] = "请先连接接收端，再启动新会话。",
        ["The receiver must be connected before retrying a branch session."] = "请先连接接收端，再重试该分支会话。",
        ["The receiver is busy; wait for the current turn to finish."] = "接收端正在处理当前轮次，请稍后再试。",
        ["A session request is already pending."] = "已有正在等待处理的会话请求。",
        ["A branch session request is already pending."] = "已有正在等待处理的分支会话请求。",
        ["The branch session is busy; wait for its current turn to finish."] = "该分支会话正在忙碌，请等待当前轮次完成。",
        ["The branch session belongs to a previous receiver."] = "该分支会话属于先前的接收端。",
        ["The branch session state is unknown; wait for a current receiver report."] = "该分支会话状态未知，请等待接收端上报最新状态。",
        ["Answer or close the branch's pending interaction before retrying its session."] = "请先处理或关闭该分支中待响应的交互卡片，再重试会话。",
        ["Wait for the branch's background work to finish before retrying its session."] = "请等待该分支的后台工作完成后再重试会话。",
        ["Close the other branch sessions before changing their shared workspace."] = "请先关闭其他分支会话，再更改它们共享的工作目录。",
        ["Change the member workspace through its base session."] = "请通过基础会话修改成员工作目录。",
        ["The workspace path contains control characters."] = "工作目录路径包含无效的控制字符。",
        ["The workspace path must be absolute."] = "工作目录必须是绝对路径。",
        ["A private Harness state directory cannot be selected as a workspace."] = "不能将私有 .harness 状态目录选作工作区。",
        ["Private Harness state cannot be sent as a path attachment."] = "不能将私有 Harness 状态目录作为路径附件发送。",
        ["Choose an absolute Windows directory for this receiver."] = "请为该接收端选择一个绝对 Windows 目录。",
        ["Choose automatic routing or specify one receiver."] = "请选择自动选端或指定一个接收端。",
        ["Select an active receiver belonging to this friend."] = "请选择属于该好友的在线接收端。",
        ["This conversation member has a fixed receiver."] = "该成员在此会话中的接收端已固定。",
        ["Choose a participation connector first."] = "请先选择用于参与对话的接入端。",
        ["Choose workspace_write, full_access, or follow the session where allowed."] = "请选择工作区可写（workspace_write）、完全访问（full_access）或在允许时跟随会话。",
        ["The native session must be ready before changing its permissions."] = "原生会话就绪后才能修改权限模式。",
        ["The native session or receiver changed; refresh before switching permissions."] = "原生会话或接收端已变更，请刷新后再切换权限。",
        ["The permission selection changed; refresh before switching again."] = "权限配置已变更，请刷新后再切换。",
        ["The selected receiver, instance or session generation has changed."] = "所选接收端、实例或会话代次已变更。",
        ["The selected receiver instance has changed."] = "所选接收端实例已变更。",
        ["The selected receiver membership has changed."] = "所选接收端成员身份已变更。",
        ["The session is closed."] = "该会话已关闭。",
        ["There is no open session in this branch."] = "该分支目前没有打开的原生会话。",
        ["No current session is available in the requested branch."] = "目标分支上没有可用的当前会话。",

        // Model / Extension / Skill / Approval / Usage / Event Failure errors
        ["The receiver must provide a current catalog while connected."] = "接收端在连接期间必须提供最新的目录列表。",
        ["The model catalog or settings revision changed; refresh before selecting."] = "模型目录或设置版本已变更，请刷新后再选择。",
        ["The settings revision cannot be advanced."] = "设置版本号已达上限，无法继续递增。",
        ["The selected provider, model and effort are not in the current catalog."] = "所选模型提供方、模型或思考力度不在当前目录中。",
        ["The friend's receiver does not support conversation-only model settings."] = "该好友的接收端不支持按会话单独覆盖模型设置。",
        ["The model catalog or conversation setting changed; refresh before choosing."] = "模型目录或会话模型设置已变更，请刷新后再选择。",
        ["The conversation model setting changed; refresh before choosing."] = "会话模型设置已变更，请刷新后再选择。",
        ["The conversation's selected receiver has changed; refresh before choosing a model."] = "该会话所选的接收端已变更，请刷新后再选择模型。",
        ["The selected receiver changed during refresh."] = "刷新期间所选接收端已变更。",
        ["The service tier is unavailable for the selected model."] = "所选模型不支持该服务等级。",
        ["The receiver did not acknowledge the catalog refresh."] = "接收端未能在超时前响应模型目录刷新。",
        ["The receiver could not read its saved model catalog."] = "接收端无法读取本地保存的模型目录。",
        ["This friend has no selected receiver."] = "该好友尚未选择接收端。",
        ["The selected receiver is offline."] = "所选接收端当前离线。",
        ["The clone's source receiver connector is no longer available."] = "克隆好友的原接收端连接已失效。",
        ["The native conversation or selected receiver has changed."] = "原生会话或所选接收端已变更。",
        ["The extension catalog changed; refresh before selecting."] = "扩展目录已变更，请刷新后再选择。",
        ["The receiver cannot confirm exclusive extension loading."] = "接收端无法确认独占加载所选扩展。",
        ["The selection contains an unavailable extension."] = "所选项中包含当前不可用的扩展。",
        ["A shared MCP definition changed or was deleted; refresh before selecting."] = "某个共享 MCP 定义已更新或删除，请刷新后再选择。",
        ["Confirm the previous native execution has ended before changing extensions."] = "请先确认上一次原生执行已结束，再更改扩展。",
        ["The shared MCP definition changed; refresh before saving."] = "共享 MCP 定义已变更，请刷新后再保存。",
        ["The shared Skill definition changed; refresh before saving."] = "共享 Skill 定义已变更，请刷新后再保存。",
        ["The shared MCP version cannot be advanced."] = "共享 MCP 版本号已达上限。",
        ["The shared Skill version cannot be advanced."] = "共享 Skill 版本号已达上限。",
        ["Referenced MCP extension is disabled, deleted, or unavailable in this team."] = "引用的 MCP 扩展已禁用、删除或在当前团队不可用。",
        ["Hub MCP management is read-only; install and configure MCP servers locally on each Receiver."] = "Hub 的 MCP 管理为只读；请在各 Receiver 本机安装并配置 MCP 服务。",
        ["Hub Skill management is read-only; install and manage Skills locally on each Receiver."] = "Hub 的 Skill 管理为只读；请在各 Receiver 本机安装并管理 Skill。",
        ["Hub shared Skill distribution is retired; install Skills locally on each Receiver."] = "Hub 已停用共享 Skill 下发；请在各 Receiver 本机安装 Skill。",
        ["Remote Skill installation from Hub is retired; install Skills locally on each Receiver."] = "Hub 已停用远程推送 Skill 安装；请在各 Receiver 本机安装 Skill。",
        ["Local extension mentions require an explicit lowercase SHA-256 definition_version."] = "引用本机已安装扩展时必须携带明确的小写 SHA-256 definition_version。",
        ["Referenced extension is not installed or changed on active Receivers in this conversation; refresh before sending."] = "引用的扩展未在当前会话活跃 Receiver 上安装或版本已变化，请刷新后再发送。",
        ["Referenced Skill extension is disabled, deleted, or unavailable in this team."] = "引用的 Skill 扩展已禁用、删除或在当前团队不可用。",
        ["The request is no longer waiting for an answer."] = "该交互请求已不再等待答复。",
        ["Only an active operation approval can be revoked."] = "只有生效中的操作级审批才可撤销。",
        ["This operation approval is not active."] = "该操作级审批当前未生效。",
        ["The operation approval has reached its 256 step limit."] = "该操作级审批已达到 256 步上限。",
        ["Unknown approval scope."] = "未知的审批作用范围。",
        ["Unknown interaction kind."] = "未知的交互类型。",
        ["This request does not accept a note."] = "此请求不接受补充文字说明。",
        ["This step does not accept a note."] = "此步骤不接受补充文字说明。",
        ["Delivery can only be reported for an answered request."] = "只有已答复的请求才能上报回传状态。",
        ["to must be later than from."] = "结束时间 to 必须晚于开始时间 from。",
        ["A dashboard range may span at most 366 days."] = "用量看板查询跨度最多为 366 天。",
        ["At most 100 friends can be queried at once."] = "单次最多查询 100 位好友。",
        ["No available default name remains in this branch."] = "此会话分支中已无可用的默认分身名称。",
        ["A friend with this name is already visible in this branch."] = "该分支中已存在同名好友。",
        ["The SKILL.md path must be absolute on the receiver machine."] = "SKILL.md 路径必须是接收端机器上的绝对路径。",
        ["The path must point at a file named SKILL.md."] = "路径必须指向名为 SKILL.md 的文件。",
        ["An archived delegation cannot open another native conversation."] = "已归档的委托不能再开启新的原生会话。",
        ["An archived delegation cannot resume execution."] = "已归档的委托不能恢复执行。",
        ["The delegation directory is fixed and cannot be changed."] = "委托工作目录已固定，无法修改。",
        ["The delegation directory is not locked."] = "该委托目录当前未被锁定。",
        ["The delegation has ended or been archived."] = "该委托已结束或已归档。",
        ["The delegation is archived."] = "该委托已归档。",
        ["The task directory is unavailable."] = "任务目录当前不可用。",
        ["Restore the delegation's original directory before changing its native context."] = "请先恢复委托原目录，再更改其原生上下文。",
        ["Use the delegation's explicit restore action to recover its directory."] = "请使用委托的显式恢复操作来恢复其目录。",
        ["Decide or withdraw pending execution requests before opening an independent conversation."] = "开启独立会话前，请先处理或撤回待审批的执行请求。",
        ["Resolve the delegation's pending native questions and approvals before opening an independent conversation."] = "开启独立会话前，请先处理该委托中待答复的原生提问和审批。",
        ["Finish or stop all delegation runs before opening an independent conversation."] = "开启独立会话前，请先完成或停止该委托的所有运行中任务。",
        ["Release the delegation's execution resources first."] = "请先释放该委托占用的执行资源。",
        ["Wait for the previous execution to stop before restoring the delegation."] = "请等待先前的执行停止后再恢复该委托。",
        ["An archived friend cannot pair a receiver."] = "已归档的好友不能配对接收端。",
        ["An archived member cannot open a direct conversation."] = "已归档的好友不能发起私聊。",
        ["A temporary branch clone cannot open a direct conversation."] = "临时分支分身不能发起私聊。",
        ["This friend is not visible in the requested branch."] = "所选分支中找不到该好友。",
        ["This friend's thinking process is switched off."] = "该好友未开启思考过程展示。",
        ["This event cannot be redelivered:"] = "该事件无法重新投递：",
        ["The event retry requires the current receiver session identity."] = "重投事件需要提供当前接收端会话身份信息。",
        ["The requested native turn is no longer active."] = "所请求的原生轮次已不再活跃。",
        ["A stop request requires the exact active receiver turn identity."] = "停止轮次请求需要提供精确的活跃轮次身份。",
        ["A stop request is required."] = "缺少停止轮次请求体。",
        ["The message has not finished being created."] = "消息尚未创建完成。",
        ["The requested turn was already interrupted."] = "所请求的轮次已被中断。",
        ["Only a connected receiver may stop its active turn."] = "只有在线连接的接收端才能停止当前轮次。",

        // Decisions & Google Decisions Provider errors
        ["The Decision credential protection configuration is unavailable."] = "裁决凭据加密保护配置不可用。",
        ["Google Decisions API key is not configured."] = "尚未配置 Google Decisions API 密钥。",
        ["Google Decisions API key contains invalid control characters."] = "Google Decisions API 密钥包含无效的控制字符。",
        ["Google Decisions model must be a string."] = "Google Decisions 模型配置必须是字符串。",
        ["Google Decisions model cannot be blank."] = "Google Decisions 模型配置不能为空。",
        ["Google Decisions model configuration is invalid."] = "Google Decisions 模型配置无效。",
        ["Configured Google Decisions model is not supported."] = "所配置的 Google Decisions 模型暂不受支持。",
        ["Unsupported Google Decisions model."] = "不支持的 Google Decisions 模型。",
        ["Unsupported configuration field for Google Decisions provider."] = "Google Decisions 提供方不支持该配置字段。",
        ["API key must be submitted via secret fields, not plain values."] = "API 密钥必须通过密钥字段提交，不能放在普通配置字段中。",
        ["Decision input text is required."] = "缺少裁决输入文本。",
        ["At least one decision question is required."] = "至少需要一个裁决问题。",
        ["Decision question entry cannot be null."] = "裁决问题项不能为 null。",
        ["Decision question id is required."] = "缺少裁决问题 ID。",
        ["Duplicate decision question ids are not allowed."] = "不允许存在重复的裁决问题 ID。",
        ["Decision question instructions are required."] = "缺少裁决问题描述指令。",
        ["Question kind is not supported by Google Decisions API."] = "Google Decisions API 不支持该问题类型。",
        ["Binary decision questions cannot specify choice options or score levels."] = "二元判断题不能指定选项列表或评分等级。",
        ["Choice decision questions cannot specify binary criteria or score levels."] = "选择题不能指定判断条件或评分等级。",
        ["Choice option entry cannot be null."] = "选项项不能为 null。",
        ["Choice option id is required."] = "缺少选项 ID。",
        ["Duplicate choice option ids are not allowed."] = "不允许存在重复的选项 ID。",
        ["Choice option description cannot be null."] = "选项说明不能为 null。",
        ["Score decision questions cannot specify binary criteria or choice options."] = "评分题不能指定判断条件或选择题选项。",
        ["Score level description is required."] = "缺少评分等级说明。",
        ["Google Decisions API authentication or authorization failed."] = "Google Decisions API 身份验证或授权失败。",
        ["Google Decisions API blocked the request due to content safety policy."] = "Google Decisions API 因内容安全策略拦截了此请求。",
        ["Google Decisions API rate limit exceeded."] = "已超出 Google Decisions API 调用频率限制。",
        ["Google Decisions API endpoint or configured model was not found."] = "未找到 Google Decisions API 端点或所配置的模型。",
        ["Google Decisions API rejected the request because the payload was too large."] = "Google Decisions API 拒绝了请求，请求体过大。",
        ["Google Decisions API rejected the request as invalid."] = "Google Decisions API 认为请求无效并拒绝处理。",
        ["Google Decisions API is temporarily unavailable."] = "Google Decisions API 暂时不可用。",
        ["Google Decisions API rejected the request."] = "Google Decisions API 拒绝了该请求。",
        ["Google Decisions API returned an unexpected HTTP status."] = "Google Decisions API 返回了意外的 HTTP 状态码。",
        ["Google Decisions API returned an empty response."] = "Google Decisions API 返回了空响应。",
        ["Google Decisions API returned invalid JSON."] = "Google Decisions API 返回了无效的 JSON。",
        ["Google Decisions API response root must be a JSON object."] = "Google Decisions API 响应根节点必须是 JSON 对象。",
        ["Google Decisions API response is missing the answers object."] = "Google Decisions API 响应缺少 answers 对象。",
        ["Google Decisions API response contained an unexpected answer key."] = "Google Decisions API 响应包含未知的答案键。",
        ["Google Decisions API response did not include all requested answers."] = "Google Decisions API 响应未涵盖所有请求的问题。",
        ["Google Decisions API response is missing a requested answer object."] = "Google Decisions API 响应缺少所请求问题的答案对象。",
        ["Google Decisions API response answer type did not match the requested question type."] = "Google Decisions API 返回的答案类型与请求的问题类型不匹配。",
        ["Google Decisions API choice answer is missing a valid selected choice."] = "Google Decisions API 的选择题结果缺少有效的选中项。",
        ["Google Decisions API returned an unknown choice option."] = "Google Decisions API 返回了未知的选项。",
        ["Google Decisions API choice answer is missing option probabilities."] = "Google Decisions API 的选择题结果缺少选项概率分布。",
        ["Google Decisions API choice probabilities included an unknown option."] = "Google Decisions API 的选择题概率包含未知选项。",
        ["Google Decisions API choice probabilities contained duplicate options."] = "Google Decisions API 的选择题概率包含重复选项。",
        ["Google Decisions API choice probabilities did not cover all options."] = "Google Decisions API 的选择题概率未涵盖所有选项。",
        ["Google Decisions API choice probabilities did not form a valid distribution."] = "Google Decisions API 的选择题概率分布和无效。",
        ["Google Decisions API selected choice did not match the highest probability option."] = "Google Decisions API 选中的选项与最高概率选项不一致。",
        ["Choice option mapping was missing."] = "缺少选择题选项映射。",
        ["Google Decisions API returned a score outside the configured rubric range."] = "Google Decisions API 返回的分数超出了配置的评分范围。",
        ["Google Decisions API score answer is missing level probabilities."] = "Google Decisions API 的评分题结果缺少等级概率分布。",
        ["Google Decisions API score probabilities included an invalid level index."] = "Google Decisions API 的评分等级概率包含无效的等级索引。",
        ["Google Decisions API score probabilities contained duplicate level indices."] = "Google Decisions API 的评分等级概率包含重复索引。",
        ["Google Decisions API score probabilities did not cover all rubric levels."] = "Google Decisions API 的评分等级概率未涵盖所有评分等级。",
        ["Google Decisions API score probabilities did not form a valid distribution."] = "Google Decisions API 的评分等级概率分布和无效。",
        ["Google Decisions API score legend must be a JSON object."] = "Google Decisions API 评分图例必须是 JSON 对象。",
        ["Google Decisions API score legend contained an invalid entry."] = "Google Decisions API 评分图例包含无效条目。",
        ["Google Decisions API score legend contained an invalid or duplicate entry."] = "Google Decisions API 评分图例包含无效或重复条目。",
        ["Google Decisions API score legend did not cover all rubric levels."] = "Google Decisions API 评分图例未涵盖所有评分等级。",
        ["Google Decisions API usage block must be a JSON object."] = "Google Decisions API 用量字段必须是 JSON 对象。",
        ["Google Decisions API returned an invalid token count."] = "Google Decisions API 返回了无效的 Token 计数。",
        ["Decision call limit reached."] = "已达到裁决调用频率上限。",
        ["A provider draft is required."] = "需要提供裁决提供方草稿。",
        ["Too many Decision provider configurations."] = "裁决提供方配置数量已达上限。",
        ["A provider or draft is required."] = "请选择已有提供方或传入配置草稿。",
        ["Provider type is required."] = "需要指定裁决提供方类型。",
        ["The type of an existing provider cannot be changed."] = "已有裁决提供方的类型不可更改。",
        ["Provider proxy mode must be inherit or direct."] = "提供方代理模式必须为跟随（inherit）或直连（direct）。",
        ["Proxy mode must be direct or http."] = "代理模式必须为直连（direct）或 HTTP 代理（http）。",
        ["Enter an HTTP proxy host and explicit port, without credentials."] = "请输入 HTTP 代理主机与明确端口（不要包含账号密码）。",
        ["Decision timeout must be between 1000 and 60000 milliseconds."] = "裁决超时时间必须在 1000 到 60000 毫秒之间。",
        ["Decision configuration maps are required."] = "缺少裁决配置项映射。",
        ["Unknown non-secret configuration field."] = "未知的普通配置字段。",
        ["Unknown credential configuration field."] = "未知的密钥配置字段。",
        ["A finite numeric configuration value is required."] = "该配置项必须为有限数值。",
        ["A text configuration value is required."] = "该配置项必须为文本。",
        ["Choose a supported configuration value."] = "请选择受支持的配置值。",
        ["Use keep, replace with a new credential, or clear."] = "请使用保持（keep）、替换（replace）或清除（clear）。",
        ["A required Decision configuration field is missing."] = "缺少必填的裁决配置字段。",
        ["The Decision provider TLS connection could not be established."] = "无法建立到裁决提供方的 TLS 安全连接。",
        ["The Decision provider connection ended before a complete response was received."] = "在收到完整响应前，与裁决提供方的连接已断开。",
        ["The Decision provider is unreachable."] = "无法连接到裁决提供方。",
        ["The Decision provider request timed out."] = "请求裁决提供方超时。",
        ["The Decision provider response exceeded the configured size limit."] = "裁决提供方响应体积超过了允许上限。",
        ["The Decision provider returned an invalid HTTP response."] = "裁决提供方返回了无效的 HTTP 响应。",
        ["The Decision proxy configuration is invalid."] = "裁决代理配置无效。",
        ["The Decision proxy configuration is missing."] = "缺少裁决代理配置。",
        ["The configured Decision proxy is unavailable."] = "所配置的裁决代理不可用。",
        ["The configured Decision proxy rejected or failed the proxy tunnel."] = "所配置的裁决代理拒绝了请求或建立隧道失败。",
        ["Outbound proxy authentication failed."] = "出站代理身份验证失败。",
        ["Too many Decision presets."] = "裁决预设数量已达上限。",
        ["A Decision preset with that name already exists."] = "已存在同名裁决预设。",
        ["Import mode must be merge or replace."] = "导入模式必须为合并（merge）或替换（replace）。",
        ["The imported rule set exceeds the configured row limit."] = "导入的规则集行数超过上限。",
        ["Decision routing rules are available only in group conversations."] = "裁决路由规则仅适用于群聊。",
        ["Too many Decision rules."] = "裁决规则数量已达上限。",
        ["A rule row is required."] = "缺少规则行内容。",
        ["Task descriptions in one rule set must be unique."] = "同一规则集中的任务描述不能重复。",
        ["The rule id does not belong to this rule set; use an empty id for new rows."] = "该规则 ID 不属于当前规则集；新增行请留空 ID。",
        ["Duplicate rule id."] = "规则 ID 重复。",
        ["Select a friend available in this rule scope."] = "请选择在此规则作用域内可用的好友。",
        ["Decision context is too long."] = "裁决上下文过长。",
        ["Too many eligible Decision candidates for the active provider."] = "当前提供方支持的候选好友数量已超出上限。",
        ["The threshold must be between zero and one."] = "阈值必须在 0 和 1 之间。",
        ["The number of Decision questions is outside the supported range."] = "裁决问题数量超出允许范围。",
        ["A valid Decision question is required."] = "需要提供有效的裁决问题。",
        ["Question identifiers must be unique and nonempty."] = "问题标识不能为空且不能重复。",
        ["Binary questions do not accept options or levels."] = "二元判断题不接受选项列表或评分等级。",
        ["Choice questions require a supported number of options only."] = "选择题需要提供符合数量要求的选项列表。",
        ["Choice option identifiers must be unique."] = "选择题选项标识不能重复。",
        ["Score questions require an ordered list of levels only."] = "评分题需要提供有序的评分等级列表。",
        ["Combined Decision input and criteria are too long."] = "裁决输入与判断标准的总长度过长。",
        ["The Decision text is invalid or exceeds its allowed length."] = "裁决文本无效或超出允许长度。",
        ["questions must be a JSON array of typed Decision questions."] = "questions 必须是由类型化裁决问题组成的 JSON 数组。",

        // General validation / membership / avatar / attachments / idempotency / roles / MCP / Skills
        ["Use keep or clear." ] = "请使用保持（keep）或清除（clear）。",
        ["A normalized PNG avatar is required."] = "请提供标准化的 PNG 头像图片。",
        ["An avatar may be at most 256 by 256 pixels."] = "头像尺寸最大不能超过 256×256 像素。",
        ["A non-interlaced PNG avatar with supported pixel format is required."] = "请提供受支持像素格式的非隔行 PNG 头像。",
        ["The PNG avatar is truncated."] = "PNG 头像数据已截断。",
        ["The PNG avatar checksum is invalid."] = "PNG 头像校验和无效。",
        ["The PNG avatar contains multiple image headers."] = "PNG 头像包含多个图像头。",
        ["The PNG avatar image data is invalid."] = "PNG 头像图像数据无效。",
        ["The PNG avatar image data is out of order."] = "PNG 头像图像数据顺序错误。",
        ["The PNG avatar is incomplete."] = "PNG 头像数据不完整。",
        ["The PNG avatar is malformed."] = "PNG 头像格式损坏。",
        ["The PNG avatar palette is invalid."] = "PNG 头像调色板无效。",
        ["The avatar reference is invalid."] = "头像引用格式无效。",
        ["The avatar content does not match its reference."] = "头像文件内容与其校验引用不匹配。",
        ["The avatar store must not be a filesystem link."] = "头像存储目录不能是符号链接。",
        ["Only an ordinary group can have a custom avatar."] = "只有普通群聊才能设置自定义头像。",
        ["The file reference is invalid."] = "文件引用无效。",
        ["A team may have at most 128 shared MCP definitions."] = "单个团队最多只能配置 128 个共享 MCP 定义。",
        ["MCP transport must be http or stdio."] = "MCP 传输方式必须为 http 或 stdio。",
        ["MCP args must contain at most 64 strings."] = "MCP 启动参数 args 最多只能包含 64 个字符串。",
        ["MCP credentials must reference a receiver environment variable name."] = "MCP 凭据必须引用接收端机器上的环境变量名。",
        ["HTTP MCP definitions cannot contain a program, arguments or child environment."] = "HTTP 类型 MCP 定义不能包含可执行程序、参数或子进程环境变量。",
        ["HTTP MCP needs an absolute HTTP URL without credentials, query or fragment."] = "HTTP 类型 MCP 需要绝对 HTTP/HTTPS URL（不含凭据、查询参数或片段）。",
        ["Choose either a bearer token reference or an Authorization header reference."] = "请在 Bearer Token 环境变量或 Authorization 请求头环境变量中二选一。",
        ["Stdio MCP definitions cannot contain a URL or HTTP authentication fields."] = "Stdio 类型 MCP 定义不能包含 URL 或 HTTP 鉴权字段。",
        ["Use an absolute MCP program path or leave it unset for a receiver binding."] = "请使用绝对 MCP 程序路径，或留空交由接收端绑定。",
        ["Too many MCP environment references."] = "MCP 环境变量引用数量过多。",
        ["MCP environment fields accept valid names and receiver variable references only."] = "MCP 环境字段只接受有效变量名与接收端环境变量引用。",
        ["A shared MCP entry requires a canonical versioned MCP identity."] = "共享 MCP 条目需要标准的带版本标识。",
        ["A shared MCP entry must belong to this receiver's team and a known definition version."] = "共享 MCP 条目必须属于该接收端所在团队及已知定义版本。",
        ["A Skill bundle must contain SKILL.md at its root."] = "Skill 包根目录必须包含 SKILL.md 文件。",
        ["Skill file content is required."] = "Skill 文件内容不能为空。",
        ["Skill file content must be valid base64."] = "Skill 文件内容必须是有效的 Base64 编码。",
        ["A relative POSIX file path (1-512 chars) is required."] = "需要提供 1–512 字符的相对 POSIX 文件路径。",
        ["Skill file paths must be relative POSIX paths without drive prefixes or backslashes."] = "Skill 文件路径必须是相对 POSIX 路径，不能包含盘符或反斜杠。",
        ["Skill file paths cannot contain control characters."] = "Skill 文件路径不能包含控制字符。",
        ["Skill file path contains an invalid segment."] = "Skill 文件路径包含无效片段。",
        ["Skill file path contains characters that are invalid on Windows."] = "Skill 文件路径包含 Windows 平台不允许的字符。",
        ["Skill file path nesting depth exceeds limit."] = "Skill 文件路径层级深度超出限制。",
        ["Archived agents cannot be added to a project."] = "已归档的好友不能加入项目。",
        ["Archived agents cannot be invited to a project."] = "已归档的好友不能被邀请加入项目。",
        ["Archived agents cannot receive new project access."] = "已归档的好友不能获得新的项目访问权限。",
        ["Temporary branch clones cannot be added to a project."] = "临时分支分身不能加入其他项目。",
        ["Temporary branch clones cannot be invited to a project."] = "临时分支分身不能被邀请加入其他项目。",
        ["The target agent is not a member of this project."] = "目标好友不是该项目的成员。",
        ["The target agent is archived or missing."] = "目标好友已归档或不存在。",
        ["The target member is archived."] = "目标成员已归档。",
        ["The target member has no access to this project."] = "目标成员没有该项目的访问权限。",
        ["members must contain at least one selection."] = "请至少选择一名成员。",
        ["members must not contain the same agent twice."] = "不能重复选择同一个好友。",
        ["members must reference known team agents."] = "成员必须引用所属团队内已知的好友。",
        ["members must reference active agents of the project's team."] = "成员必须引用该项目所属团队内未归档的好友。",
        ["members must belong to the project's team."] = "成员必须属于该项目所在团队。",
        ["agent_ids must contain at least one agent."] = "至少需要指定一名好友。",
        ["agent_ids must reference known team agents."] = "必须引用团队内已知的好友。",
        ["agent_ids must belong to the project's team."] = "所选好友必须属于该项目所属团队。",
        ["The agent must join the project before connector access is granted."] = "需先将好友加入项目，再授予接入端访问权限。",
        ["A connector cannot be granted access to another team's project."] = "接入端不能跨团队访问其他团队的项目。",
        ["A revoked connector cannot receive a token."] = "已吊销的接入端无法签发新令牌。",
        ["An archived member cannot receive a new connector."] = "已归档的好友无法创建新的接入端。",
        ["The member is already in this project with a different participation connector."] = "该成员已在此项目中使用了其他接入端参与。",
        ["This direct conversation already uses a different participation connector."] = "该私聊已使用了其他参与接入端。",
        ["A leading @name addresses a group member without a delivery target. Add the intended Agent IDs to mentions or reply to their message using parent_message_id."] = "消息开头的 @称呼 指定了群成员但缺少投递目标：请将目标 Agent ID 填入 mentions，或使用 parent_message_id 回复对应消息。",
        ["A direct conversation only supports chat and participation; task, run and group operations are not available."] = "私聊仅支持对话与接入状态上报，不支持任务、执行或群组操作。",
        ["task_id is not available in a direct conversation."] = "私聊不支持 task_id。",
        ["Steering requires a message without branch references."] = "引导执行消息不能附带跨分支引用。",
        ["Steering requires a message without extension mentions."] = "引导执行消息不能附带扩展引用。",
        ["A referenced branch must be another existing branch of this conversation."] = "引用的分支必须是当前会话中存在的其他分支。",
        ["Each referenced branch must be a distinct branch id."] = "引用的分支 ID 不能重复。",
        ["display_name is already used by another role of this team."] = "该团队中已有其他角色使用了此显示名称。",
        ["role must be one of the team's roles, or empty for no role."] = "角色必须是团队已定义的角色之一，或留空表示无角色。",
        ["permissions is required."] = "需要提供 permissions 权限列表。",
        ["permissions must not contain duplicates."] = "permissions 权限列表不能包含重复项。",
        ["A current branch and nonnegative policy version are required."] = "需要提供有效的分支 ID 和非负权限策略版本号。",
        ["The idempotency key was already used with a different request."] = "该幂等键（Idempotency-Key）已被用于其他不同请求。",
        ["The idempotency key was already used for a different request."] = "该幂等键（Idempotency-Key）已被用于其他不同请求。",
        ["The object changed since the caller read it."] = "对象在读取后已被修改，请刷新后重试。",
        ["A new root task must come from a confirmed proposal; tasks.create only creates a child task under an existing task."] = "新的根委托任务必须由已确认的委托提案创建；tasks.create 只能在已有任务下创建子任务。",
        ["label_key must be a bounded identifier."] = "label_key 必须是长度受限的有效标识符。",
        ["label_subject must be 1–64 valid characters without control characters."] = "label_subject 必须为 1–64 个有效字符且不能包含控制字符。",
        ["system_label must be waiting, thought, reply, plan or tool_preparation."] = "system_label 必须为 waiting、thought、reply、plan 或 tool_preparation。",
        ["system_detail must be 1–128 valid characters without control characters."] = "system_detail 必须为 1–128 个有效字符且不能包含控制字符。",
        ["title_key must be a bounded identifier."] = "title_key 必须是长度受限的有效标识符。",
        ["latest_activity_key must be a bounded identifier."] = "latest_activity_key 必须是长度受限的有效标识符。",
        ["result_key must be a bounded identifier."] = "result_key 必须是长度受限的有效标识符。",
        ["description_key must be a bounded identifier."] = "description_key 必须是长度受限的有效标识符。",
        ["description_detail must be 1–256 valid characters without control characters."] = "description_detail 必须为 1–256 个有效字符且不能包含控制字符。",
        ["title_harness must be 1–128 valid characters without control characters."] = "title_harness 必须为 1–128 个有效字符且不能包含控制字符。",
        ["summary_key must be a bounded identifier."] = "summary_key 必须是长度受限的有效标识符。",
        ["approval_body.approval_mode must be a bounded identifier."] = "approval_body.approval_mode 必须是长度受限的有效标识符。",
        ["approval_body.harness_name must be 1–128 valid characters without control characters."] = "approval_body.harness_name 必须为 1–128 个有效字符且不能包含控制字符。",
        ["The stored command result is unreadable."] = "已保存的命令结果无法读取。",
        ["Invalid marker sequence."] = "消息标记序号无效。",
        ["Too many message roots."] = "消息根 ID 数量过多。",
        ["Too many live browser previews."] = "活跃的浏览器预览数量已达上限。",
        ["Too many workspace resource requests are pending."] = "待处理的工作区资源请求过多。",
        ["The resource is already claimed."] = "该资源已被其他请求认领。",
        ["The requested endpoint does not exist."] = "请求的接口端点不存在。",
        ["A private enrollment key of at least 32 characters is required."] = "需要至少 32 个字符的私有注册密钥。",
        ["A stable client ID and a name of 1–80 characters are required."] = "需要提供稳定的客户端 ID 以及 1–80 个字符的名称。",
        ["A stable client installation identity is required."] = "需要提供稳定的客户端安装标识。",
        ["This client installation does not hold the original enrollment proof."] = "当前客户端安装实例未持有原始注册凭据。",
        ["The enrollment credential does not authorize this client installation."] = "注册凭据未授权此客户端安装实例。",
        ["The enrollment header and client identity do not match."] = "请求头中的注册信息与客户端身份不一致。",
        ["The enrollment request exceeds 4 KiB."] = "注册请求体积超过 4 KiB 限制。",
        ["This credential cannot create another client tenant."] = "此凭据无权创建更多客户端租户。",
        ["The server has reached its configured tenant capacity."] = "服务端已达到配置的租户数量上限。",
        ["The credential does not authorize this tenant route."] = "当前凭据无权访问此租户路由。",
        ["The tenant gateway is stopping."] = "租户网关正在停止中。",
        ["The tenant service could not start."] = "无法启动租户服务。",
        ["The tenant worker identity did not match its route."] = "租户工作进程身份与路由不匹配。",
        ["Only the desktop user can start a side question."] = "仅桌面端用户可发起旁问。",
        ["Side questions are not available in task conversations."] = "委托会话不支持旁问。",
        ["Starting a side question must not specify branch_id."] = "发起旁问首条消息时不能指定 branch_id。",
        ["Starting a side question must not specify expected_branch_id."] = "发起旁问首条消息时不能指定 expected_branch_id。",
        ["The first message of a side question cannot reply to another message."] = "旁问首条消息不能回复其他消息。",
        ["task_id is not available when starting a side question."] = "发起旁问首条消息时不能指定 task_id。",
        ["Starting a side question cannot steer an active turn."] = "发起旁问首条消息时不能插入运行中回合。",
        ["side_question.source_message_id must not be empty."] = "side_question.source_message_id 不能为空。"
    };

    [GeneratedRegex(@"^(.+) does not exist in this project\.$")]
    private static partial Regex NotFoundRegex();

    [GeneratedRegex(@"^(.+) was not found\.$")]
    private static partial Regex NotFoundLegacyRegex();

    [GeneratedRegex(@"^The authenticated member lacks (.+)\.$")]
    private static partial Regex MemberLacksRegex();

    [GeneratedRegex(@"^The target member lacks (.+)\.$")]
    private static partial Regex TargetLacksRegex();

    [GeneratedRegex(@"^This event cannot be redelivered: (.+)$")]
    private static partial Regex EventRedeliverRegex();

    [GeneratedRegex(@"^Google Decisions API returned HTTP (\d+)\.$")]
    private static partial Regex DecisionHttpStatusRegex();

    [GeneratedRegex(@"^Google Decisions API supports at most (\d+) questions per request\.$")]
    private static partial Regex DecisionMaxQuestionsRegex();

    [GeneratedRegex(@"^Google Decisions API response is missing (.+)\.$")]
    private static partial Regex DecisionMissingRegex();

    [GeneratedRegex(@"^Google Decisions API returned an invalid (.+)\.$")]
    private static partial Regex DecisionInvalidRegex();

    [GeneratedRegex(@"^Choice decision questions must provide between (\d+) and (\d+) options\.$")]
    private static partial Regex ChoiceRangeRegex();

    [GeneratedRegex(@"^Score decision questions must provide between (\d+) and (\d+) levels\.$")]
    private static partial Regex ScoreRangeRegex();

    [GeneratedRegex(@"^The field must contain 1[–-](\d+) characters\.$")]
    private static partial Regex DecisionFieldLenRegex();

    [GeneratedRegex(@"^The execution request is already ([a-z_]+)\.$")]
    private static partial Regex ExecutionStateRegex();

    [GeneratedRegex(@"^The proposal is already ([a-z_]+)\.$")]
    private static partial Regex ProposalStateRegex();

    [GeneratedRegex(@"^Delivery cannot move from ([a-z_]+) to ([a-z_]+)\.$")]
    private static partial Regex DeliveryTransitionRegex();

    [GeneratedRegex(@"^(.+?) must be (\d+)-(\d+) characters without control characters\.$")]
    private static partial Regex FieldRangeNoCtrlRegex();

    [GeneratedRegex(@"^(.+?) must be at most (\d+) characters without control characters\.$")]
    private static partial Regex FieldMaxNoCtrlRegex();

    [GeneratedRegex(@"^(.+?) must be 1-(\d+) visible ASCII characters\.$")]
    private static partial Regex FieldAsciiRegex();

    [GeneratedRegex(@"^(.+?) must be (\d+)-(\d+) characters\.$")]
    private static partial Regex FieldRangeRegex();

    [GeneratedRegex(@"^(.+?) must be at most (\d+) characters\.$")]
    private static partial Regex FieldMaxRegex();

    [GeneratedRegex(@"^Choose (\d+)-(\d+) options\.$")]
    private static partial Regex ChooseOptionsRegex();

    [GeneratedRegex(@"^Required step '([^']+)' is missing\.$")]
    private static partial Regex RequiredStepRegex();

    [GeneratedRegex(@"^Required check ([^\s]+) is not satisfied by this artifact\.$")]
    private static partial Regex RequiredCheckArtifactRegex();

    [GeneratedRegex(@"^Required check ([^\s]+) is not satisfied\.$")]
    private static partial Regex RequiredCheckRegex();

    [GeneratedRegex(@"^Operation '([^']+)' is not available on this entry\.$")]
    private static partial Regex OperationUnavailableRegex();

    [GeneratedRegex(@"^Unknown permission: (.+)\.$")]
    private static partial Regex UnknownPermRegex();

    [GeneratedRegex(@"^permissions must be active keys: (.+)\.$")]
    private static partial Regex ActivePermsRegex();

    [GeneratedRegex(@"^multi_step requires 1-(\d+) steps\.$")]
    private static partial Regex MultiStepCountRegex();

    [GeneratedRegex(@"^options must have 2-(\d+) entries\.$")]
    private static partial Regex OptionsCountRegex();

    [GeneratedRegex(@"^expires_in_seconds must be (\d+)-(\d+)\.$")]
    private static partial Regex ExpiryRangeRegex();

    [GeneratedRegex(@"^ttl_seconds must be (\d+)-(\d+)\.$")]
    private static partial Regex TtlRangeRegex();

    [GeneratedRegex(@"^chunk_count must be 0-(\d+)\.$")]
    private static partial Regex ChunkCountRegex();

    [GeneratedRegex(@"^The project already has (\d+) active runs\.$")]
    private static partial Regex ActiveRunsLimitRegex();

    [GeneratedRegex(@"^A team may not exceed (\d+) members\.$")]
    private static partial Regex TeamMembersLimitRegex();

    [GeneratedRegex(@"^A project may not exceed (\d+) members\.$")]
    private static partial Regex ProjectMembersLimitRegex();

    [GeneratedRegex(@"^A conversation may hold at most (\d+) branches\.$")]
    private static partial Regex BranchesLimitRegex();

    [GeneratedRegex(@"^A root task may not exceed (\d+) descendants\.$")]
    private static partial Regex RootDescendantsLimitRegex();

    [GeneratedRegex(@"^A run may not exceed (\d+) spans\.$")]
    private static partial Regex SpansPerRunLimitRegex();

    [GeneratedRegex(@"^Span depth may not exceed (\d+)\.$")]
    private static partial Regex SpanDepthLimitRegex();

    [GeneratedRegex(@"^A Skill bundle must contain between 1 and (\d+) files\.$")]
    private static partial Regex SkillFilesCountRegex();

    [GeneratedRegex(@"^Total Skill bundle size exceeds (\d+) bytes\.$")]
    private static partial Regex SkillBundleBytesRegex();

    [GeneratedRegex(@"^A team may have at most (\d+) shared Skill definitions\.$")]
    private static partial Regex SharedSkillsLimitRegex();

    [GeneratedRegex(@"^A team may hold at most (\d+) active receiver credentials\.$")]
    private static partial Regex ActiveCredsLimitRegex();

    [GeneratedRegex(@"^attachments may hold at most (\d+) items\.$")]
    private static partial Regex AttachmentCountRegex();

    [GeneratedRegex(@"^Register at most (\d+) attachments\.$")]
    private static partial Regex RegisterAttachmentsMaxRegex();

    [GeneratedRegex(@"^attachment_ids must contain at most (\d+) unique IDs\.$")]
    private static partial Regex AttachmentIdsMaxRegex();

    [GeneratedRegex(@"^mentions must contain at most (\d+) member ids\.$")]
    private static partial Regex MentionsMaxRegex();

    [GeneratedRegex(@"^At most (\d+) extension mentions are allowed per message\.$")]
    private static partial Regex ExtensionMentionsMaxRegex();

    [GeneratedRegex(@"^acceptance must contain 1-(\d+) items\.$")]
    private static partial Regex AcceptanceMaxRegex();

    [GeneratedRegex(@"^open_items must contain at most (\d+) items\.$")]
    private static partial Regex OpenItemsMaxRegex();

    [GeneratedRegex(@"^context_branch_ids must hold 1-(\d+) branch ids\.$")]
    private static partial Regex ContextBranchesMaxRegex();

    [GeneratedRegex(@"^capabilities must contain at most (\d+) items\.$")]
    private static partial Regex CapabilitiesMaxRegex();

    [GeneratedRegex(@"^At most (\d+) message ids per call\.$")]
    private static partial Regex ThoughtSummaryIdsMaxRegex();

    [GeneratedRegex(@"^At most (\d+) foreground branches across desktop clients\.$")]
    private static partial Regex ForegroundBranchesAllRegex();

    [GeneratedRegex(@"^At most (\d+) foreground branches\.$")]
    private static partial Regex ForegroundBranchesRegex();

    [GeneratedRegex(@"^At most (\d+) files per snapshot\.$")]
    private static partial Regex SnapshotFilesMaxRegex();

    [GeneratedRegex(@"^At most (\d+) steps per snapshot\.$")]
    private static partial Regex SnapshotStepsMaxRegex();

    [GeneratedRegex(@"^At most (\d+) plan entries per snapshot\.$")]
    private static partial Regex SnapshotPlanMaxRegex();

    [GeneratedRegex(@"^At most (\d+) items per group\.$")]
    private static partial Regex ItemsPerGroupMaxRegex();

    [GeneratedRegex(@"^At most (\d+) paths per item\.$")]
    private static partial Regex PathsPerItemMaxRegex();

    [GeneratedRegex(@"^At most (\d+) background tasks per snapshot\.$")]
    private static partial Regex TasksMaxRegex();

    [GeneratedRegex(@"^At most (\d+) operations per task\.$")]
    private static partial Regex OperationsPerTaskMaxRegex();

    [GeneratedRegex(@"^At most (\d+) files per operation\.$")]
    private static partial Regex OperationFilesMaxRegex();

    [GeneratedRegex(@"^At most (\d+) route receipts per synchronization\.$")]
    private static partial Regex RouteReceiptsMaxRegex();

    [GeneratedRegex(@"^At most (\d+) scope entries\.$")]
    private static partial Regex ScopeEntriesMaxRegex();

    [GeneratedRegex(@"^Only contract_version ([^\s]+) is supported\.$")]
    private static partial Regex ContractVersionRegex();

    [GeneratedRegex(@"^idempotency_key must be '([^']+)' for this receiver command\.$")]
    private static partial Regex IdempotencyMustBeRegex();

    [GeneratedRegex(@"^idempotency_key must start with '([^']+)' for receivers\.thoughts\.$")]
    private static partial Regex IdempotencyPrefixRegex();

    [GeneratedRegex(@"^Duplicate or case-colliding Skill file path: (.+)\.$")]
    private static partial Regex SkillDuplicatePathRegex();

    [GeneratedRegex(@"^Skill directory casing conflict: (.+) vs (.+)\.$")]
    private static partial Regex SkillCasingConflictRegex();

    [GeneratedRegex(@"^Skill file path conflicts with a directory name: (.+)\.$")]
    private static partial Regex SkillDirConflictRegex();

    [GeneratedRegex(@"^Skill file path contains a Windows reserved name: (.+)\.$")]
    private static partial Regex SkillReservedNameRegex();

    [GeneratedRegex(@"^([a-z0-9_.\[\]]+) is required\.$")]
    private static partial Regex ReceiverTelemetryFieldRequiredRegex();

    [GeneratedRegex(@"^([a-z0-9_.\[\]]+) is not a known capability\.$")]
    private static partial Regex CapabilityUnknownRegex();

    [GeneratedRegex(@"^([a-z0-9_.\[\]]+) cannot be downgraded from reported to estimated\.$")]
    private static partial Regex CumulativeDowngradeRegex();

    [GeneratedRegex(@"^([a-z0-9_.\[\]]+) cannot revert to an unknown value after a known cumulative value\.$")]
    private static partial Regex CumulativeUnknownRegex();

    [GeneratedRegex(@"^([a-z0-9_.\[\]]+) reported cumulative value cannot decrease\.$")]
    private static partial Regex CumulativeDecreaseRegex();

    [GeneratedRegex(@"^([a-z0-9_.\[\]]+)\.state is not valid\.$")]
    private static partial Regex CapabilityStateRegex();

    [GeneratedRegex(@"^([a-z0-9_.\[\]]+)\.reason is not valid for this state\.$")]
    private static partial Regex CapabilityReasonRegex();

    [GeneratedRegex(@"^([a-z0-9_.\[\]]+)\.coverage must be self or unsupported\.$")]
    private static partial Regex CoverageSelfUnsupportedRegex();
}
