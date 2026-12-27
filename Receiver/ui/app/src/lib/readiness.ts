// Readiness is a small, UI-free classification so the dashboard, header and overview
// agree on what blocks a receiver. Actions name the direct repair entry; callers own
// dialogs/navigation and never infer success from a missing field.
import type { Integration, Target } from '../types.ts';

export type ReadinessSeverity = 'block' | 'attention' | 'ready';
export type ReadinessState = 'blocked' | 'attention' | 'ready';
export type ReadinessActionKind = 'credential' | 'discovery' | 'start' | 'access' | 'login' | 'secret' | 'proxy' | 'models';

export interface ReadinessAction {
  kind: ReadinessActionKind;
  label: string;
  /** Focus target inside Credentials & Proxy, e.g. login / proxy / secret:NAME. */
  focus?: string;
}

export interface ReadinessItem {
  id: string;
  severity: ReadinessSeverity;
  title: string;
  detail?: string;
  action?: ReadinessAction;
}

export interface Readiness {
  state: ReadinessState;
  total: number;
  blocking: number;
  attention: number;
  ready: number;
  items: ReadinessItem[];
  /** Non-ready items only; the compact view renders these by default. */
  open: ReadinessItem[];
}

export type Translate = (zh: string, en: string) => string;

export const secretLabel = (name: string) => name === 'DEEPSEEK_API_KEY' ? 'DeepSeek API Key' : name;

const modeText = (mode: Target['mode'], tr: Translate) => mode === 'token'
  ? tr('手动模式：用接入 Token 连接 Hub', 'Manual mode: connecting to Hub via access token')
  : mode === 'discovery'
    ? tr('发现好友：用接收端凭证向 Hub 报到', 'Friend Discovery: announcing to Hub with receiver credential')
    : tr('还没有凭证', 'No credential yet');

const followsDirectory = (integration: Integration) =>
  integration.native?.includes('follow') === true
  && (integration.name === 'codex-app-server' || integration.name === 'claude-code');

