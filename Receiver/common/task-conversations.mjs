// A task uses its own Hub project and membership, never the parent group's native
// session. Old Hubs do not receive new query parameters or capability fields.
const UUID = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;

export function taskProjectsQuery(entries) {
  return entries?.delegation_retired !== true && entries?.task_conversations === true && entries?.receiver_workspaces === true
    ? { include_task_conversations: true } : undefined;
}

export function taskConversationAllowed(project, entries, workspace) {
  if (project?.conversation_kind !== 'task') return true;
  if (!taskProjectsQuery(entries) || !UUID.test(project.project_id) || !UUID.test(project.group_project_id)
    || !UUID.test(project.root_task_id) || project.project_id === project.group_project_id
    || project.task_archived_at != null || project.task_directory_unavailable === true) return false;
  // Listing discovery has no workspace yet. The authoritative context must bind
  // precisely the immutable directory; a missing path must never select defaults.
  if (typeof project.repository !== 'string' || !project.repository.trim()) return false;
  return workspace === undefined || workspace?.requested_path === project.repository;
}

export function taskHistoryPending(project, sessionId, saved) {
  return project?.conversation_kind === 'task' && typeof project.task_history === 'string'
    && project.task_history.trim().length > 0 && saved?.taskHistorySessionId !== sessionId;
}

export function taskContextLines(project, { includeTaskHistory = false, associatedTaskId = null } = {}) {
  if (project?.conversation_kind !== 'task') return [];
  const taskId = associatedTaskId ?? project.root_task_id;
  return [
    '',
    `当前是独立委托会话：root_task_id=${project.root_task_id}，project_id=${project.project_id}。`,
    `本轮关联任务：task_id=${taskId}。${taskId === project.root_task_id ? '未关联子任务时使用根委托。' : '这是本委托内的子任务，领取、执行、回报及消息使用这个子任务 ID，不要误领根委托。'}`,
    `委托说明：${project.task_description ?? ''}`,
    `固定工作目录：${project.repository}`,
    '委托业务读写使用当前委托的 project_id，消息 payload 带上本轮关联的 task_id；不要读取或补入所属群的聊天历史。',
    `需要选择协作者时，允许仅调用 team_list_members(project_id=${project.group_project_id}) 查看来源群成员名单并选择真实 Agent ID；这不允许读取来源群消息、任务上下文或思考。`,
    '可以直接发消息与好友讨论、请好友看看成果或分工协作；消息和业务操作仍写入当前委托的 project_id，Hub 会按真实定向目标加入协作者，不要求先指定评审角色或填写交接表单。',
    '这不是新的根委托请求：在当前委托内继续讨论和调整；需要跟踪独立分工时可以创建当前委托的子任务，不要再创建根委托提案。',
    '其它委托和群聊有各自的独立上下文；不能把它们当作本委托已经知道的历史。',
    ...(includeTaskHistory && typeof project.task_history === 'string' && project.task_history.trim()
      ? ['用户明确选择带入的本委托公开历史（仅本原生会话首次输入）：', project.task_history.slice(0, 32000)] : []),
  ];
}

export function isolatedProposalDecision(proposal, project, entries) {
  return entries?.task_conversations === true && project?.conversation_kind !== 'task'
    && proposal?.state === 'confirmed' && UUID.test(proposal.conversation_project_id)
    && proposal.conversation_project_id !== project?.project_id;
}
