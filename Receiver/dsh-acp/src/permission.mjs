// Native permission -> one Hub tool-approval card -> answer the *original* RPC.
//
// DSH asks while the prompt is still in flight, so the answer must go back over the
// same request id. The card is created as the connector itself, and only the local
// desktop user can answer it.
import { createHash } from 'node:crypto';
import { msg } from '../../common/locale.mjs';

const APPROVE = 'approve';
const REJECT = 'reject';

function fingerprintOf(projectId, instanceId, frame, toolFingerprint, receiverContext, review) {
  // Native params are hashed only. The separately verified review is the only
  // command projection sent to the card; raw frames never enter state or logs.
  return createHash('sha256').update(JSON.stringify({ projectId, instanceId,
    requestId: frame.id, params: frame.params, toolFingerprint, receiverContext,
    reviewFingerprint: review?.fingerprint ?? null })).digest('hex');
}

function sameReceiver(left, right) {
  return left && right && typeof left.receiver_instance_id === 'string' && left.receiver_instance_id.length > 0
    && Number.isSafeInteger(left.session_generation) && left.session_generation >= 0
    && (left.session_generation === 0 ? left.session_request_id === null : typeof left.session_request_id === 'string' && left.session_request_id.length > 0)
    && typeof left.native_session_ref === 'string' && left.native_session_ref.length > 0
    && ['receiver_instance_id', 'session_generation', 'session_request_id', 'native_session_ref', 'branch_id']
    .every(key => left[key] === right[key]);
}

function supportedReview(review) {
  return review?.tool === 'command' && typeof review.summary === 'string' && review.summary.trim().length > 0
    && (review.scope === null || typeof review.scope === 'string') && review.parameters_summary === null
    && typeof review.fingerprint === 'string' && /^[a-f0-9]{32,64}$/.test(review.fingerprint);
}

export class PermissionBridge {
  #hub;
  #log;
  #sleep;
  #timeoutMs;
  #pollMs;

  #instanceId;
  #onWaiting;

  constructor({ hub, log, sleep, timeoutMs = 600000, pollMs = 1000, instanceId, onWaiting }) {
    this.#hub = hub;
    this.#log = log;
    this.#sleep = sleep ?? (ms => new Promise(resolve => setTimeout(resolve, ms)));
    this.#timeoutMs = timeoutMs;
    this.#pollMs = pollMs;
    this.#instanceId = instanceId;
    this.#onWaiting = onWaiting ?? (() => {});
  }

