import { pathToFileURL } from 'node:url';

const [entry, config] = process.argv.slice(2);
process.argv = [process.execPath, entry, '--config', config];
let stopRequested = false;
const stop = () => {
  if (process.listenerCount('SIGTERM')) process.emit('SIGTERM');
  else stopRequested = true;
};
process.on('newListener', name => { if (name === 'SIGTERM' && stopRequested) setImmediate(stop); });
process.on('message', message => { if (message?.shutdown === true) stop(); });
process.on('disconnect', stop);
process.channel?.unref();
await import(pathToFileURL(entry).href);
