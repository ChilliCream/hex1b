import assert from "node:assert/strict";
import { test } from "node:test";
import { browser, frame } from "./fixtures/browser.mjs";

/** Runs the real worker and presents a first frame that shows "A". */
async function presentedWorker(t) {
  browser(t);
  const worker = new Worker("terminal-worker.js");
  await worker.request("input", { message: { type: "init", canvas: {}, scale: 1,
    font: {}, renderer: "webgl2", transport: { type: "websocket", url: "wss://example.test" } } });
  await worker.request("open");
  await worker.request("frame", { buffer: frame() });
  await worker.request("draw");
  return worker;
}
const letter = (revision, text) => ({ buffer: frame({ revision, cells: [{ index: 0, text, width: 1 }] }) });
const drawnText = async worker => (await worker.request("rendererState")).text;
const acknowledged = worker => worker.commands.filter(command => command.type === "ack").map(command => command.revision);

test("A frame for an idle view is drawn in the next animation frame without a GPU wait before it", async t => {
  const w = await presentedWorker(t);
  await w.request("holdGpu");
  await w.request("frame", letter(2, "B"));
  await w.request("draw");
  assert.equal(await drawnText(w), "B");
  assert.deepEqual(acknowledged(w), [1], "the acknowledgement still waits for the GPU");
  await w.request("release");
  assert.deepEqual(acknowledged(w), [1, 2]);
});

test("A frame that arrives during a local draw replaces textures only after the GPU completed that draw", async t => {
  const w = await presentedWorker(t);
  await w.request("hold");
  await w.request("input", { message: { type: "viewport", width: 200, height: 100 } });
  await w.request("draw");
  await w.request("frame", letter(2, "B"));
  await w.request("draw");
  assert.equal(await w.request("imageUpdates"), 1, "only the first frame has updated its images");
  assert.equal(await drawnText(w), "A");
  await w.request("release");
  assert.equal(await w.request("imageUpdates"), 2);
  assert.deepEqual(acknowledged(w), [1]);
  await w.request("draw");
  assert.equal(await drawnText(w), "B");
  assert.deepEqual(acknowledged(w), [1, 2]);
});

test("Frames and local changes share one draw per animation frame, in order", async t => {
  const w = await presentedWorker(t);
  let previous = "A";
  for (const [revision, text] of [[2, "B"], [3, "C"], [4, "D"]]) {
    await w.request("input", { message: { type: "viewport", width: 100 * revision, height: 100 } });
    await w.request("frame", letter(revision, text));
    await w.request("input", { message: { type: "viewport", width: 100 * revision, height: 200 } });
    assert.equal(await drawnText(w), previous, "nothing is drawn outside an animation frame");
    await w.request("draw");
    assert.equal(await drawnText(w), text);
    const { stats } = w.outputs.filter(message => message.type === "stats").at(-1);
    assert.equal(stats.presentations, revision);
    previous = text;
  }
  assert.deepEqual(acknowledged(w), [1, 2, 3, 4]);
});

test("A frame that ends without a draw is acknowledged only after the GPU completed its uploads", async t => {
  const w = await presentedWorker(t);
  await w.request("holdGpu");
  // Only the first of two marker pages arrives, so there is nothing to draw yet.
  const history = { generation: "1", buffer: "main", totalRows: 1, liveTop: 0, top: 0, following: true,
    requestId: 0, rowIds: ["1"], selection: { requestId: 0, status: "none", mode: "character", ranges: [], text: null },
    copy: null, markers: [{ id: "command:1", source: "command", buffer: "main", row: 0, column: 0,
      phase: "executing", exitCode: null }], markerResult: null,
    markerPage: { revision: "1", offset: 0, total: 2 } };
  await w.request("frame", { buffer: frame({ revision: 2, history }) });
  assert.equal(await w.request("imageUpdates"), 2);
  assert.deepEqual(acknowledged(w), [1]);
  await w.request("release");
  assert.deepEqual(acknowledged(w), [1, 2]);
});
