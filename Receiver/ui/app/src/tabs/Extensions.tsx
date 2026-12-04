import { useEffect, useMemo, useRef, useState } from 'preact/hooks';
import { draftFor, markDirty } from '../drafts.ts';
import { beginSave, canSave, editDraft, endSave, reloadDraft } from '../lib/draft.ts';
import {
  bindingsKind, bindingsToSave, extensionProblems, extensionsKind, formToDefinitions, jsonToExtensionsForm, newExtensionRow,
  type ExtensionRow, type ExtensionsForm,
} from '../lib/extensions.ts';
import { Icon } from '../components/icons.tsx';
import { Button, Field, JsonEditor, ListEditor, Notice, PairsEditor, SaveBar, Section, Segmented } from '../components/ui.tsx';
import { resolvedLang, t } from '../i18n.ts';
import { run, selectTab } from '../store.ts';
import type { Target } from '../types.ts';

function SharedBindings({ target }: { target: Target }) {
  const shared = target.sharedMcp;
  const draftSignal = draftFor(target, 'bindings', bindingsKind, item => item.sharedMcp ?? null);
  const draft = draftSignal.value;
  if (!shared) return null;
  const save = async () => {
    if (!canSave(draftSignal.value)) return;
    const latest = draftSignal.value.latest!;
    draftSignal.value = beginSave(draftSignal.value);
    const result = await run(t(`${target.target} 保存共享 MCP 本机绑定`, `Save shared MCP bindings for ${target.target}`), '/api/shared-bindings',
      { target: target.target, bindings: bindingsToSave(latest, draftSignal.value.form), expectedVersion: latest.version });
    draftSignal.value = endSave(bindingsKind, draftSignal.value, Boolean(result?.ok));
    markDirty();
  };
  const reload = () => { draftSignal.value = reloadDraft(bindingsKind, draftSignal.value); markDirty(); };
  const stdio = shared.entries.filter(entry => entry.mcp.transport === 'stdio');
  return (
    <Section title={t('来自 Hub 的共享 MCP', 'Shared MCP from Hub')} icon="link"
      description={t('在 Hub 设置里统一添加和编辑，这里只为本机程序类 MCP 绑定程序路径。凭据在“凭据与代理”里保存，不会回传 Hub。', 'Manage shared MCP definitions in Hub settings; bind local executable paths here for stdio MCPs. Credentials stay in Credentials & Proxy and are never sent back to Hub.')}
      actions={(draft.dirty || draft.conflict) ? (
        draft.conflict
          ? <Button size="sm" variant="primary" icon="restart" onClick={reload}>{t('重新载入绑定', 'Reload Bindings')}</Button>
          : <><Button size="sm" variant="ghost" onClick={reload}>{t('放弃', 'Discard')}</Button><Button size="sm" variant="primary" busy={draft.saving} onClick={save}>{t('保存绑定', 'Save Bindings')}</Button></>
      ) : null}>
      {draft.conflict && <Notice tone="warn">{t('共享目录或本机绑定已在别处更新，草稿保留；重新载入后再改。', 'Shared catalog or local bindings updated elsewhere; reload before editing.')}</Notice>}
      {shared.entries.length === 0 ? (
        <p class="muted">{t('暂无已同步的共享 MCP；在 Hub 设置中添加后会出现在这里。', 'No synced shared MCPs yet; entries added in Hub settings appear here.')}</p>
      ) : (
        <ul class="shared-list">
          {shared.entries.map(entry => (
            <li class="shared-item">
              <div class="shared-meta">
                <span class={`tag ${entry.mcp.transport === 'http' ? 'tag-info' : 'tag-accent'}`}>{entry.mcp.transport === 'http' ? 'HTTP' : t('本机程序', 'stdio')}</span>
                <strong>{entry.display_name}</strong>
                {entry.description && <span class="muted">{entry.description}</span>}
              </div>
              {entry.mcp.transport === 'http'
                ? <span class="mono muted shared-url">{entry.mcp.url}</span>
                : (
                  <input class="input mono" value={draft.form.bindings[entry.mcp_id] ?? ''} spellcheck={false} aria-label={t(`${entry.display_name} 本机程序`, `Local executable for ${entry.display_name}`)}
                    placeholder={entry.mcp.command ? t(`默认程序：${entry.mcp.command}`, `Default: ${entry.mcp.command}`) : t('接收端本机程序的绝对路径', 'Absolute path on the receiver')}
                    onInput={event => {
                      draftSignal.value = editDraft(draftSignal.value, { bindings: { ...draftSignal.value.form.bindings, [entry.mcp_id]: (event.currentTarget as HTMLInputElement).value } });
                      markDirty();
                    }} />
                )}
            </li>
          ))}
        </ul>
      )}
      {stdio.length === 0 && shared.entries.length > 0 && <p class="field-hint">{t('这些共享 MCP 都是 HTTP 服务，不需要本机绑定。', 'All shared MCPs use HTTP and need no local bindings.')}</p>}
    </Section>
  );
}

