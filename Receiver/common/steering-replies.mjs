// Per source action, shared by its native continuations. A native receipt only
// proves delivery. Keep identifiers here, never a copy of the user input.
export class SteeringReplies {
  pending = [];
  running = new Set();
  completed = 0;
  checkAfter = Infinity;
  liveAttempted = false;

  beginTurn() {
    this.running.clear();
    this.completed = 0;
  }

  accepted(message, seq, now = performance.now()) {
    const user = message.author_kind === 'user' || (message.author_kind == null && message.author_agent_id === null);
    if (!user || message.author_agent_id || !message.body?.trim()) return;
    this.pending.push({ id: message.message_id, seq, threaded: Boolean(message.parent_message_id),
      created: Date.parse(message.created_at) });
    this.pending.sort((a, b) => a.seq - b.seq);
    this.completed = 0;
    this.checkAfter = now + 30_000;
    this.liveAttempted = false;
  }

  tool({ itemId, phase, kind, compaction }) {
    if (!itemId || compaction) return;
    if (phase === 'started') this.running.add(itemId);
    if (phase === 'completed' && this.running.delete(itemId) && kind !== 'hub') this.completed++;
  }

  due(now = performance.now()) {
    return !this.liveAttempted && this.pending.length > 0 && !this.running.size && (this.completed >= 2 || now >= this.checkAfter);
  }

  // Only compare Hub timestamps. A previous progress post, a withdrawal or a
  // task update on this same action is not evidence of a reply to a new input.
  async unanswered(outputs, readMessage) {
    let pending = this.pending;
    for (const output of outputs.items ?? []) {
      if (!pending.length) break;
      if (!output.counts_as_reply || !['message', 'interaction'].includes(output.entity_kind)) continue;
      const created = Date.parse(output.created_at);
      if (pending.every(entry => created < entry.created)) continue;
      if (output.entity_kind === 'interaction') {
        pending = pending.filter(entry => created < entry.created);
        continue;
      }
      const message = await readMessage(output.entity_id);
      if (!message) continue;
      const target = message.reply_to_message_id ?? message.parent_message_id;
      // Main-floor answers have no parent. One public update can answer a
      // burst of questions, but cannot clear a different thread.
      pending = pending.filter(entry => target ? target !== entry.id : entry.threaded || created < entry.created);
    }
    return pending;
  }

  reminder(pending, actionId, binding, final = false) {
    const targets = pending.map(entry => entry.threaded ? `parent_message_id=${entry.id}` : `主楼 ${entry.id}`);
    return [
      `核对插入的用户消息（从旧到新）${targets.join('、')}。缺上下文用 messages_get 按 ID 查看。`,
      '尚未回应的问题或变更先用 messages_send 公开答复，说明结果、进展或阻塞。以最新要求为准，已答复、撤回、纯同步或致谢保持静默。',
      `project_id=${binding.project.project_id} membership_id=${binding.membershipId}，沿用 act:${actionId} 的下一个未用序号。`,
      final ? '仅核对答复，不重启任务。' : '再按最新要求继续，不重复操作。',
    ].join('\n');
  }
}