/** Keep the ordering stable: the first blocking item is the primary repair action. */
export function readinessOf(integration: Integration, target: Target, credentialSaved: boolean, tr: Translate): Readiness {
  const items: ReadinessItem[] = [];
  const follow = target.nativeFollow?.follow ?? null;
  const directoryFollow = followsDirectory(integration) && Boolean(follow);

  items.push({
    id: 'connection',
    severity: target.mode === 'none' ? 'block' : 'ready',
    title: modeText(target.mode, tr),
    detail: target.mode === 'none'
      ? tr('保存接收端凭证（发现好友），或填一位已有好友的接入 Token。', 'Save a receiver credential (Friend Discovery), or enter an access token for an existing friend.')
      : undefined,
    action: target.mode === 'none'
      ? { kind: 'credential', label: tr('保存接收端凭证', 'Save Receiver Credential') }
      : target.mode === 'token' && credentialSaved
        ? { kind: 'discovery', label: tr('改用发现好友', 'Switch to Discovery') }
        : undefined,
  });

  if (target.needsMigration) {
    items.push({
      id: 'migration',
      severity: 'block',
      title: tr('旧版安装需要迁移', 'Legacy installation needs migration'),
      detail: tr('模型 Key 仍保存在 Hub 本地；先在概览顶部填写并迁移，之后才会使用本机保存的 Key。',
        'Model keys still live on Hub; migrate them from the top of Overview before this receiver can use local keys.'),
    });
  }
  if (target.settings?.invalid) {
    items.push({
      id: 'settings',
      severity: 'block',
      title: tr('模型配置无法读取', 'Model configuration cannot be read'),
      detail: tr('已保存的设置无法解析；检查模型页的配置文件后再继续。', 'The saved settings cannot be parsed; check the configuration on the Models tab before continuing.'),
      action: { kind: 'models', label: tr('检查模型设置', 'Check Models') },
    });
  }
  if (target.legacyService?.exists) {
    items.push({
      id: 'legacy-service',
      severity: 'attention',
      title: tr('旧版系统服务仍存在', 'Legacy system service still exists'),
      detail: `${target.legacyService.manager ?? target.legacyService.unitName ?? ''} ${target.legacyService.active ?? ''}`.trim()
        || tr('当前总控不会停用或抢占旧服务；切换前先用原服务工具停用。', 'The console will not stop or steal the old service; disable it with the old service tool first.'),
    });
  }

  if (follow) {
    items.push({
      id: 'follow',
      severity: 'ready',
      title: tr(`跟随本机配置 ${follow.home}${follow.profile ? ` / ${follow.profile}` : ''}`,
        `Following local setup ${follow.home}${follow.profile ? ` / ${follow.profile}` : ''}`),
      detail: directoryFollow
        ? tr('启动 Harness 时使用此配置目录。', 'Uses this configuration directory when launching Harness.')
        : tr('启动时读取那里的 provider 和已保存的 Key。', 'Loads providers and saved keys from there on startup.'),
      action: { kind: 'access', focus: 'follow', label: tr('调整', 'Configure') },
    });
  }

  for (const [name, saved] of Object.entries(target.secrets)) {
    const fromFollow = !saved && Boolean(follow) && integration.secrets.includes(name);
    const extension = (target.extensionSecrets ?? []).includes(name);
    items.push({
      id: `secret:${name}`,
      severity: saved ? 'ready' : fromFollow ? 'attention' : 'block',
      title: `${secretLabel(name)} ${saved ? tr('已保存', 'saved') : fromFollow ? tr('未在接收端保存', 'not saved locally') : tr('未保存', 'not saved')}`,
      detail: saved ? undefined
        : fromFollow ? tr('跟随的本机配置里保存了它就能用；没有的话服务会停在“需要 Key”。', 'Works if saved in the followed local setup; otherwise the service pauses until set.')
          : extension ? tr('扩展引用了这个变量名，但本机还没有值。', 'Referenced by an extension, but not yet set locally.')
            : tr('接收端需要它才能调用模型。', 'Required by the receiver to call models.'),
      action: saved
        ? { kind: 'secret', focus: `secret:${name}`, label: tr('更换', 'Replace') }
        : { kind: 'secret', focus: `secret:${name}`, label: tr('去填写', 'Enter Value') },
    });
  }

  if (target.login && !(directoryFollow && follow)) {
    const signedIn = target.login.state === 'signed_in';
    items.push({
      id: 'login',
      severity: signedIn ? 'ready' : target.login.state === 'unknown' ? 'attention' : 'block',
      title: signedIn
        ? tr(`Harness 已登录${target.login.summary ? `：${target.login.summary}` : ''}`, `Harness signed in${target.login.summary ? `: ${target.login.summary}` : ''}`)
        : target.login.state === 'unknown' ? tr('登录状态未知', 'Sign-in status unknown') : tr('Harness 还没登录', 'Harness not signed in'),
      detail: signedIn ? undefined
        : tr(`用 ${integration.name} 自己的官方账号登录；凭据只保存在这个实例的目录里。`, `Sign in with your official ${integration.name} account; credentials stay inside this instance directory.`),
      action: signedIn ? undefined : { kind: 'login', focus: 'login', label: tr('去登录', 'Sign In') },
    });
  }

  if (target.proxy || !target.proxyReady) {
    items.push({
      id: 'proxy',
      severity: target.proxyReady ? 'ready' : 'attention',
      title: target.proxy ? tr(`代理 ${target.proxy.url}`, `Proxy ${target.proxy.url}`) : tr('服务定义是旧版，不读代理设置', 'Legacy service definition ignores proxy settings'),
      detail: target.proxyReady ? undefined : tr('保存一次代理会顺带更新服务定义。', 'Saving any proxy updates the service definition.'),
      action: target.proxyReady
        ? { kind: 'proxy', focus: 'proxy', label: tr('调整', 'Configure') }
        : { kind: 'proxy', focus: 'proxy', label: tr('调整代理', 'Configure Proxy') },
    });
  }

  const running = target.active === 'active' || target.active === 'activating';
  const tone = target.status.tone;
  const statusDetail = target.status.detail ?? target.status.text;
  if (target.externalManaged) {
    items.push({
      id: 'service',
      severity: !running && tone !== 'error' ? 'attention' : tone === 'error' ? 'block' : tone === 'ok' ? 'ready' : 'attention',
      title: running
        ? tr('由外部进程管理器运行（只读）', 'Running externally (read-only)')
        : tr('由外部进程管理器托管，当前未运行', 'Externally managed, not running'),
      detail: target.managementHint ?? statusDetail,
    });
  } else if (target.active === 'activating' || tone === 'wait') {
    items.push({
      id: 'service',
      severity: 'attention',
      title: tr('服务正在连接或启动', 'Service is starting or connecting'),
      detail: statusDetail,
    });
  } else if (running && tone === 'ok') {
    items.push({ id: 'service', severity: 'ready', title: tr('服务正在运行', 'Service running') });
  } else if (running && tone === 'warn') {
    items.push({
      id: 'service',
      severity: 'attention',
      title: tr('服务运行中，但状态异常', 'Service running with warnings'),
      detail: statusDetail,
    });
  } else if (running && tone === 'error') {
    items.push({
      id: 'service',
      severity: 'block',
      title: tr('服务运行中，但报错', 'Service running with errors'),
      detail: statusDetail,
    });
  } else if (running) {
    items.push({
      id: 'service',
      severity: 'attention',
      title: tr('服务状态未知', 'Service status unknown'),
      detail: statusDetail,
    });
  } else if (tone === 'error') {
    items.push({
      id: 'service',
      severity: 'block',
      title: tr('服务没有运行', 'Service stopped'),
      detail: statusDetail,
      action: { kind: 'start', label: tr('启动', 'Start') },
    });
  } else {
    items.push({
      id: 'service',
      severity: 'attention',
      title: tr('服务没有运行', 'Service stopped'),
      detail: statusDetail,
      action: { kind: 'start', label: tr('启动', 'Start') },
    });
  }

  const blocking = items.filter(item => item.severity === 'block').length;
  const attention = items.filter(item => item.severity === 'attention').length;
  const ready = items.filter(item => item.severity === 'ready').length;
  return {
    state: blocking ? 'blocked' : attention ? 'attention' : 'ready',
    total: items.length,
    blocking,
    attention,
    ready,
    items,
    open: items.filter(item => item.severity !== 'ready'),
  };
}