function RowEditor({ row, problems, onChange, onRemove }: { row: ExtensionRow; problems: string[]; onChange: (row: ExtensionRow) => void; onRemove: () => void }) {
  const set = (patch: Partial<ExtensionRow>) => onChange({ ...row, ...patch });
  const text = (key: keyof ExtensionRow) => (event: Event) => set({ [key]: (event.currentTarget as HTMLInputElement).value } as Partial<ExtensionRow>);
  return (
    <div class="ext-editor">
      <div class="ext-editor-head">
        <Segmented label={t('类型', 'Type')} value={row.kind} onChange={kind => set({ kind })}
          options={[{ value: 'skill', label: 'Skill', icon: 'sparkle' }, { value: 'mcp', label: t('本地 MCP（兼容）', 'Local MCP (Compat)'), icon: 'server' }]} />
        <Button size="sm" variant="danger" icon="trash" onClick={onRemove}>{t('移除', 'Remove')}</Button>
      </div>
      {problems.length > 0 && <Notice tone="warn">{problems.map(problem => <div>{problem}</div>)}</Notice>}
      <div class="form-grid">
        <Field label="ID" hint={t('唯一，例如 docs', 'Unique, e.g. docs')}>
          <input class="input mono" value={row.extension_id} maxLength={128} spellcheck={false} onInput={text('extension_id')} />
        </Field>
        <Field label={t('名称', 'Name')}>
          <input class="input" value={row.display_name} maxLength={200} onInput={text('display_name')} />
        </Field>
        <Field label={t('说明（可选）', 'Description (optional)')} wide>
          <input class="input" value={row.description} onInput={text('description')} />
        </Field>
      </div>
      {row.kind === 'skill' ? (
        <Field label={t('Skill 文件', 'Skill file')} hint={t('接收端本机 SKILL.md 的绝对路径（WSL 用 /mnt/…）', 'Absolute path to SKILL.md on the receiver (/mnt/… in WSL)')} wide>
          <input class="input mono" value={row.skillPath} spellcheck={false} placeholder="/home/you/skills/docs/SKILL.md" onInput={text('skillPath')} />
        </Field>
      ) : (
        <>
          <Segmented label={t('连接方式', 'Transport')} value={row.transport} onChange={transport => set({ transport })}
            options={[{ value: 'http', label: t('HTTP 服务', 'HTTP'), icon: 'globe' }, { value: 'stdio', label: t('本机程序', 'stdio'), icon: 'terminal' }]} />
          {row.transport === 'http' ? (
            <div class="form-stack">
              <Field label={t('服务地址', 'Endpoint URL')} wide><input class="input mono" value={row.url} spellcheck={false} placeholder="https://example.com/mcp" onInput={text('url')} /></Field>
              <Field label={t('Bearer 凭据变量名（可选）', 'Bearer credential env var (optional)')} hint={t('填环境变量名，值在“凭据与代理”里保存', 'Enter the env variable name; save its value under Credentials & Proxy')}>
                <input class="input mono" value={row.bearer_token_env} spellcheck={false} placeholder="DOCS_MCP_TOKEN" onInput={text('bearer_token_env')} />
              </Field>
              <div class="sub-field">
                <span class="field-label">{t('其他请求头', 'Additional headers')}</span>
                <PairsEditor pairs={row.headers} onChange={headers => set({ headers })} nameLabel={t('请求头名', 'Header')} valueLabel={t('环境变量名', 'Env Var')} namePlaceholder="X-Api-Key" valuePlaceholder="DOCS_API_KEY" />
              </div>
            </div>
          ) : (
            <div class="form-stack">
              <Field label={t('程序', 'Program')} hint={t('本机程序的绝对路径', 'Absolute path to the local program')} wide><input class="input mono" value={row.command} spellcheck={false} placeholder="/usr/local/bin/docs-mcp" onInput={text('command')} /></Field>
              <div class="sub-field">
                <span class="field-label">{t('参数', 'Arguments')}</span>
                <ListEditor values={row.args} onChange={args => set({ args })} label={t('程序参数', 'Program arguments')} placeholder={t('输入参数后按 Enter；可一次粘贴多行', 'Type an argument and press Enter; paste multiple lines at once')} />
              </div>
              <div class="sub-field">
                <span class="field-label">{t('环境变量', 'Environment variables')}</span>
                <PairsEditor pairs={row.env} onChange={env => set({ env })} nameLabel={t('程序看到的变量名', 'Variable passed to process')} valueLabel={t('来源变量名', 'Source env var')} namePlaceholder="API_KEY" valuePlaceholder="DOCS_API_KEY" />
              </div>
            </div>
          )}
        </>
      )}
    </div>
  );
}

