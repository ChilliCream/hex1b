import assert from "node:assert/strict";
import { test } from "node:test";
import { WebTerminal } from "../.build/index.js";
import { browser, Element, mounting, present } from "./fixtures/browser.mjs";

const scrolledBack = {
  generation: "1", buffer: "main", totalRows: 3, liveTop: 2, top: 1, following: false,
  rowIds: ["2"], requestId: 0, copy: null,
  selection: { requestId: 0, status: "none", mode: "character", ranges: [], text: null }
};

async function overlay(t, options) {
  const view = await mounting(t, browser(t), options);
  await view.worker.request("open");
  await present(view, { columns: 80, history: scrolledBack });
  const terminal = await view.promise;
  return terminal.element.shadowRoot.querySelector(".inspection");
}

test("The status overlay shows by default", async t => {
  const inspection = await overlay(t, {});
  assert.equal(inspection.hidden, false);
  assert.equal(inspection.querySelector(".inspection-message").textContent, "1 rows above live");
});

test("Without the status overlay nothing covers the output", async t => {
  assert.equal((await overlay(t, { statusOverlay: false })).hidden, true);
});

test("The status overlay accepts only a boolean", async t => {
  browser(t);
  await assert.rejects(WebTerminal.mount(new Element(), { url: "/ws", statusOverlay: "no" }), /must be a boolean/);
});
