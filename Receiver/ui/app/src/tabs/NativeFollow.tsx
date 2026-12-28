// Choose the local Harness setup the receiver uses at launch.
import { useEffect, useRef, useState } from 'preact/hooks';
import { api } from '../api.ts';
import { isExternalManaged, restart } from '../actions.tsx';
import { Icon } from '../components/icons.tsx';
import { Button, Field, Modal, Notice, Section } from '../components/ui.tsx';
import { t } from '../i18n.ts';
import { busy, notify, run } from '../store.ts';
import type { Integration, NativeFollow as Follow, NativeSource, Target } from '../types.ts';

interface Info { ok: boolean; output?: string; saved?: { follow: Follow | null; invalid: boolean; version: string }; detected?: { sources: NativeSource[]; failed?: boolean; error?: string } }
interface AddSourceResult { ok: boolean; output?: string; source?: NativeSource }

function credentialBadge(cred: NativeSource['credentials']): { text: string; tone: string } {
  switch (cred) {
    case 'ok': return { text: t('Key 可用', 'Key available'), tone: 'tag-accent' };
    case 'missing': return { text: t('未保存 Key', 'No saved key'), tone: 'tag-info' };
    case 'insecure': return { text: t('Key 文件权限过宽', 'Key file permissions too broad'), tone: 'tag-warn' };
    default: return { text: t('Key 状态未知', 'Key status unknown'), tone: 'tag-info' };
  }
}
const same = (a: Follow | null, b: Follow | null) => (a?.home ?? null) === (b?.home ?? null) && (a?.profile ?? null) === (b?.profile ?? null);
const label = (follow: Follow) => `${follow.home}${follow.profile ? ` / ${follow.profile}` : ''}`;
const HARNESS_NAMES: Record<string, string> = { 'dsh-acp': 'DSH', 'codex-app-server': 'Codex', 'claude-code': 'Claude Code' };

export function supportsNativeConfigDirectory(integration: Integration) {
  return integration.native?.includes('follow') === true && (integration.name === 'codex-app-server' || integration.name === 'claude-code');
}

