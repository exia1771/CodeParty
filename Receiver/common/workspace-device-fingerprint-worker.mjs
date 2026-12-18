import { parentPort } from 'node:worker_threads';
import { readWindowsDeviceFingerprint } from './workspace-device-fingerprint.mjs';

const controller = new AbortController();
parentPort.once('message', () => controller.abort());
try {
  parentPort.postMessage(await readWindowsDeviceFingerprint({ signal: controller.signal }));
} finally {
  parentPort.close();
}
