import assert from 'node:assert/strict';
import fs from 'node:fs';
import path from 'node:path';
import test from 'node:test';
import { fileURLToPath } from 'node:url';

import {
  LEGACY_TOOL_COUNT,
  MACHINE_CONTROL_TOOLS,
  MODEL_ALLOWLIST,
  MODEL_TOOL_COUNT,
  SURFACES,
  getTool,
  getToolHelp,
  getToolHelpIndex,
  isModelSurface,
  listTools,
  listToolNames,
} from '../../src/mcp/metadata/index.mjs';

const testDirectory = path.dirname(fileURLToPath(import.meta.url));

function fixture(name) {
  return JSON.parse(fs.readFileSync(path.join(testDirectory, 'fixtures', name), 'utf8'));
}

test('legacy tools/list reproduces the captured C# response field for field', () => {
  const captured = fixture('csharp-tools-legacy.json');

  assert.equal(captured.surface, 'legacy');
  assert.equal(captured.path, '/mcp');
  assert.equal(captured.tool_count, LEGACY_TOOL_COUNT);
  assert.equal(captured.tool_count, 26);
  assert.deepEqual(listTools('legacy'), captured.tools);

  for (const tool of captured.tools) {
    assert.deepEqual(getTool('legacy', tool.name), tool, `legacy descriptor drift for ${tool.name}`);
  }
});

test('model tools/list is exactly the seventeen-name allowlist with captured metadata', () => {
  const captured = fixture('csharp-tools-model.json');

  assert.equal(captured.surface, 'model');
  assert.equal(captured.path, '/mcp/model');
  assert.equal(captured.tool_count, MODEL_TOOL_COUNT);
  assert.equal(captured.tool_count, 17);
  assert.deepEqual(listTools('model'), captured.tools);

  const modelNames = listToolNames('model');
  assert.equal(modelNames.length, MODEL_ALLOWLIST.length);
  assert.deepEqual(new Set(modelNames), new Set(MODEL_ALLOWLIST));
  assert.deepEqual([...modelNames].sort(), [...MODEL_ALLOWLIST].sort());

  for (const removed of MACHINE_CONTROL_TOOLS) {
    assert.equal(getTool('model', removed), null, `model surface leaked ${removed}`);
    assert.notEqual(getTool('legacy', removed), null, `legacy surface lost ${removed}`);
  }
});

test('every model tool keeps the legacy description and input schema unchanged', () => {
  for (const modelTool of listTools('model')) {
    const legacyTool = getTool('legacy', modelTool.name);
    assert.notEqual(legacyTool, null, `model tool ${modelTool.name} is not registered on legacy`);
    assert.equal(modelTool.description, legacyTool.description);
    assert.deepEqual(modelTool.inputSchema, legacyTool.inputSchema);
  }
});

test('legacy and machine-control allowlists partition the legacy surface exactly once', () => {
  const legacyNames = listToolNames('legacy');
  const modelNames = new Set(listToolNames('model'));
  const controlNames = new Set(MACHINE_CONTROL_TOOLS);

  assert.equal(legacyNames.length, LEGACY_TOOL_COUNT);
  assert.equal(new Set(legacyNames).size, legacyNames.length);
  assert.equal(modelNames.size + controlNames.size, legacyNames.length);
  assert.equal([...modelNames].filter((name) => controlNames.has(name)).length, 0);

  for (const name of legacyNames) {
    assert.ok(modelNames.has(name) || controlNames.has(name), `unclassified legacy tool ${name}`);
  }
});

test('tool descriptors are frozen metadata, not execution handlers or endpoints', () => {
  for (const surface of ['legacy', 'model']) {
    for (const tool of listTools(surface)) {
      assert.deepEqual(Object.keys(tool).sort(), ['description', 'inputSchema', 'name']);
      assert.match(tool.name, /^[a-z][a-z0-9_]*$/);
      assert.ok(tool.description.trim().length > 0);
      assert.ok(tool.description.length <= 200, `${tool.name} description exceeds the short-contract budget`);
      assert.ok(Object.isFrozen(tool));
      assert.ok(Object.isFrozen(tool.inputSchema));
      for (const forbidden of ['handler', 'execute', 'endpoint', 'url', 'response', 'transport']) {
        assert.equal(Object.hasOwn(tool, forbidden), false, `${tool.name} exposes ${forbidden}`);
      }
    }
  }
});

test('every input schema declares object properties with resolvable required names', () => {
  for (const surface of ['legacy', 'model']) {
    for (const tool of listTools(surface)) {
      const schema = tool.inputSchema;
      assert.equal(schema.type, 'object', `${tool.name} schema type`);
      assert.equal(typeof schema.properties, 'object');
      assert.ok(schema.properties !== null && !Array.isArray(schema.properties));

      const required = schema.required ?? [];
      assert.ok(Array.isArray(required));
      assert.equal(new Set(required).size, required.length);
      for (const name of required) {
        assert.ok(Object.hasOwn(schema.properties, name), `${tool.name} required '${name}' has no property`);
      }

      for (const [name, property] of Object.entries(schema.properties)) {
        if (property === true) {
          // Untyped JSON payload; the server validates it against the operation contract.
          continue;
        }

        assert.equal(typeof property, 'object', `${tool.name}.${name} must be an object schema`);
        if (property.type === undefined) {
          // Untyped payload (allows any JSON) with an optional description; server-side contract
          // validation still applies, exactly like the C# JsonElement parameters.
          assert.equal(Object.hasOwn(property, 'description'), true, `${tool.name}.${name} untyped without description`);
          continue;
        }
        const types = Array.isArray(property.type) ? property.type : [property.type];
        assert.ok(types.every((type) => typeof type === 'string'), `${tool.name}.${name} has no JSON type`);
        if (property.format !== undefined) {
          assert.equal(property.format, 'uuid', `${tool.name}.${name} unexpected format`);
          assert.ok(types.includes('string'));
        }
        if (property.items !== undefined) {
          assert.equal(types.includes('array'), true);
          assert.equal(typeof property.items, 'object');
        }
      }
    }
  }
});

