import { AsyncLocalStorage } from 'node:async_hooks';
import { randomBytes, randomUUID, timingSafeEqual } from 'node:crypto';
import { mkdtemp, rm, writeFile } from 'node:fs/promises';
import net from 'node:net';
import os from 'node:os';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { msg } from '../common/locale.mjs';

const scope = new AsyncLocalStorage();
const helper = fileURLToPath(new URL('./sudo-askpass.mjs', import.meta.url));
const quote = value => "'" + value.replaceAll("'", "'\\''") + "'";
const mutations = new Set(['install', 'start', 'stop', 'restart', 'uninstall', 'login', 'logout', 'token', 'secret', 'discover', 'proxy']);

// sudo invokes askpass only when authentication is necessary. Each service.sh
// process gets a private socket, and only the originating page can answer it.
export class SudoPrompts {
  #pending = new Map();

  run(client, signal, action) {
    if (process.platform !== 'linux' || typeof client !== 'string' || !/^[a-f0-9-]{36}$/.test(client)) return action();
    return scope.run({ client, prompts: this, signal }, action);
  }

  current(client) {
    for (const prompt of this.#pending.values()) {
      if (prompt.client === client) return { id: prompt.id, target: prompt.target, action: prompt.action };
    }
    return null;
  }

  answer(client, { id, password, cancel }) {
    const prompt = this.#pending.get(id);
    if (!prompt || prompt.client !== client) throw Object.assign(new Error(msg('授权请求已结束，请查看操作结果。', 'Authorization request has ended; check the operation result.')), { status: 409 });
    if (cancel !== true && (typeof password !== 'string' || !password || Buffer.byteLength(password) > 4096 || /[\r\n\0]/.test(password)))
      throw Object.assign(new Error(msg('请输入有效的 Linux 登录密码。', 'Enter a valid Linux login password.')), { status: 400 });
    if (cancel === true) prompt.cancel();
    else {
      this.#pending.delete(id);
      prompt.socket.end(password + '\n');
    }
    return { ok: true };
  }

  async launch({ client, signal }, target, action, start) {
    const dir = await mkdtemp(path.join(os.tmpdir(), 'hh-sudo-'));
    const askpass = path.join(dir, 'askpass');
    const address = path.join(dir, 'prompt.sock');
    const proof = randomBytes(32);
    let cancelled = false;
    const sockets = new Set();
    const cancel = () => { cancelled = true; for (const socket of sockets) socket.destroy(); };
    const server = net.createServer(socket => {
      if (cancelled || signal.aborted) return socket.destroy();
      const id = randomUUID();
      sockets.add(socket);
      socket.setTimeout(2000, () => socket.destroy());
      let received = Buffer.alloc(0);
      const authenticate = chunk => {
        received = Buffer.concat([received, chunk]);
        if (received.length < proof.length) return;
        socket.removeListener('data', authenticate);
        if (received.length !== proof.length || !timingSafeEqual(received, proof)) return socket.destroy();
        this.#pending.set(id, { id, client, target, action, socket, cancel });
        socket.removeAllListeners('timeout');
        socket.setTimeout(75_000, cancel);
      };
      socket.on('data', authenticate);
      socket.on('error', () => {});
      socket.on('close', () => { this.#pending.delete(id); sockets.delete(socket); });
    });
    const close = async () => {
      cancel();
      signal.removeEventListener('abort', cancel);
      if (server.listening) await new Promise(resolve => server.close(resolve));
      await rm(dir, { recursive: true, force: true });
    };
    try {
      await writeFile(askpass, '#!/bin/sh\nexec ' + [process.execPath, helper, address].map(quote).join(' ') + '\n', { mode: 0o700 });
      await new Promise((resolve, reject) => {
        server.once('error', reject);
        server.listen(address, resolve);
      });
      signal.throwIfAborted();
      signal.addEventListener('abort', cancel, { once: true });
      const child = start(askpass, proof.toString('hex'));
      child.once('exit', cancel);
      child.once('close', () => { void close().catch(() => {}); });
      return child;
    } catch (error) {
      await close();
      throw error;
    }
  }
}

export function withPageAuthorization(args, start) {
  const request = scope.getStore();
  return request && mutations.has(args[1]) && /^[a-z0-9][a-z0-9@-]*$/.test(args[0])
    ? request.prompts.launch(request, args[0], args[1], start) : start();
}
