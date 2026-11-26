// Choose the local Harness setup the receiver uses at launch.
import { useEffect, useRef, useState } from 'preact/hooks';
import { api } from '../api.ts';
import { restart } from '../actions.tsx';
import { Icon } from '../components/icons.tsx';
import { Button, Notice, Section } from '../components/ui.tsx';
import { busy, notify, run } from '../store.ts';
import type { Integration, NativeFollow as Follow, NativeSource, Target } from '../types.ts';

interface Info { ok: boolean; output?: string; saved?: { follow: Follow | null; invalid: boolean; version: string }; detected?: { sources: NativeSource[]; failed?: boolean } }

const CREDENTIALS: Record<NativeSource['credentials'], { text: string; tone: string }> = {
  ok: { text: '已保存的 Key 可用', tone: 'tag-accent' },
  missing: { text: '没有保存 Key', tone: 'tag-info' },
  insecure: { text: 'Key 文件权限过宽', tone: 'tag-warn' },
  unknown: { text: 'Key 状态未知', tone: 'tag-info' },
};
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
  const save = async () => {
    const version = target.nativeFollow?.version;
    if (!version) return notify(false, '跟随本机配置', '请重新载入后再保存。');
    const result = await run(`${target.target} ${choice ? '跟随本机配置' : '停止跟随'}`, '/api/native-follow', { target: target.target, follow: choice, expectedVersion: version });
    if (result?.ok) setPendingRestart(true);
  };

  return (
    <Section title={`跟随本机 ${harness} 配置`} icon="link"
      description={useDirectory ? `接收端启动 ${harness} 时使用所选的本机配置目录。` : <>在 {harness} 里配置一次 provider 和 Key，接收端直接用。接收端仍用自己的目录和会话；每次启动只读取所选配置里的 <strong>provider</strong> 与<strong>已保存的 Key</strong>，MCP、Skill 不会带过来。{harness} 单独使用不受影响。</>}
      actions={<Button size="sm" variant="ghost" icon="restart" onClick={load}>重新查找</Button>}>
      <div class="kv-line"><span>{useDirectory ? '已选目录' : '现在'}</span>
        {useDirectory
          ? <strong class="native-config-path">{saved ? label(saved) : '接收端专用配置'}</strong>
          : <strong>{saved ? `跟随 ${label(saved)}` : '不跟随（用接收端自己的设置）'}</strong>}
      </div>
      {target.nativeFollow?.invalid && <Notice tone="error">{useDirectory
        ? '已选目录无效，请重新选择并保存。'
        : '配置文件里的 native_follow 无效，重新选择并保存即可修复。'}</Notice>}

      <div class="follow-list" role="radiogroup" aria-label="跟随来源">
        {info === null && <p class="muted follow-loading"><span class="spinner" />正在查找本机 {harness} 配置…</p>}
        {info && !info.ok && <Notice tone="warn">{info.output ?? '查找失败。'}</Notice>}
        {info?.ok && sources.length === 0 && <p class="muted">没有找到本机的 {harness} 配置{info.detected?.failed ? '（查找失败）' : ''}。{useDirectory
          ? `请先在 ${harness} 中完成本机配置，再重新查找。`
          : `先单独运行一次 ${harness} 并在它的 Models 页面添加 provider。`}</p>}
        {sources.map(source => {
          const active = same(choice, source);
          return (
            <label class={`follow-card ${active ? 'is-active' : ''}`}>
              <input type="radio" name={`follow-${target.target}`} checked={active} onChange={() => setChoice({ home: source.home, profile: source.profile })} />
              <span class="follow-title"><Icon name="folder" size={16} /><strong class="mono">{source.label}</strong>{same(saved, source) && <span class="tag tag-accent">当前</span>}</span>
              {useDirectory ? <span class="follow-note mono native-config-path">{source.home}</span> :
                <span class="follow-meta">
                  {source.providers.length ? source.providers.map(name => <span class="tag tag-info mono">{name}</span>) : <span class="muted">没有自定义 provider</span>}
                  <span class={`tag ${CREDENTIALS[source.credentials].tone}`}>{CREDENTIALS[source.credentials].text}</span>
                </span>}
              {source.note && <span class="follow-note">{source.note}</span>}
            </label>
          );
        })}
        {saved && !sources.some(source => same(source, saved)) && info?.ok && (
          <label class={`follow-card ${same(choice, saved) ? 'is-active' : ''}`}>
            <input type="radio" name={`follow-${target.target}`} checked={same(choice, saved)} onChange={() => setChoice(saved)} />
            <span class="follow-title"><Icon name="alert" size={16} /><strong class="mono">{label(saved)}</strong><span class="tag tag-warn">当前，但没找到</span></span>
          </label>
        )}
        <label class={`follow-card follow-off ${choice === null ? 'is-active' : ''}`}>
          <input type="radio" name={`follow-${target.target}`} checked={choice === null} onChange={() => setChoice(null)} />
          <span class="follow-title"><Icon name="x" size={16} /><strong>{useDirectory ? '使用接收端专用配置' : '不跟随'}</strong></span>
          <span class="follow-note">{useDirectory ? `在此实例中单独登录 ${harness}。` : '只用接收端自己保存的 Key 和 provider。'}</span>
        </label>
      </div>

      {choice && !useDirectory && <p class="field-hint">跟随时以这份配置里保存的 Key 为准（{harness} 自己就是先查已保存的 Key）；它没保存的，才用接收端自己的 {integration.secrets.join('、') || 'Key'}。</p>}
      <div class="row-actions">
        <Button variant="primary" icon="check" disabled={!dirty} busy={busy.value?.endsWith('跟随本机配置') || busy.value?.endsWith('停止跟随')} onClick={save}>
          {choice || !saved ? '保存跟随设置' : '停止跟随'}
        </Button>
        {(pendingRestart || dirty) && <span class="muted">保存后重启接收端生效。</span>}
        {pendingRestart && !dirty && <Button icon="restart" onClick={async () => { await restart(target); setPendingRestart(false); }}>立即重启</Button>}
      </div>
    </Section>
  );
}
