// Pure helpers for the per-user management console on native Windows. The console deliberately is
// not an SCM service: receiver services run as NT SERVICE\<name> and must not host the page (it acts
// as the user, keeps data in the user's profile and asks for UAC only for individual SCM actions).
// A per-user logon entry plus one detached background process gives the same singleton behaviour.
export const consoleRunKey = 'HarnessHubReceiverConsole';
export const consoleRunPath = 'HKCU\\Software\\Microsoft\\Windows\\CurrentVersion\\Run';
export const defaultConsolePort = 5619;

/** Accepts a port-like value; returns the fallback unless it is an integer in 1..65535. */
export function consolePort(value, fallback = defaultConsolePort) {
  const numeric = typeof value === 'number' ? value : Number(String(value ?? '').trim());
  return Number.isInteger(numeric) && numeric >= 1 && numeric <= 65535 ? numeric : fallback;
}

/**
 * Command line stored in the Run value. It also carries the effective Hub URL and UI language, so
 * a remote-Hub user is not sent back to 127.0.0.1 after signing in again (the Run entry has no
 * environment of its own).
 */
export function consoleCommand({ node, server, port = defaultConsolePort, hubUrl = null, lang = null }) {
  let command = `"${node}" "${server}" --no-open --port ${consolePort(port)}`;
  if (hubUrl) command += ` --hub-url "${hubUrl}"`;
  if (lang) command += ` --lang ${lang}`;
  return command;
}

/** Reads back a command line written by consoleCommand; null if it is unrecognisable. */
export function parseConsoleCommand(value) {
  const head = /^"([^"\r\n]+)"\s+"([^"\r\n]+)"(.*)$/.exec(String(value ?? ''));
  if (!head) return null;
  let rest = head[3].trim();
  let port = defaultConsolePort;
  let hubUrl = null;
  let lang = null;
  let noOpen = false;
  while (rest) {
    let match;
    if ((match = /^--no-open(?:\s+|$)/.exec(rest))) {
      noOpen = true;
      rest = rest.slice(match[0].length);
    } else if ((match = /^--port\s+(\d+)(?:\s+|$)/.exec(rest))) {
      port = consolePort(match[1]);
      rest = rest.slice(match[0].length);
    } else if ((match = /^--hub-url\s+"([^"\r\n]+)"(?:\s+|$)/.exec(rest))) {
      hubUrl = match[1];
      rest = rest.slice(match[0].length);
    } else if ((match = /^--lang\s+([A-Za-z][A-Za-z0-9-]*)(?:\s+|$)/.exec(rest))) {
      lang = match[1];
      rest = rest.slice(match[0].length);
    } else {
      return null;
    }
  }
  return { node: head[1], server: head[2], port, hubUrl, lang, noOpen };
}

/** True when the existing Run value should be replaced with the desired command. */
export function consoleUpdateNeeded(existing, desired) {
  if (!existing) return true;
  return existing.trim() !== desired.trim();
}
