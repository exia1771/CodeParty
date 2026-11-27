import { useEffect, useState } from 'preact/hooks';
import { api } from '../api.ts';
import { Field } from './ui.tsx';
import type { Integration } from '../types.ts';

export function hubAddress(value: string): string | null {
  const text = value.trim();
  if (!/^https?:\/\/[^/]/i.test(text) || /[\\?#\u0000-\u0020\u007f]/.test(text)) return null;
  try {
    const url = new URL(text);
    return url.hostname && !url.username && !url.password ? url.href.replace(/\/+$/, '') : null;
  } catch {
    return null;
  }
}

export function HubAddressField({ value, onChange, optional = false, disabled = false }: {
  value: string; onChange: (value: string) => void; optional?: boolean; disabled?: boolean;
}) {
  const invalid = value.trim() ? !hubAddress(value) : !optional;
  return (
    <Field label="Hub 地址" hint={optional ? '留空使用管理器的默认地址。' : undefined}
      error={invalid ? '请输入完整的 HTTP 或 HTTPS 地址。' : null}>
      <input class="input mono" type="url" value={value} placeholder="https://hub.example.com" spellcheck={false} disabled={disabled}
        onInput={event => onChange(event.currentTarget.value)} />
    </Field>
  );
}

export function HarnessProgramField({ integration, value, onChange, optional, disabled = false }: {
  integration: Integration; value: string; onChange: (value: string) => void; optional: boolean; disabled?: boolean;
}) {
  const [editingPath, setEditingPath] = useState(false);
  const [candidates, setCandidates] = useState<{ path: string; label: string }[]>([]);
  useEffect(() => {
    let active = true;
    setCandidates([]);
    if (integration.binVar) {
      const name = encodeURIComponent(integration.name);
      api<{ path: string; label: string }[]>(`/api/candidates?integration=${name}`).catch(() => []).then(items => {
        if (active && Array.isArray(items)) setCandidates(items);
      });
    }
    return () => { active = false; };
  }, [integration.name, integration.binVar]);

  const custom = editingPath || Boolean(value && !candidates.some(item => item.path === value));
  return (<>
    <Field label={`${integration.name} 程序位置`}>
      <select class="input" value={custom ? 'custom' : value} disabled={disabled} onChange={event => {
        const choice = event.currentTarget.value;
        setEditingPath(choice === 'custom');
        if (choice !== 'custom') onChange(choice);
      }}>
        {optional && <option value="">自动查找</option>}
        {candidates.map(item => <option key={item.path} value={item.path}>{item.label} — {item.path}</option>)}
        <option value="custom">手动填写路径</option>
      </select>
    </Field>
    {custom && <Field label="程序文件或所在目录的绝对路径" hint={optional ? '留空自动查找。' : undefined}>
      <input class="input mono" value={value} autoComplete="off" spellcheck={false} disabled={disabled}
        onInput={event => onChange(event.currentTarget.value)} />
    </Field>}
  </>);
}
