// Stroke icons drawn on a 24px grid; currentColor so they follow the text.
const PATHS: Record<string, string> = {
  play: 'M7 5.5v13l11-6.5z',
  stop: 'M7 7h10v10H7z',
  restart: 'M4.5 12a7.5 7.5 0 1 0 2.2-5.3M4.5 4v4h4',
  plus: 'M12 5v14M5 12h14',
  search: 'M11 4.5a6.5 6.5 0 1 1 0 13 6.5 6.5 0 0 1 0-13zM16 16l4 4',
  key: 'M14.5 4a5.5 5.5 0 1 1-4.9 8.1L4 17.7V20h2.5v-2h2v-2h2l1.6-1.6A5.5 5.5 0 0 1 14.5 4zm1.5 4h.01',
  globe: 'M12 3.5a8.5 8.5 0 1 1 0 17 8.5 8.5 0 0 1 0-17zM3.5 12h17M12 3.5c2.3 2.4 3.4 5.2 3.4 8.5s-1.1 6.1-3.4 8.5c-2.3-2.4-3.4-5.2-3.4-8.5s1.1-6.1 3.4-8.5z',
  chip: 'M8 6h8a2 2 0 0 1 2 2v8a2 2 0 0 1-2 2H8a2 2 0 0 1-2-2V8a2 2 0 0 1 2-2zM10 10h4v4h-4zM9 2.5V6M15 2.5V6M9 18v3.5M15 18v3.5M2.5 9H6M2.5 15H6M18 9h3.5M18 15h3.5',
  puzzle: 'M9 4.5a2 2 0 0 1 4 0V6h3.5a1.5 1.5 0 0 1 1.5 1.5V11h-1.5a2 2 0 0 0 0 4H18v3.5a1.5 1.5 0 0 1-1.5 1.5H13v-1.5a2 2 0 0 0-4 0V20H5.5A1.5 1.5 0 0 1 4 18.5V15h1.5a2 2 0 0 0 0-4H4V7.5A1.5 1.5 0 0 1 5.5 6H9z',
  scroll: 'M6 4h10a2 2 0 0 1 2 2v12a2 2 0 0 1-2 2H6M6 4a2 2 0 0 0-2 2v1h4V6a2 2 0 0 0-2-2zM6 4v14a2 2 0 0 0 2 2M11 9h4M11 13h4',
  compass: 'M12 3.5a8.5 8.5 0 1 1 0 17 8.5 8.5 0 0 1 0-17zM15.5 8.5l-2 5-5 2 2-5z',
  check: 'M5 12.5l4.5 4.5L19 7.5',
  x: 'M6 6l12 12M18 6L6 18',
  alert: 'M12 4l9 15.5H3zM12 10v4M12 17h.01',
  info: 'M12 3.5a8.5 8.5 0 1 1 0 17 8.5 8.5 0 0 1 0-17zM12 11v5M12 8h.01',
  copy: 'M9 9h10v11H9zM5 15V4h10',
  external: 'M14 4h6v6M20 4l-9 9M18 14v5a1 1 0 0 1-1 1H5a1 1 0 0 1-1-1V7a1 1 0 0 1 1-1h5',
  trash: 'M4.5 7h15M9.5 7V4.5h5V7M6.5 7l1 13h9l1-13M10 11v5M14 11v5',
  chevron: 'M9 6l6 6-6 6',
  down: 'M6 9l6 6 6-6',
  sun: 'M12 8a4 4 0 1 1 0 8 4 4 0 0 1 0-8zM12 2.5v2M12 19.5v2M2.5 12h2M19.5 12h2M5.3 5.3l1.4 1.4M17.3 17.3l1.4 1.4M5.3 18.7l1.4-1.4M17.3 6.7l1.4-1.4',
  moon: 'M19.5 14.5A8 8 0 0 1 9.5 4.5a8 8 0 1 0 10 10z',
  auto: 'M12 3.5a8.5 8.5 0 1 1 0 17zM12 3.5a8.5 8.5 0 1 0 0 17',
  command: 'M9 6a3 3 0 1 0-3 3h12a3 3 0 1 0-3-3v12a3 3 0 1 0 3-3H6a3 3 0 1 0 3 3z',
  shield: 'M12 3l7.5 3v5.5c0 4.5-3.2 8-7.5 9.5-4.3-1.5-7.5-5-7.5-9.5V6z',
  activity: 'M3.5 12h4l2.5-6 4 12 2.5-6h4',
  user: 'M12 4a4 4 0 1 1 0 8 4 4 0 0 1 0-8zM4.5 20c.8-3.6 3.8-6 7.5-6s6.7 2.4 7.5 6',
  link: 'M10 14a4 4 0 0 0 5.7 0l3-3a4 4 0 0 0-5.7-5.7l-1 1M14 10a4 4 0 0 0-5.7 0l-3 3a4 4 0 0 0 5.7 5.7l1-1',
  braces: 'M8 4H7a2 2 0 0 0-2 2v3.5L3.5 12 5 14.5V18a2 2 0 0 0 2 2h1M16 4h1a2 2 0 0 1 2 2v3.5l1.5 2.5-1.5 2.5V18a2 2 0 0 1-2 2h-1',
  table: 'M4 5h16v14H4zM4 10h16M4 14.5h16M10 5v14',
  dots: 'M6 12h.01M12 12h.01M18 12h.01',
  folder: 'M3.5 7a2 2 0 0 1 2-2H10l2 2.5h6.5a2 2 0 0 1 2 2V17a2 2 0 0 1-2 2h-13a2 2 0 0 1-2-2z',
  terminal: 'M4 5h16v14H4zM7.5 9.5l3 2.5-3 2.5M12.5 15h4',
  server: 'M4.5 4.5h15v6h-15zM4.5 13.5h15v6h-15zM8 7.5h.01M8 16.5h.01',
  sparkle: 'M12 3l1.8 5.2L19 10l-5.2 1.8L12 17l-1.8-5.2L5 10l5.2-1.8zM18.5 15.5l.8 2.2 2.2.8-2.2.8-.8 2.2-.8-2.2-2.2-.8 2.2-.8z',
  keyboard: 'M3.5 6.5h17v11h-17zM7 10h.01M10 10h.01M13 10h.01M16 10h.01M8 14h8',
  logout: 'M14 4h4a2 2 0 0 1 2 2v12a2 2 0 0 1-2 2h-4M10 16l-4-4 4-4M6 12h10',
  pause: 'M8 5.5v13M16 5.5v13',
  arrowDown: 'M12 5v14M6 13l6 6 6-6',
  duplicate: 'M8 8h11v11H8zM5 16V5h11',
  filter: 'M4 5h16l-6.5 7.5V19l-3-1.5v-5z',
  panel: 'M5 4h14q2 0 2 2v12q0 2-2 2H5q-2 0-2-2V6q0-2 2-2zM9 4v16',
  history: 'M3 4v5h5M3 9a9 9 0 1 1 .5 7M12 7v5l3 2',
  grid: 'M4 4h6v6H4zM14 4h6v6h-6zM4 14h6v6H4zM14 14h6v6h-6z',
  list: 'M4 6h.5M4 12h.5M4 18h.5M9 6h11M9 12h11M9 18h11',
  sort: 'M5 4v16m-3-3 3 3 3-3M11 6h10M11 11h7M11 16h4',
  box: 'M12 2.5 21 7.5v9l-9 5-9-5v-9zM3 7.5l9 5 9-5M12 12.5v9',
  more: 'M12 4a.7.7 0 1 0 .01 0M12 12a.7.7 0 1 0 .01 0M12 20a.7.7 0 1 0 .01 0',
  monitor: 'M4 4h16q1 0 1 1v11H3V5q0-1 1-1M12 16v4M8 20h8',
  expand: 'M4 10V4h6M14 4h6v6M20 14v6h-6M10 20H4v-6',
  shrink: 'M10 4v6H4M20 10h-6V4M14 20v-6h6M4 14h6v6',
  settings: 'M10 2h4l.8 2.5 2 .9 2.5-1.1 2 3.5-1.8 2v4.4l1.8 2-2 3.5-2.5-1.1-2 .9L14 22h-4l-.8-2.5-2-.9-2.5 1.1-2-3.5 1.8-2V9.8l-1.8-2 2-3.5 2.5 1.1 2-.9zM12 8.5a3.5 3.5 0 1 1 0 7 3.5 3.5 0 1 1 0-7',
  download: 'M12 4v10M8 10l4 4 4-4M5 19h14',
};

export type IconName = keyof typeof PATHS;

export function Icon({ name, size = 18, class: className }: { name: IconName | string; size?: number; class?: string }) {
  const filled = name === 'play' || name === 'stop';
  return (
    <svg class={`icon ${className ?? ''}`} width={size} height={size} viewBox="0 0 24 24" aria-hidden="true"
      fill={filled ? 'currentColor' : 'none'} stroke="currentColor" stroke-width={filled ? 1.2 : 1.7} stroke-linecap="round" stroke-linejoin="round">
      <path d={PATHS[name] ?? PATHS.dots} />
    </svg>
  );
}