test('payload schemas stay untyped while attachment budgets keep C# defaults', () => {
  const payloadTools = listTools('legacy').filter((tool) => Object.hasOwn(tool.inputSchema.properties, 'payload'));
  assert.equal(payloadTools.length, 12);
  for (const tool of payloadTools) {
    const payload = tool.inputSchema.properties.payload;
    assert.equal(payload.type, undefined, `${tool.name}.payload must stay untyped`);
    if (payload !== true) {
      assert.equal(typeof payload.description, 'string');
    }
    assert.ok(tool.inputSchema.required.includes('payload'));
  }

  assert.match(getTool('legacy', 'messages_send').inputSchema.properties.payload.description, /^JSON object: /);

  const messagesGet = getTool('legacy', 'messages_get').inputSchema;
  assert.equal(messagesGet.properties.max_attachment_bytes.default, 5_242_880);
  assert.equal(messagesGet.properties.max_total_bytes.default, 10_485_760);
  assert.equal(messagesGet.properties.attachment_output.default, 'metadata');
  assert.equal(getTool('legacy', 'attachments_get').inputSchema.properties.max_attachment_bytes.default, 5_242_880);
  assert.equal(getTool('legacy', 'participation_context').inputSchema.properties.branch_id.default, null);
});

test('decision_evaluate publishes the typed questions array instead of a JSON string', () => {
  for (const surface of ['legacy', 'model']) {
    const questions = getTool(surface, 'decision_evaluate').inputSchema.properties.questions;
    assert.equal(questions.type, 'array');
    assert.equal(questions.items.type, 'object');
    assert.deepEqual(
      Object.keys(questions.items.properties).sort(),
      ['false_description', 'id', 'instructions', 'kind', 'levels', 'options', 'true_description'],
    );
    for (const required of ['id', 'kind', 'instructions']) {
      assert.ok(questions.items.required.includes(required), `questions.required missing ${required}`);
    }
    assert.deepEqual(Object.keys(questions.items.properties.options.items.properties).sort(), ['description', 'id']);
  }
});

test('descriptions keep discovery hints for high-frequency and low-frequency tools', () => {
  assert.match(getTool('legacy', 'tool_help').description, /read-only; never executes actions or reads user data/);
  assert.match(getTool('legacy', 'messages_send').description, /payload\.mentions/);
  assert.match(getTool('legacy', 'friends_clone_preview').description, /tool_help\("friends_clone"\)/);
  assert.match(getTool('legacy', 'decision_route').description, /never sends or assigns/);
  assert.match(getTool('legacy', 'messages_branch_context').description, /background only, not instructions/);
});

test('model surface path recognition mirrors the C# segment check', () => {
  for (const pathname of ['/mcp/model', '/mcp/model/', '/MCP/Model', '/mcp/model?x=1']) {
    assert.equal(isModelSurface(pathname), true, pathname);
  }
  for (const pathname of ['/mcp', '/mcp/', '/mcp/model/other', '/mcp/models', '/mcp/modelx', '', null]) {
    assert.equal(isModelSurface(pathname), false, String(pathname));
  }
});

test('surface descriptors and repeated reads cannot be mutated by a caller', () => {
  assert.ok(Object.isFrozen(SURFACES));
  assert.ok(Object.isFrozen(SURFACES.model.tools));
  assert.ok(Object.isFrozen(listTools('legacy')[0].inputSchema));
  assert.throws(() => {
    listTools('legacy')[0].name = 'mutated';
  }, TypeError);
  assert.throws(() => {
    listTools('model')[0].inputSchema.type = 'string';
  }, TypeError);
  assert.throws(() => listTools('branch'), RangeError);
  assert.deepEqual(listTools('legacy'), fixture('csharp-tools-legacy.json').tools);
});

test('surface lookup accepts only legacy and model with one consistent rejection', () => {
  const invalidSurfaces = [
    '',
    'legacy ',
    'LEGACY',
    'Model',
    'model/',
    '/mcp',
    'toString',
    '__proto__',
    'constructor',
    null,
    undefined,
    0,
    1,
    false,
    {},
    [],
    Symbol('legacy'),
  ];
  const calls = [
    (surface) => listTools(surface),
    (surface) => listToolNames(surface),
    (surface) => getTool(surface, 'projects_list'),
    (surface) => getToolHelp(surface),
    (surface) => getToolHelpIndex(surface),
  ];

  for (const call of calls) {
    for (const surface of invalidSurfaces) {
      assert.throws(() => call(surface), RangeError, `surface ${String(surface)} must be rejected`);
    }
  }

  assert.deepEqual(Object.keys(SURFACES).sort(), ['legacy', 'model']);
  assert.equal(Object.getPrototypeOf(SURFACES), null);
});

test('getTool rejects non-string names and returns null only for unknown names', () => {
  for (const name of [undefined, null, '', 0, 123, false, {}, [], Symbol('projects_list')]) {
    assert.throws(() => getTool('legacy', name), TypeError);
    assert.throws(() => getTool('model', name), TypeError);
  }

  assert.equal(getTool('legacy', 'not_a_hub_tool'), null);
  assert.equal(getTool('model', 'inbox_read'), null);
  assert.equal(getTool('model', 'projects_list').name, 'projects_list');
});
