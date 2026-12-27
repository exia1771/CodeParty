// Choose the local Harness setup the receiver uses at launch.
import { useEffect, useRef, useState } from 'preact/hooks';
import { api } from '../api.ts';
import { isExternalManaged, restart } from '../actions.tsx';
import { Icon } from '../components/icons.tsx';
import { Button, Field, Modal, Notice, Section } from '../components/ui.tsx';
import { t } from '../i18n.ts';
import { busy, notify, run } from '../store.ts';
import type { Integration, NativeFollow as Follow, NativeSource, Target } from '../types.ts';

interface Info { ok: boolean; output?: string; saved?: { follow: Follow | null; invalid: boolean; version: string }; detected?: { sources: NativeSource[]; failed?: boolean } }
interface AddSourceResult { ok: boolean; output?: string; source?: NativeSource }

function credentialBadge(cred: NativeSource['credentials']): { text: string; tone: string } {
  switch (cred) {
    case 'ok': return { text: t('已保存的 Key 可用', 'Saved key available'), tone: 'tag-accent' };
    case 'missing': return { text: t('没有保存 Key', 'No saved key'), tone: 'tag-info' };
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
      description={useDirectory
        ? t(`接收端启动 ${harness} 时使用所选的本机配置目录。`, `Launch ${harness} using the selected local config directory.`)
        : t(
          <>在 {harness} 里配置一次 provider 和 Key，接收端直接用。接收端仍用自己的目录和会话；每次启动只读取所选配置里的 <strong>provider</strong> 与<strong>已保存的 Key</strong>，MCP、Skill 不会带过来。{harness} 单独使用不受影响。</>,
          <>Reuse your local {harness} <strong>providers</strong> and <strong>saved keys</strong> while keeping this receiver’s own workspace and sessions. MCPs and Skills are not inherited, and standalone {harness} usage is unaffected.</>,
        )}
      actions={<>
        {useDirectory && <Button size="sm" variant="ghost" icon="plus" disabled={info === null} onClick={() => { setConfigPath(''); setAddError(''); setAddOpen(true); }}>{t('手动添加配置', 'Add Config Path')}</Button>}
        <Button size="sm" variant="ghost" icon="restart" disabled={adding} onClick={load}>{t('重新查找', 'Rescan')}</Button>
      </>}>
      <div class="kv-line"><span>{useDirectory ? t('已选目录', 'Selected directory') : t('现在', 'Current')}</span>
        {useDirectory
          ? <strong class="native-config-path">{saved ? label(saved) : t('接收端专用配置', 'Receiver-dedicated config')}</strong>
          : <strong>{saved ? t(`跟随 ${label(saved)}`, `Following ${label(saved)}`) : t('不跟随（用接收端自己的设置）', 'Not following (use receiver’s own settings)')}</strong>}
      </div>
      {target.nativeFollow?.invalid && <Notice tone="error">{useDirectory
        ? t('已选目录无效，请重新选择并保存。', 'Selected directory is invalid; pick another and save.')
        : t('配置文件里的 native_follow 无效，重新选择并保存即可修复。', 'native_follow in config.json is invalid; choose again and save to fix.')}</Notice>}

      <div class="follow-list" role="radiogroup" aria-label={t('跟随来源', 'Follow source')}>
        {info === null && <p class="muted follow-loading"><span class="spinner" />{t(`正在查找本机 ${harness} 配置…`, `Scanning local ${harness} setups…`)}</p>}
        {info && !info.ok && <Notice tone="warn">{info.output ?? t('查找失败。', 'Scan failed.')}</Notice>}
        {info?.ok && sources.length === 0 && <p class="muted">{t(`没有找到本机的 ${harness} 配置`, `No local ${harness} setup found`)}{info.detected?.failed ? t('（查找失败）', ' (scan failed)') : ''}{t('。', '. ')}{useDirectory
          ? t(`请先在 ${harness} 中完成本机配置，再重新查找。`, `Set up ${harness} locally first, then rescan.`)
          : t(`先单独运行一次 ${harness} 并在它的 Models 页面添加 provider。`, `Run ${harness} standalone first and configure a provider under its Models page.`)}</p>}
        {sources.map(source => {
          const active = same(choice, source);
          const badge = credentialBadge(source.credentials);
          return (
            <label class={`follow-card ${active ? 'is-active' : ''}`}>
              <input type="radio" name={`follow-${target.target}`} checked={active} onChange={() => setChoice({ home: source.home, profile: source.profile })} />
              <span class="follow-title"><Icon name="folder" size={16} /><strong class="mono">{source.label}</strong>{same(saved, source) && <span class="tag tag-accent">{t('当前', 'Current')}</span>}</span>
              {useDirectory ? <span class="follow-note mono native-config-path">{source.home}</span> :
                <span class="follow-meta">
                  {source.providers.length ? source.providers.map(name => <span class="tag tag-info mono">{name}</span>) : <span class="muted">{t('没有自定义 provider', 'No custom providers')}</span>}
                  <span class={`tag ${badge.tone}`}>{badge.text}</span>
                </span>}
              {source.note && <span class="follow-note">{source.note}</span>}
            </label>
          );
        })}
        {saved && !sources.some(source => same(source, saved)) && info?.ok && (
          <label class={`follow-card ${same(choice, saved) ? 'is-active' : ''}`}>
            <input type="radio" name={`follow-${target.target}`} checked={same(choice, saved)} onChange={() => setChoice(saved)} />
            <span class="follow-title"><Icon name="alert" size={16} /><strong class="mono">{label(saved)}</strong><span class="tag tag-warn">{t('当前，但没找到', 'Current (not found)')}</span></span>
          </label>
        )}
        <label class={`follow-card follow-off ${choice === null ? 'is-active' : ''}`}>
          <input type="radio" name={`follow-${target.target}`} checked={choice === null} onChange={() => setChoice(null)} />
          <span class="follow-title"><Icon name="x" size={16} /><strong>{useDirectory ? t('使用接收端专用配置', 'Use receiver-dedicated config') : t('不跟随', 'Do not follow')}</strong></span>
          <span class="follow-note">{useDirectory ? t(`在此实例中单独登录 ${harness}。`, `Sign in to ${harness} separately inside this instance.`) : t('只用接收端自己保存的 Key 和 provider。', 'Use only this receiver’s saved keys and providers.')}</span>
        </label>
      </div>

      {choice && !useDirectory && <p class="field-hint">{t(`跟随时以这份配置里保存的 Key 为准（${harness} 自己就是先查已保存的 Key）；它没保存的，才用接收端自己的 ${integration.secrets.join('、') || 'Key'}。`, `Saved keys in the followed setup take precedence (as ${harness} does natively); missing keys fall back to ${integration.secrets.join(', ') || 'keys'} on this receiver.`)}</p>}
      <div class="row-actions">
        <Button variant="primary" icon="check" disabled={!dirty} busy={busy.value === followLabel || busy.value === stopLabel} onClick={save}>
          {choice || !saved ? t('保存跟随设置', 'Save Follow Setting') : t('停止跟随', 'Stop Following')}
        </Button>
        {(pendingRestart || dirty) && <span class="muted">{t('保存后重启接收端生效。', 'Restart the receiver after saving to apply.')}</span>}
        {pendingRestart && !dirty && !isExternalManaged(target) && <Button icon="restart" onClick={async () => { if ((await restart(target))?.ok) setPendingRestart(false); }}>{t('立即重启', 'Restart Now')}</Button>}
      </div>
      {addOpen && <Modal title={t('手动添加配置路径', 'Add Config Path')} icon="folder" size="sm" onClose={() => { if (!adding) setAddOpen(false); }} footer={<>
        <Button disabled={adding} onClick={() => setAddOpen(false)}>{t('取消', 'Cancel')}</Button>
        <Button variant="primary" icon="check" busy={adding} disabled={!configPath.trim()} onClick={addSource}>{t('保存', 'Save')}</Button>
      </>}>
        <Field label={t('配置文件绝对路径', 'Absolute config file path')} hint={t('输入接收端所在主机的配置文件或配置目录路径，保存时会检测。', 'Enter a config file or directory path on the receiver host. It will be checked when saved.')} error={addError || null}>
          <input class="input mono" type="text" spellcheck={false} data-autofocus value={configPath} disabled={adding} placeholder={harness === 'Codex' ? '…/.codex/config.toml' : '…/.claude/settings.json'} onInput={event => { setConfigPath(event.currentTarget.value); setAddError(''); }} onKeyDown={event => { if (event.key === 'Enter') { event.preventDefault(); void addSource(); } }} />
        </Field>
      </Modal>}
    </Section>
  );
}