function LocalCatalog({ target }: { target: Target }) {
  const lang = resolvedLang.value;
  const draftSignal = draftFor(target, 'extensions', extensionsKind, item => item.extensions);
  const draft = draftSignal.value;
  const form = draft.form;
  const [mode, setMode] = useState<'list' | 'json'>('list');
  // By position: a reload after saving gives rows new keys, the selection should stay put.
  const [activeIndex, setActiveIndex] = useState(0);
  const active = form.rows[Math.min(activeIndex, form.rows.length - 1)]?.key ?? null;
  const [jsonText, setJsonText] = useState('');
  const [jsonError, setJsonError] = useState<string | null>(null);
  const lastFromJson = useRef<ExtensionsForm | null>(null);
  const problems = useMemo(() => extensionProblems(form, lang), [form, lang]);
  const flat = useMemo(() => [...problems.entries()].flatMap(([key, list]) => {
    const row = form.rows.find(item => item.key === key);
    return list.map(message => ({ where: row?.display_name || row?.extension_id || t('未命名', 'Unnamed'), message }));
  }), [problems, form, lang]);

  useEffect(() => {
    if (mode !== 'json' || lastFromJson.current === form) return;
    setJsonText(JSON.stringify(formToDefinitions(form), null, 2));
    setJsonError(null);
  }, [form, mode]);

  const update = (next: ExtensionsForm) => { draftSignal.value = editDraft(draftSignal.value, next); markDirty(); };
  const save = async () => {
    if (!canSave(draftSignal.value) || flat.length) return;
    draftSignal.value = beginSave(draftSignal.value);
    const result = await run(t(`${target.target} 保存扩展目录`, `Save extensions for ${target.target}`), '/api/extensions',
      { target: target.target, definitions: formToDefinitions(draftSignal.value.form), expectedVersion: draftSignal.value.baseline });
    draftSignal.value = endSave(extensionsKind, draftSignal.value, Boolean(result?.ok));
    markDirty();
  };
  const reload = () => { draftSignal.value = reloadDraft(extensionsKind, draftSignal.value); markDirty(); };
  const add = (kind: 'skill' | 'mcp') => {
    const row = newExtensionRow(kind);
    update({ rows: [...form.rows, row] });
    setActiveIndex(form.rows.length);
    setMode('list');
  };
  const current = form.rows.find(row => row.key === active) ?? null;

  return (
    <Section title={t('本机 Skill 与 MCP', 'Local Skills & MCPs')} icon="puzzle"
      description={t('这里登记的目标机扩展会作为本机目录上报。新 Hub 可在聊天里直接 @ 使用；旧 Hub 仍按目标会话导入。凭据只填环境变量名。', 'Extensions registered here are reported as this machine’s catalog. A new Hub can @ them in chat; an old Hub still imports per session. Enter env variable names only for credentials.')}
      actions={<>
        <Segmented label={t('编辑方式', 'Editor view')} value={mode} onChange={next => {
          if (next === 'json') { setJsonText(JSON.stringify(formToDefinitions(form), null, 2)); setJsonError(null); lastFromJson.current = null; }
          setMode(next);
        }} options={[{ value: 'list', label: t('列表', 'List'), icon: 'table' }, { value: 'json', label: 'JSON', icon: 'braces' }]} />
      </>}>
      {target.extensions?.exclusive === false && <Notice tone="warn">{t('这个接收端暂不支持会话扩展隔离：目录可以保存，但 Hub 不会开放导入。', 'This receiver does not support per-session extension isolation yet: catalog saves work, but Hub disables importing.')}</Notice>}
      {target.extensions?.invalid ? (
        <Notice tone="error" title={t('已保存的扩展目录无法读取', 'Saved extension catalog cannot be read')}>{t('配置文件里的 extensions 不合规，修正后刷新。', 'The extensions field in config.json is invalid; fix it and refresh.')}</Notice>
      ) : mode === 'json' ? (
        <JsonEditor label={t('扩展目录 JSON', 'Extensions JSON')} value={jsonText} error={jsonError} onChange={text => {
          setJsonText(text);
          const parsed = jsonToExtensionsForm(text, lang);
          setJsonError(parsed.error ?? null);
          if (parsed.form) { lastFromJson.current = parsed.form; update(parsed.form); }
        }} />
      ) : (
        <div class="master-detail">
          <div class="md-list" role="listbox" aria-label={t('扩展', 'Extensions')}>
            {form.rows.map(row => (
              <button type="button" role="option" aria-selected={row.key === active} class={`md-item ${row.key === active ? 'is-active' : ''}`} onClick={() => setActiveIndex(form.rows.indexOf(row))}>
                <Icon name={row.kind === 'skill' ? 'sparkle' : 'server'} size={16} />
                <span class="md-text"><strong>{row.display_name || t('未命名', 'Unnamed')}</strong><span class="mono">{row.extension_id || t('没有 ID', 'No ID')}</span></span>
                {problems.has(row.key) && <span class="dot dot-bad" aria-label={t('有问题', 'Has validation issues')} />}
              </button>
            ))}
            <div class="md-add">
              <Button size="sm" variant="plain" icon="plus" onClick={() => add('skill')}>Skill</Button>
              <Button size="sm" variant="plain" icon="plus" onClick={() => add('mcp')}>{t('本地 MCP', 'Local MCP')}</Button>
            </div>
          </div>
          <div class="md-detail">
            {current
              ? <RowEditor key={current.key} row={current} problems={problems.get(current.key) ?? []}
                  onChange={row => update({ rows: form.rows.map(item => item.key === row.key ? row : item) })}
                  onRemove={() => update({ rows: form.rows.filter(item => item.key !== current.key) })} />
              : <div class="empty-block"><Icon name="puzzle" size={28} /><p>{t('还没有本机扩展。添加一个 Skill（SKILL.md）或兼容的本地 MCP。', 'No local extensions yet. Add a Skill (SKILL.md) or a compatible local MCP.')}</p></div>}
          </div>
        </div>
      )}
      {(target.extensionSecrets ?? []).length > 0 && (
        <p class="field-hint">{t('扩展引用的凭据变量：', 'Credential env vars referenced by extensions: ')}{target.extensionSecrets!.map(name => <code>{name}</code>)}
          <button type="button" class="linkish" onClick={() => selectTab('access')}>{t('去保存值', 'Set values')}</button></p>
      )}
      <SaveBar dirty={draft.dirty} conflict={draft.conflict} saving={draft.saving} problems={flat}
        onSave={save} onDiscard={reload} onReload={reload} note={t('保存后重启接收端刷新目录', 'Restart the receiver after saving to refresh the catalog')} saveLabel={t('保存目录', 'Save Catalog')} />
    </Section>
  );
}

export function Extensions({ target }: { target: Target }) {
  return (
    <div class="tab-body has-savebar">
      <SharedBindings target={target} />
      <LocalCatalog target={target} />
    </div>
  );
}

