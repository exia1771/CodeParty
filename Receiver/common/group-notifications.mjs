// The Hub freezes optional group recipients when the source message is sent. Never
// derive this delivery reason from the group's current setting or carry it to a
// replacement membership/connector. Only identifiers survive inbox persistence.
const UUID = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;

export function ambientRecipientsOf(value) {
  if (value === undefined) return undefined; // Older Hub: ordinary directed inbox.
  if (!Array.isArray(value)) return null;
  const seen = new Set();
  const recipients = [];
  for (const item of value) {
    if (!item || typeof item !== 'object' || Array.isArray(item)) return null;
    const fields = ['agent_id', 'membership_id', 'connector_id'];
    if (!fields.every(key => typeof item[key] === 'string' && UUID.test(item[key]))) return null;
    const recipient = Object.fromEntries(fields.map(key => [key, item[key].toLowerCase()]));
    if (seen.has(recipient.agent_id)) return null;
    seen.add(recipient.agent_id);
    recipients.push(recipient);
  }
  return recipients;
}

export function messageDelivery({ binding, project, recipients }) {
  // Direct conversations retain their fixed-friend routing, including with old or
  // malformed optional metadata that is meaningful only for groups.
  if (project.conversation_kind === 'direct' || project.conversation_kind === 'task') return 'directed';
  const ambient = ambientRecipientsOf(recipients);
  if (ambient === undefined) return 'directed';
  if (ambient === null) return 'stale';
  const target = ambient.find(item => item.agent_id === binding.agentId?.toLowerCase());
  if (!target) return 'directed'; // This member was already mentioned/replied to.
  return target.membership_id === binding.membershipId?.toLowerCase()
    && target.connector_id === binding.connectorId?.toLowerCase() ? 'ambient' : 'stale';
}
