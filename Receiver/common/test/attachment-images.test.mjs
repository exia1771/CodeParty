import test from 'node:test';
import assert from 'node:assert/strict';
import { loadMessageImages } from '../hub/messages.mjs';

const PROJECT = '00000000-0000-4000-8000-000000000001';
const MESSAGE = '00000000-0000-4000-8000-000000000002';
const ATTACHMENT = '00000000-0000-4000-8000-000000000003';
const PNG = Buffer.from([0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a]);
const message = byteSize => ({ message_id: MESSAGE, attachments: [{ attachment_id: ATTACHMENT, kind: 'image',
  media_type: 'image/png', byte_size: byteSize, name: 'shot.png' }] });
const hub = bytes => ({ async getBytes() { return { bytes, mediaType: 'image/png' }; } });

test('an empty or short download is never marked as an included image', async () => {
  const empty = await loadMessageImages(hub(Buffer.alloc(0)), PROJECT, message(8), { acceptsImages: true, hubCapable: true });
  assert.equal(empty.images.length, 0);
  assert.deepEqual(empty.statuses[0], { attachment_id: ATTACHMENT, status: 'metadata', reason: 'content_mismatch' });

  const short = await loadMessageImages(hub(PNG.subarray(0, 4)), PROJECT, message(8), { acceptsImages: true, hubCapable: true });
  assert.equal(short.images.length, 0);
  assert.equal(short.statuses[0].reason, 'content_mismatch');
});

test('non-image bytes with an image declaration are rejected as a MIME mismatch', async () => {
  const result = await loadMessageImages(hub(Buffer.from('text')), PROJECT, message(4), { acceptsImages: true, hubCapable: true });
  assert.equal(result.images.length, 0);
  assert.equal(result.statuses[0].reason, 'mime_mismatch');
});

test('a real PNG is included with the detected MIME and byte count', async () => {
  const result = await loadMessageImages(hub(PNG), PROJECT, message(8), { acceptsImages: true, hubCapable: true });
  assert.equal(result.images.length, 1);
  assert.equal(result.images[0].mediaType, 'image/png');
  assert.equal(result.statuses[0].status, 'included');
  assert.equal(result.statuses[0].byte_size, 8);
});

test('old Hub and non-image receivers keep metadata with the right reason', async () => {
  const oldHub = await loadMessageImages(hub(PNG), PROJECT, message(8), { acceptsImages: true, hubCapable: false });
  assert.equal(oldHub.images.length, 0);
  assert.equal(oldHub.statuses[0].reason, 'hub_without_attachment_bytes');
  const textOnly = await loadMessageImages(hub(PNG), PROJECT, message(8), { acceptsImages: false, hubCapable: true });
  assert.equal(textOnly.images.length, 0);
  assert.equal(textOnly.statuses[0].reason, 'receiver_without_image_input');
});
