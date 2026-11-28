import { useState } from 'preact/hooks';
import { HarnessProgramField, HubAddressField, hubAddress } from '../components/ConnectionFields.tsx';
import { Button, Field, Notice } from '../components/ui.tsx';
import { draftFor, markDirty } from '../drafts.ts';
import { beginSave, canSave, editDraft, endSave, reloadDraft, type Draft } from '../lib/draft.ts';
import { busy, run } from '../store.ts';
import { t } from '../i18n.ts';
import type { Integration, Target } from '../types.ts';

interface ConnectionForm { hubUrl: string; executable: string }
interface SavedConnection extends ConnectionForm { version: string | null }
interface DestinationToken { hubUrl: string; value: string }

const connectionKind = {
  version: (saved: SavedConnection) => saved.version,
  toForm: ({ hubUrl, executable }: SavedConnection): ConnectionForm => ({ hubUrl, executable }),
};

const savedConnection = (target: Target): SavedConnection => ({
  hubUrl: target.hubUrl ?? '',
  executable: target.executable ?? '',
  version: target.connectionVersion ?? null,
});

function connectionRequest(draft: Draft<SavedConnection, ConnectionForm>, credential: DestinationToken | null) {
  if (!draft.dirty || !canSave(draft) || draft.baseline === null) return null;
  const hubUrl = hubAddress(draft.form.hubUrl);
  const executable = draft.form.executable.trim();
  if (!hubUrl || (!executable && draft.latest.executable)) return null;
  const request = { expectedVersion: draft.baseline, hubUrl, executable };
  if (hubUrl === hubAddress(draft.latest.hubUrl)) return request;
  const token = credential?.hubUrl === hubUrl ? credential.value.trim() : '';
  return token ? { ...request, token } : null;
}

export function ConnectionSettings({ integration, target }: { integration: Integration; target: Target }) {
  const draftSignal = draftFor(target, 'connection', connectionKind, savedConnection);
  const draft = draftSignal.value;
  const [credential, setCredential] = useState<DestinationToken | null>(null);
  const destination = hubAddress(draft.form.hubUrl);
  const changedHub = destination !== null && destination !== hubAddress(draft.latest.hubUrl);
  const disabled = draft.saving || draft.conflict;
  const canSubmit = !busy.value && connectionRequest(draft, credential) !== null;

  const update = (form: ConnectionForm) => {
    const current = draftSignal.value;
    const next = editDraft(current, form);
    const newUrl = hubAddress(form.hubUrl) ?? form.hubUrl.trim();
    const oldUrl = hubAddress(current.latest.hubUrl) ?? current.latest.hubUrl.trim();
    next.dirty = newUrl !== oldUrl || form.executable.trim() !== current.latest.executable;
    draftSignal.value = next;
    markDirty();
  };

  const reload = () => {
    setCredential(null);
    draftSignal.value = reloadDraft(connectionKind, draftSignal.value);
    markDirty();
  };

  const save = async () => {
    const current = draftSignal.value;
    const request = connectionRequest(current, credential);
    if (!request || busy.value) return;
    draftSignal.value = beginSave(current);
    const result = await run(t(`保存 ${target.target} 的连接设置`, `Save connection settings for ${target.target}`), '/api/connection', {
      target: target.target,
      ...request,
    });
    draftSignal.value = endSave(connectionKind, draftSignal.value, Boolean(result?.ok));
    if (result?.ok) setCredential(null);
    markDirty();
  };

  return (
    <form class="form-stack" noValidate onSubmit={event => { event.preventDefault(); void save(); }}>
      {draft.conflict && <Notice tone="warn" title={t('连接配置已更新', 'Connection settings updated elsewhere')}>
        {t('重新载入当前配置后再保存。', 'Reload the saved settings before saving.')}<Button size="sm" onClick={reload}>{t('重新载入', 'Reload')}</Button>
      </Notice>}
      <HubAddressField value={draft.form.hubUrl} disabled={disabled} onChange={hubUrl => {
        if (hubAddress(hubUrl) !== destination) setCredential(null);
        update({ ...draftSignal.value.form, hubUrl });
      }} />
      <HarnessProgramField key={target.target} integration={integration} value={draft.form.executable}
        optional={!draft.latest.executable} disabled={disabled}
        onChange={executable => update({ ...draftSignal.value.form, executable })} />
      {changedHub && <Field label={t('目标 Hub 的接入 Token', 'Access token for target Hub')} hint={t('更换 Hub 时需要目标 Hub 为此接收端签发的 Token。', 'Changing Hub requires an access token issued by the target Hub for this receiver.')}>
        <input class="input" type="password" autocomplete="off" spellcheck={false} disabled={disabled}
          value={credential?.hubUrl === destination ? credential.value : ''}
          onInput={event => destination && setCredential({ hubUrl: destination, value: event.currentTarget.value })} />
      </Field>}
      <div class="row-actions">
        <Button type="submit" variant="primary" icon="check" disabled={!canSubmit} busy={draft.saving}>{t('保存连接设置', 'Save Connection Settings')}</Button>
        {draft.dirty && !disabled && <Button size="sm" variant="ghost" onClick={reload}>{t('取消更改', 'Discard')}</Button>}
      </div>
    </form>
  );
}
