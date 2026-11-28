import { signal } from '@preact/signals';
import { t } from '../i18n.ts';
import { IconButton } from './ui.tsx';

type Theme = 'auto' | 'light' | 'dark';
const read = (): Theme => { try { return (localStorage.getItem('receiver-ui-theme') as Theme) || 'auto'; } catch { return 'auto'; } };
export const theme = signal<Theme>(read());

export function applyTheme(next: Theme = theme.value) {
  theme.value = next;
  if (next === 'auto') delete document.documentElement.dataset.theme;
  else document.documentElement.dataset.theme = next;
  try { localStorage.setItem('receiver-ui-theme', next); } catch { /* private window */ }
}

const ORDER: Theme[] = ['auto', 'light', 'dark'];
const ICON: Record<Theme, string> = { auto: 'auto', light: 'sun', dark: 'moon' };

const themeLabel = (value: Theme) => value === 'light'
  ? t('主题：明亮', 'Theme: Light')
  : value === 'dark' ? t('主题：夜间', 'Theme: Dark')
  : t('主题：跟随系统', 'Theme: System');

export function cycleTheme() {
  applyTheme(ORDER[(ORDER.indexOf(theme.value) + 1) % ORDER.length]);
}

export function ThemeToggle() {
  return <IconButton icon={ICON[theme.value]} label={themeLabel(theme.value)} onClick={cycleTheme} />;
}
