import { resolvedLang, t } from './i18n.ts';
import type { Result } from './types.ts';

const TOKEN = typeof document === 'undefined' ? '' : document.querySelector<HTMLMetaElement>('meta[name="ui-token"]')?.content ?? '';

export class Offline extends Error {}
const client = typeof window === 'undefined' ? '' : crypto.randomUUID();
export class RequestTimeout extends Offline {}

/** GET when body is undefined, POST JSON otherwise. Non-2xx answers become { ok: false, output }. */
export async function api<T = unknown>(path: string, body?: unknown, timeoutMs = body === undefined ? 165_000 : 135_000): Promise<T> {
  // Keep the deadline through body decoding as well as fetch. Aborting the browser
  // request does not prove that a server-side write stopped; callers reconcile it.
  const controller = new AbortController();
  const timeout = new RequestTimeout(t('等待管理服务响应超时，操作结果尚未确认。', 'Timed out waiting for the management service; the operation outcome is unconfirmed.'));
  let timer: ReturnType<typeof setTimeout>;
  const deadline = new Promise<never>((_, reject) => {
    timer = setTimeout(() => { reject(timeout); controller.abort(); }, Math.max(1, timeoutMs));
  });
  const request = async (): Promise<T> => {
    let response: Response;
    const lang = resolvedLang.value;
    try {
      response = await fetch(path, {
        method: body === undefined ? 'GET' : 'POST',
        headers: {
          'X-UI-Token': TOKEN,
          'X-UI-Client': client,
          'X-UI-Lang': lang,
          'Accept-Language': lang,
          ...(body === undefined ? {} : { 'Content-Type': 'application/json' }),
        },
        body: body === undefined ? undefined : JSON.stringify(body),
        signal: controller.signal,
      });
    } catch {
      if (controller.signal.aborted) throw timeout;
      throw new Offline(t('页面连不上管理服务：终端里的 codeparty-receiver up（或 ui）还开着吗？', 'Cannot reach the management console: is codeparty-receiver up (or ui) still running in the terminal?'));
    }
    const isJson = (response.headers.get('content-type') ?? '').includes('json');
    const data = isJson ? await response.json() : await response.text();
    if (!response.ok) {
      // Preserve explicit server evidence (e.g. job_submitted:false) rather than
      // turning a confirmed pre-submission refusal into an ambiguous lost receipt.
      const fields = isJson && data && typeof data === 'object' && !Array.isArray(data) ? data : {};
      const message = isJson ? fields.output ?? fields.error?.message ?? fields.error : data;
      return { ...fields, ok: false, output: typeof message === 'string' && message ? message : `HTTP ${response.status}` } as T;
    }
    return data as T;
  };
  try {
    return await Promise.race([request(), deadline]);
  } finally {
    clearTimeout(timer!);
  }
}

export const post = (path: string, body: unknown) => api<Result>(path, body);
