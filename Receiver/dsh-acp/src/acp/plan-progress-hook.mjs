import { PLAN_PROGRESS_SOURCE_KIND } from './plan-progress.mjs';

/** Keep a pre-step reminder attached to the execution that entered the hook. */
export function createPlanProgressHook({ agents, arms, tracker, getCreateMessage }) {
  return async ({ agent, signal, turn }, next) => {
    const session = agent?.session;
    const arm = session && arms.get(session);
    const text = session && tracker.peek(session, turn);
    const current = () => session && arm?.agent === agent && typeof text === 'string'
      && Number.isSafeInteger(turn) && turn >= 0 && !signal.aborted
      && agent.status === 'running' && agent.session === session
      && agents.get(session.id) === agent && arms.get(session) === arm
      && tracker.peek(session, turn) === text;

    // Delegating still matters when no reminder was armed on entry. A new arm
    // created while another pre-step listener waits cannot adopt this decision.
    const decision = await next();
    if (decision.kind !== 'enter' || !current()) return decision;
    const createMessage = await getCreateMessage();
    if (typeof createMessage !== 'function' || !current()) return decision;
    const reminder = createMessage({
      content: [{ type: 'text', text }],
      source: { kind: PLAN_PROGRESS_SOURCE_KIND, form: 'notice', summary: '接收端计划进度核对提醒' },
    });
    tracker.consume(session, turn);
    return { ...decision, messages: [...decision.messages, reminder] };
  };
}
