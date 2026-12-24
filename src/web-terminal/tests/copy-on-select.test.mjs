import assert from "node:assert/strict";
import { test } from "node:test";
import { setImmediate as nextTurn } from "node:timers/promises";
import { WebTerminal } from "../.build/index.js";
import { browser, Element, mounting, present } from "./fixtures/browser.mjs";

function history(selection = {}, copy = null) {
  return {
    generation: "1", buffer: "main", totalRows: 2, liveTop: 1, top: 1, following: true,
    rowIds: ["2"], requestId: 0, copy,
    selection: { requestId: 0, status: "none", mode: "character", ranges: [], text: null, ...selection }
  };
}

function emit(target, type, data = {}) {
  const event = new Event(type, { cancelable: true });
  Object.assign(event, {
    pointerId: 1, pointerType: "mouse", button: 0, buttons: 1, clientX: 5, clientY: 5, detail: 0,
    composedPath: () => [target], ...data
  });
  target.dispatchEvent(event);
}

/** Mounts a view and answers its commands like the producer: the newest selection is valid and copies resolve. */
async function setup(t, options = {}) {
  const clipboard = [];
  const errors = [];
  const workers = browser(t, {
    ClipboardItem: class { constructor(parts) { this.parts = parts; } },
    navigator: { clipboard: { async write(items) {
      clipboard.push(await (await items[0].parts["text/plain"]).text());
    } } }
  });
  const view = await mounting(t, workers, { onInputError: error => errors.push(error.message), ...options });
  await view.worker.request("open");
  await present(view, { columns: 80, history: history() });
  const terminal = await view.promise;
  let revision = 1;
  const commands = async type => {
    await view.worker.request("flush");
    return view.worker.commands.filter(command => command.type === type);
  };
  return {
    terminal, clipboard, errors, commands,
    canvas: terminal.element.shadowRoot.querySelector("canvas"),
    async select(text) {
      const { requestId } = (await commands("selection")).at(-1);
      const selection = { requestId, status: "valid", mode: "character",
        ranges: [{ row: 0, startColumn: 0, endColumn: text.length }], text };
      await present(view, { columns: 80, revision: ++revision, history: history(selection) });
      const copy = (await commands("copy")).at(-1);
      if (copy?.selectionRequestId === requestId)
        await present(view, { columns: 80, revision: ++revision,
          history: history(selection, { requestId: copy.requestId, status: "valid", text }) });
      await nextTurn();
    }
  };
}

const drag = canvas => {
  emit(canvas, "pointerdown");
  emit(canvas, "pointermove", { clientX: 60 });
  emit(canvas, "pointerup", { clientX: 60, buttons: 0 });
};

test("A finished drag copies its selection once", async t => {
  const view = await setup(t, { copyOnSelect: true });
  emit(view.canvas, "pointerdown");
  emit(view.canvas, "pointermove", { clientX: 60 });
  await view.select("par");
  assert.deepEqual(view.clipboard, [], "An unfinished drag must not copy");
  emit(view.canvas, "pointerup", { clientX: 60, buttons: 0 });
  await view.select("partial");
  await view.select("partial");
  assert.deepEqual(view.clipboard, ["partial"]);
  assert.equal(view.terminal.selection.active, true, "The selection stays visible");
  assert.deepEqual(view.errors, []);
});

test("Copy on select is off by default and accepts only a boolean", async t => {
  const view = await setup(t);
  drag(view.canvas);
  await view.select("text");
  assert.deepEqual(view.clipboard, []);
  await assert.rejects(WebTerminal.mount(new Element(), { url: "/ws", copyOnSelect: "yes" }), /must be a boolean/);
});

test("Plain clicks and find matches leave the clipboard alone", async t => {
  const view = await setup(t, { copyOnSelect: true });
  emit(view.canvas, "pointerdown", { detail: 1 });
  emit(view.canvas, "pointerup", { buttons: 0 });
  emit(view.canvas, "click", { detail: 1 });
  await view.select("a");
  view.terminal.findText("match", "next");
  assert.equal((await view.commands("find")).length, 1);
  await view.select("match");
  assert.deepEqual(view.clipboard, []);
});

test("Double and triple clicks copy without reporting the superseded copy", async t => {
  const view = await setup(t, { copyOnSelect: true });
  for (const detail of [1, 2]) {
    emit(view.canvas, "pointerdown", { detail });
    emit(view.canvas, "pointerup", { buttons: 0 });
    emit(view.canvas, "click", { detail });
  }
  await view.select("word");
  assert.deepEqual(view.clipboard, ["word"]);
  emit(view.canvas, "pointerdown", { detail: 3 });
  emit(view.canvas, "pointerup", { buttons: 0 });
  await view.select("whole line");
  assert.deepEqual(view.clipboard, ["word", "whole line"]);
  assert.deepEqual(view.errors, []);
  assert.equal(view.terminal.selection.copyError, "");
});

test("A click that the browser reports late as a double click copies the word", async t => {
  const view = await setup(t, { copyOnSelect: true });
  emit(view.canvas, "pointerdown");
  emit(view.canvas, "pointerup", { buttons: 0 });
  emit(view.canvas, "click", { detail: 2 });
  await view.select("word");
  assert.deepEqual(view.clipboard, ["word"]);
});

test("A cancelled drag does not copy", async t => {
  const view = await setup(t, { copyOnSelect: true });
  emit(view.canvas, "pointerdown");
  emit(view.canvas, "pointermove", { clientX: 60 });
  emit(view.canvas, "pointercancel");
  await view.select("text");
  assert.deepEqual(view.clipboard, []);
});
