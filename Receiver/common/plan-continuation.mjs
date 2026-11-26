export const PLAN_CONTINUATION_PROMPT =
  '继续当前任务清单里尚未完成的步骤。先核对已经完成的操作和实际状态，再从未完成的步骤继续。' +
  '不要重复已执行的操作或已发出的回复，不要重试被拒绝的请求或扩大原有授权。' +
  '如果需要用户输入或审批，请明确说明并等待；如果任务已经完成，请更新清单。';

export function hasInteractionOutput(outputs) {
  return (outputs.items ?? []).some(output => output.interaction_id || output.entity_kind === 'interaction');
}

/**
 * At most this many continuation prompts per source event while the plan keeps changing. A
 * continuation that leaves the plan (texts and statuses) unchanged ends the chain.
 */
export const PLAN_CONTINUATION_BUDGET = 3;

/** Whether one more continuation is allowed: budget left and the previous one moved the plan. */
export function planContinuationAllowed({ used, before = null, after = null }) {
  if (used >= PLAN_CONTINUATION_BUDGET) return false;
  return used === 0 || before !== after;
}
