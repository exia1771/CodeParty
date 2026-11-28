import test from 'node:test';
import assert from 'node:assert/strict';
import { ANTIGRAVITY_EXTENSION_CAPABILITIES, classifyAntigravityMcpDefinition } from '../src/native/extensions.mjs';
import { NativeRuntime } from '../src/native/runtime.mjs';

test('Antigravity reports honest extension boundaries without claiming native Skill registration or mutating global mcp_config.json', () => {
  assert.equal(ANTIGRAVITY_EXTENSION_CAPABILITIES.exclusiveSelection, false);
  assert.equal(ANTIGRAVITY_EXTENSION_CAPABILITIES.nativeSkillRegistration, false);
  assert.equal(ANTIGRAVITY_EXTENSION_CAPABILITIES.contentLoadedSkills, true);
  assert.equal(ANTIGRAVITY_EXTENSION_CAPABILITIES.httpMcp, false);
  assert.equal(ANTIGRAVITY_EXTENSION_CAPABILITIES.mcpEnvInjection, false);
  assert.equal(ANTIGRAVITY_EXTENSION_CAPABILITIES.dynamicMcpUnload, false);
  assert.equal(ANTIGRAVITY_EXTENSION_CAPABILITIES.mutatesGlobalMcpConfig, false);

  const runtime = new NativeRuntime({ home: '/tmp/agy-test', workspace: '/tmp/agy-ws', token: 'tok', hubUrl: 'http://127.0.0.1:1' });
  assert.equal(runtime.extensionsSupported(), false);
  assert.deepEqual(runtime.getExtensionCapabilities(), ANTIGRAVITY_EXTENSION_CAPABILITIES);
});

test('classifyAntigravityMcpDefinition distinguishes HTTP, env, missing binding, and unverified stdio subset', () => {
  const httpRes = classifyAntigravityMcpDefinition({
    extension_id: 'shared-mcp-11111111111111111111111111111111-v1',
    kind: 'mcp',
    mcp: { transport: 'http', url: 'https://example.invalid/mcp', headers_env: {} },
  });
  assert.equal(httpRes.supported, false);
  assert.equal(httpRes.code, 'unsupported');

  const envRes = classifyAntigravityMcpDefinition({
    extension_id: 'shared-mcp-11111111111111111111111111111111-v1',
    kind: 'mcp',
    mcp: { transport: 'stdio', command: '/usr/bin/tool', args: [], env: { TOKEN: 'SECRET_REF' } },
  });
  assert.equal(envRes.supported, false);
  assert.equal(envRes.code, 'unsupported');

  const missingCmd = classifyAntigravityMcpDefinition({
    extension_id: 'shared-mcp-11111111111111111111111111111111-v1',
    kind: 'mcp',
    mcp: { transport: 'stdio', command: null, args: [], env: {} },
  });
  assert.equal(missingCmd.supported, false);
  assert.equal(missingCmd.code, 'missing_binding');

  const stdioNoEnv = classifyAntigravityMcpDefinition({
    extension_id: 'shared-mcp-11111111111111111111111111111111-v1',
    kind: 'mcp',
    mcp: { transport: 'stdio', command: '/usr/bin/tool', args: ['--stdio'], env: {} },
  });
  assert.equal(stdioNoEnv.supported, false);
  assert.equal(stdioNoEnv.fitsStdioSubsetShape, true);
  assert.equal(stdioNoEnv.code, 'unsupported');
  assert.equal(stdioNoEnv.candidateServer.type, 'stdio');
  assert.equal(stdioNoEnv.candidateServer.command, '/usr/bin/tool');
});
