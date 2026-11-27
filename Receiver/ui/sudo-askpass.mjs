// stdout is sudo's private password pipe. An unanswered or cancelled prompt
// closes the socket without a line and must fail authentication.
import net from 'node:net';

const socket = net.connect(process.argv[2]);
socket.once('connect', () => socket.write(Buffer.from(process.env.HARNESSHUB_UI_SUDO_PROOF ?? '', 'hex')));
let answered = false;
socket.on('data', chunk => {
  answered = true;
  process.stdout.write(chunk);
});
socket.on('error', () => { process.exitCode = 1; });
socket.on('end', () => { if (!answered) process.exitCode = 1; });
