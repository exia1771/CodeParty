# Store storage-amplification benchmark

Read-only measurement for `common/store.mjs` (UX-04.04). It creates temporary
directories and synthetic connector state; it never starts a connector, calls a
Hub, touches a real state directory, or changes Store code.

```bash
node --expose-gc common/bench/storage-amplification.mjs --out /tmp/storage-bench.json
```

- Histories: 10 / 100 / 10,000 terminal events plus one in-flight event.
- Append: 10 and 100 events from an empty Store, with ingest and terminal
  update writes counted separately. 10,000-event history is synthesized in one
  file; 20 marginal appends are measured there (a full sequential 10k append
  would rewrite tens of GB and is not run).
- Per mutation the script reads the resulting `state.json` size; Store performs
  one pretty JSON serialization, one `writeFile` and one `rename` per mutation.
- Clone/serialize/scan samples are 20/20/100 iterations; append samples are the
  actual append count. The 10k section also compares `snapshot().queue` with the
  scoped `queueItems` API (20 calls each), a 100-event continuous ingest, and
  10/100-event batch versus serial ingest. `next.old` is a connector-style
  `snapshot().queue`/filter/sort simulation, not the old Store.nextQueued method
  (which had no full clone). `--expose-gc` is used before memory readings.
- Numbers are local WSL2/Node measurements for comparison, not product SLAs.