  async #delivery(projectId, interactionId, state, receiverContext) {
    try {
      await this.#hub.command(projectId, 'interactions.delivery', {
        interaction_id: interactionId,
        state,
        ...(receiverContext ? { receiver_context: receiverContext } : {}),
      }, `rcv:${this.#instanceId}:delivery:${interactionId}:${state}`);
      return true;
    } catch (error) {
      this.#log('permission-delivery-failed', { interactionId, code: error.code ?? 'UNKNOWN' });
      return false;
    }
  }

  /**
   * @param frame the ACP request frame (`session/request_permission`)
   * @param respond callback that answers the original request
   * @param context { project, binding, toolTitle, operation, review, isCurrent }
   */
  async handle(frame, respond, context) {
    let answered = false;
    const answer = value => {
      if (answered) return false;
      answered = true;
      return respond(value) === true;
    };
    if (!context.operation) return this.#handle(frame, answer, context);
    const isCurrent = () => !context.operation.ended && !context.operation.blocked && (context.isCurrent?.() ?? true);
    const result = await context.operation.enqueue({ isCurrent,
      cancel: () => answer({ outcome: { outcome: 'cancelled' } }) }, () => this.#handle(frame, answer, { ...context, isCurrent }));
    return result || 'unknown';
  }

  async #handle(frame, respond, { project, binding, toolTitle, toolFingerprint = null,
    receiverContext = null, routeKey = project.project_id, isCurrent = () => true, operation = null, review = null, description = null,
    reauthorize = false }) {
    const params = frame.params ?? {};
    const options = params.options ?? [];
    const allow = options.find(option => option.kind === 'allow_once');
    const reject = options.find(option => option.kind === 'reject_once');
    const toolCallId = params.toolCall?.toolCallId ?? 'unknown';

    if (!allow || !reject) {
      if (operation) operation.blocked = true;
      this.#log('permission-unsupported', { reason: 'no one-time allow/reject option', options: options.map(option => option.kind) });
      respond({ outcome: { outcome: 'cancelled' } });
      return 'unsupported';
    }
    if (!binding?.membershipId || !isCurrent()) {
      if (operation) operation.blocked = true;
      this.#log('permission-unsupported', { reason: 'no membership binding for this session' });
      respond({ outcome: { outcome: 'cancelled' } });
      return 'unsupported';
    }

    if (operation && !sameReceiver(receiverContext, operation.receiverContext)) {
      operation.blocked = true;
      respond({ outcome: { outcome: 'cancelled' } });
      return 'unknown';
    }
    const safeReview = supportedReview(review) ? review : null;
    const fingerprint = fingerprintOf(project.project_id, this.#instanceId, frame, toolFingerprint, receiverContext, safeReview);
    const nativeRef = `acp:${toolCallId}`;
    const title = toolTitle ?? msg('原生工具调用', 'Native tool call');
    const action = safeReview ? { tool: 'command', summary: safeReview.summary, scope: safeReview.scope,
      parameters_summary: null, fingerprint } : {
      tool: title, summary: msg(`Harness 原生权限请求（${title}）`, `Harness native permission request (${title})`), scope: null, parameters_summary: null, fingerprint,
    };
    const approve = () => respond({ outcome: { outcome: 'selected', optionId: allow.optionId } });
    const cancel = () => respond({ outcome: { outcome: 'cancelled' } });
    if (operation?.interactionId) {
      if (!safeReview) {
        operation.blocked = true;
        cancel();
        return 'unknown';
      }
      return await operation.use({ action, isCurrent, approve, cancel }) ? 'applied' : 'unknown';
    }
    const operationOption = operation && safeReview ? operation.option(action.fingerprint) : null;
    let interaction;
    try {
      const result = await this.#hub.command(project.project_id, 'interactions.create', {
        kind: 'tool_approval',
        title: msg(`工具审批：${title}`, `Tool approval: ${title}`),
        body: [description || msg('DSH 未提供可展示的审批说明。', 'DSH did not provide a displayable approval description.'),
          operationOption ? msg('可批准本条请求处理期间的后续命令，也可只批准这一步。操作授权不跨消息或会话。', 'Approve subsequent commands while handling this request, or approve only this step. Operation grants do not cross messages or sessions.')
            : reauthorize ? msg('插入的新消息已结束此前的操作授权；新的操作范围尚未建立，本条请求只能单独批准，后续命令可在新的操作范围内重新选择。', 'The inserted message ended the previous operation grant; approve this request once, then subsequent commands can re-establish an operation scope.')
              : msg('Harness 请求执行一个原生工具调用，需要你批准一次。原生端未提供已验证的会话范围选项。', 'Harness requests permission to run a native tool call once. No verified session scope option was provided by native runtime.')].join('\n\n'),
        ...(receiverContext ? { receiver_context: receiverContext } : {}),
        ...(operationOption ? { operation_context: operation.context, approval_options: [operationOption] } : {}),
        action,
        native_ref: nativeRef,
        expires_in_seconds: 600,
        membership_id: binding.membershipId,
      }, receiverContext ? `rcv:${this.#instanceId}:dsh-perm-${fingerprint}` : `dsh-perm-${fingerprint}`);
      interaction = result.data ?? result;
    } catch (error) {
      if (operation) operation.blocked = true;
      // A missing runs.execute permission is a real limitation, not an approval.
      this.#log('permission-card-failed', { code: error.code ?? 'UNKNOWN', status: error.status ?? 0 });
      respond({ outcome: { outcome: 'cancelled' } });
      return 'unsupported';
    }

    this.#onWaiting(routeKey, interaction.interaction_id);
    let answered = false;
    try {
      const answer = await this.#waitForDecision(project.project_id, interaction.interaction_id, isCurrent);
      const decision = answer?.decision;
      answered = decision === APPROVE || decision === REJECT;
      const received = answered && (answer.closed === true || await this.#delivery(project.project_id, interaction.interaction_id, 'received', receiverContext));
      const selected = answer?.approval_option_id;
      const known = selected == null || decision === APPROVE && operationOption?.option_id === selected;
      const valid = received && known && isCurrent();
      if (valid && decision === APPROVE && selected != null && selected === operationOption?.option_id) {
        operation.interactionId = interaction.interaction_id;
        const written = await operation.use({ action, isCurrent, approve, cancel });
        await this.#delivery(project.project_id, interaction.interaction_id, written ? 'applied' : 'unknown', receiverContext);
        return written ? 'applied' : 'unknown';
      }
      const outcome = valid ? { outcome: 'selected', optionId: decision === APPROVE ? allow.optionId : reject.optionId }
        : { outcome: 'cancelled' };
      const written = respond({ outcome }) === true;
      if (operation && (!valid || decision !== APPROVE || !written)) operation.blocked = true;
      if (!answer?.closed) await this.#delivery(project.project_id, interaction.interaction_id, valid && written ? 'applied' : 'unknown', receiverContext);
      this.#log('permission-answered', { interactionId: interaction.interaction_id,
        decision: valid ? decision : 'cancelled', written });
      return valid && written ? 'applied' : 'unknown';
    } catch (error) {
      if (operation) operation.blocked = true;
      cancel();
      if (answered) await this.#delivery(project.project_id, interaction.interaction_id, 'unknown', receiverContext);
      this.#log('permission-answer-failed', { interactionId: interaction.interaction_id, code: error.code ?? 'UNKNOWN' });
      return 'unknown';
    } finally {
      this.#onWaiting(routeKey, null);
      if (!answered) {
        try {
          const view = await this.#hub.get(`/api/v1/projects/${project.project_id}/interactions/${interaction.interaction_id}`);
          if (view.state === 'pending') await this.#hub.command(project.project_id, 'interactions.withdraw', {
            interaction_id: interaction.interaction_id, expected_version: view.version,
            reason: 'Native request no longer pending.', ...(receiverContext ? { receiver_context: receiverContext } : {}),
          }, receiverContext ? `rcv:${this.#instanceId}:withdraw:${interaction.interaction_id}` : `dsh-withdraw-${interaction.interaction_id}`);
        } catch { /* An unavailable or replaced route cannot authorize anything. */ }
      }
    }
  }

  async #waitForDecision(projectId, interactionId, isCurrent) {
    const deadline = Date.now() + this.#timeoutMs;
    for (;;) {
      if (!isCurrent()) return null;
      const view = await this.#hub.get(`/api/v1/projects/${projectId}/interactions/${interactionId}`);
      const state = view?.state;
      const decision = view?.response?.decision;
      if (state === 'answered' && (decision === APPROVE || decision === REJECT)) return view.response;
      if (state === 'closed' && view.close_reason === 'expired' && view.close_detail === 'background_timeout') return { decision: REJECT, closed: true };
      if (state !== 'pending') return null;
      if (Date.now() >= deadline) return null;
      await this.#sleep(this.#pollMs);
    }
  }
}