export function NativeFollow({ integration, target }: { integration: Integration; target: Target }) {
  const saved = target.nativeFollow?.follow ?? null;
  const [info, setInfo] = useState<Info | null>(null);
  const [choice, setChoice] = useState<Follow | null>(saved);
  const [pendingRestart, setPendingRestart] = useState(false);
  const [addOpen, setAddOpen] = useState(false);
  const [configPath, setConfigPath] = useState('');
  const [addError, setAddError] = useState('');
  const [adding, setAdding] = useState(false);

  const load = async () => {
    setInfo(null);
    const next = await api<Info>(`/api/native-follow?target=${encodeURIComponent(target.target)}`).catch(error => ({ ok: false, output: String(error.message ?? error) }));
    setInfo(next);
  };
  const lastSaved = useRef<Follow | null>(saved);
  useEffect(() => { load(); setChoice(saved); lastSaved.current = saved; }, [target.target]);
  // A save (ours or elsewhere) moves the baseline: follow it, unless the person had picked something else.
  useEffect(() => {
    setChoice(current => same(current, lastSaved.current) ? saved : current);
    lastSaved.current = saved;
  }, [saved?.home, saved?.profile]);

  const sources = info?.detected?.sources ?? [];
  const scanFailed = info && (!info.ok || info.detected?.failed || info.detected?.error);
  const unlisted = saved && !sources.some(source => same(source, saved));
  const dirty = !same(choice, saved);
  const useDirectory = supportsNativeConfigDirectory(integration);
  const harness = HARNESS_NAMES[integration.name] ?? integration.name;
  const followLabel = t(`${target.target} 跟随本机配置`, `Follow local config for ${target.target}`);
  const stopLabel = t(`${target.target} 停止跟随`, `Stop following local config for ${target.target}`);
  const addSource = async () => {
    if (adding || !configPath.trim()) return;
    setAdding(true);
    setAddError('');
    try {
      const result = await api<AddSourceResult>('/api/native-follow/add-source', { target: target.target, path: configPath.trim() });
      if (!result.ok || !result.source) {
        setAddError(result.output ?? t('配置路径检测失败。', 'Config path check failed.'));
        return;
      }
      const source = result.source;
      setInfo(current => {
        const previous = current?.detected?.sources ?? [];
        return { ...current, ok: current?.ok ?? true, detected: { ...current?.detected, sources: previous.some(item => same(item, source)) ? previous : [...previous, source] } };
      });
      setAddOpen(false);
    } catch (error) {
      setAddError(error instanceof Error ? error.message : t('配置路径检测失败。', 'Config path check failed.'));
    } finally { setAdding(false); }
  };
  const save = async () => {
    const version = target.nativeFollow?.version;
    if (!version) return notify(false, t('跟随本机配置', 'Follow Local Config'), t('请重新载入后再保存。', 'Reload before saving.'));
    const result = await run(choice ? followLabel : stopLabel, '/api/native-follow', { target: target.target, follow: choice, expectedVersion: version });
    if (result?.ok) setPendingRestart(true);
  };

  return (
    <Section title={t(`跟随本机 ${harness} 配置`, `Follow Local ${harness} Setup`)} icon="link"
      actions={<>
        {useDirectory && <Button size="sm" variant="ghost" icon="plus" disabled={info === null} onClick={() => { setConfigPath(''); setAddError(''); setAddOpen(true); }}>{t('手动添加配置', 'Add Config Path')}</Button>}
        <Button size="sm" variant="ghost" icon="restart" disabled={adding} onClick={load}>{t('重新查找', 'Rescan')}</Button>
      </>}>
      {target.nativeFollow?.invalid && <Notice tone="error">{useDirectory
        ? t('已选目录无效，请重新选择并保存。', 'Selected directory is invalid; pick another and save.')
        : t('配置文件里的 native_follow 无效，重新选择并保存即可修复。', 'native_follow in config.json is invalid; choose again and save to fix.')}</Notice>}

      {info === null && <p class="field-hint" role="status"><span class="spinner" />{t('正在查找配置…', 'Scanning for configurations…')}</p>}
      {scanFailed && <Notice tone="warn">{info.output || info.detected?.error || t('配置查找失败，请重试。', 'Could not scan for configurations. Try again.')}</Notice>}
      {info && !scanFailed && !sources.length && !saved && <p class="field-hint">{useDirectory
        ? t('未找到配置，可手动添加目录。', 'No configuration found. Add a directory manually.')
        : t(`未找到配置，请在 ${harness} 的 Models 中添加 provider 后重新查找。`, `No configuration found. Add a provider in ${harness} under Models, then rescan.`)}</p>}

      <div class="follow-list" role="radiogroup" aria-label={t('跟随来源', 'Follow source')}>
        {sources.map(source => {
          const active = same(choice, source);
          const badge = credentialBadge(source.credentials);
          return (
            <label key={label(source)} class={`follow-card ${active ? 'is-active' : ''}`}>
              <input type="radio" name={`follow-${target.target}`} checked={active} onChange={() => setChoice({ home: source.home, profile: source.profile })} />
              <span class="follow-title"><Icon name="folder" size={16} /><strong class="mono" title={label(source)}>{source.label}</strong>{same(saved, source) && <span class="tag tag-accent">{t('当前', 'Current')}</span>}</span>
              {useDirectory && source.label !== source.home && <span class="follow-note mono">{source.home}</span>}
              {!useDirectory && <span class="follow-meta">
                {source.providers.map(name => <span class="tag tag-info mono">{name}</span>)}
                <span class={`tag ${badge.tone}`}>{badge.text}</span>
              </span>}
              {source.note && <span class="follow-note">{source.note}</span>}
            </label>
          );
        })}
        {unlisted && (
          <label class={`follow-card ${same(choice, saved) ? 'is-active' : ''}`}>
            <input type="radio" name={`follow-${target.target}`} checked={same(choice, saved)} onChange={() => setChoice(saved)} />
            <span class="follow-title">
              <Icon name={info && !scanFailed ? 'alert' : 'folder'} size={16} />
              <strong class="mono">{label(saved)}</strong>
              {info && !scanFailed ? <span class="tag tag-warn">{t('当前 · 未找到', 'Current · Not found')}</span>
                : <span class="tag tag-info">{t('当前', 'Current')}</span>}
            </span>
          </label>
        )}
        <label class={`follow-card follow-off ${choice === null ? 'is-active' : ''}`}>
          <input type="radio" name={`follow-${target.target}`} checked={choice === null} onChange={() => setChoice(null)} />
          <span class="follow-title"><Icon name="x" size={16} /><strong>{useDirectory ? t('接收端专用配置', 'Receiver-only config') : t('不跟随', 'Do not follow')}</strong>
            {!saved && !target.nativeFollow?.invalid && <span class="tag tag-accent">{t('当前', 'Current')}</span>}
          </span>
        </label>
      </div>

      {choice && !useDirectory && sources.some(source => same(choice, source)) && <p class="field-hint follow-hint">{t(
        '仅复用 provider 和 Key。未保存 Key 时使用接收端的密钥。',
        'Only providers and keys are shared. Missing keys fall back to this receiver’s keys.',
      )}</p>}
      {(dirty || pendingRestart) && <div class="row-actions">
        {dirty && <Button variant="primary" icon="check" busy={busy.value === followLabel || busy.value === stopLabel} onClick={save}>
          {choice || !saved ? t('保存跟随设置', 'Save Follow Setting') : t('停止跟随', 'Stop Following')}
        </Button>}
        <span class="muted">{t('重启接收端后生效。', 'Restart the receiver to apply.')}</span>
        {pendingRestart && !dirty && !isExternalManaged(target) && <Button icon="restart" onClick={async () => { if ((await restart(target))?.ok) setPendingRestart(false); }}>{t('立即重启', 'Restart Now')}</Button>}
      </div>}
      {addOpen && <Modal title={t('手动添加配置路径', 'Add Config Path')} icon="folder" size="sm" onClose={() => { if (!adding) setAddOpen(false); }} footer={<>
        <Button disabled={adding} onClick={() => setAddOpen(false)}>{t('取消', 'Cancel')}</Button>
        <Button variant="primary" icon="check" busy={adding} disabled={!configPath.trim()} onClick={addSource}>{t('保存', 'Save')}</Button>
      </>}>
        <Field label={t('配置文件或目录的绝对路径', 'Absolute path to config file or directory')} hint={t('使用接收端所在主机的路径。', 'Use a path on the receiver host.')} error={addError || null}>
          <input class="input mono" type="text" spellcheck={false} data-autofocus value={configPath} disabled={adding} placeholder={harness === 'Codex' ? '…/.codex/config.toml' : '…/.claude/settings.json'} onInput={event => { setConfigPath(event.currentTarget.value); setAddError(''); }} onKeyDown={event => { if (event.key === 'Enter') { event.preventDefault(); void addSource(); } }} />
        </Field>
      </Modal>}
    </Section>
  );
}
