export const MIN_FONT_SIZE = 8;
export const MAX_FONT_SIZE = 48;
const MAX_COLUMNS = 1024;
const MAX_ROWS = 256;
const NATIVE_FONT_SIZE = 16;

export function dimensions(columns: number, rows: number): TerminalGrid {
  if (!Number.isInteger(columns) || columns < 1 || columns > MAX_COLUMNS ||
      !Number.isInteger(rows) || rows < 1 || rows > MAX_ROWS) {
    throw new RangeError(`Requested grid must be 1-${MAX_COLUMNS} columns by 1-${MAX_ROWS} rows`);
  }
  return { columns, rows };
}

export function normalizeSizing(sizing: TerminalSizing = { mode: "auto" }, previousFontSize = NATIVE_FONT_SIZE): TerminalSizingState {
  if (!sizing || !["auto", "fixed"].includes(sizing.mode)) {
    throw new TypeError("Sizing mode must be 'auto' or 'fixed'");
  }
  const fontSize = sizing.fontSize ?? previousFontSize;
  if (!Number.isInteger(fontSize) || fontSize < MIN_FONT_SIZE || fontSize > MAX_FONT_SIZE) {
    throw new RangeError(`Font size must be an integer from ${MIN_FONT_SIZE} to ${MAX_FONT_SIZE}`);
  }
  return sizing.mode === "fixed"
    ? { mode: "fixed", fontSize, ...dimensions(sizing.columns, sizing.rows) }
    : { mode: "auto", fontSize };
}

/**
 * Cell dimensions in CSS pixels, rounded so that each cell covers whole device pixels. Glyphs and lines then keep the
 * same shape in every row.
 */
export function cellSize(geometry: TerminalGeometry, scale: number, pixelRatio: number): TerminalSize {
  const snap = (length: number) => Math.max(1, Math.round(length * scale * pixelRatio)) / pixelRatio;
  return { width: snap(geometry.cellWidth), height: snap(geometry.cellHeight) };
}

export function requestedGrid(size: TerminalSize, geometry: TerminalGeometry, sizing: TerminalSizingState,
  pixelRatio: number): TerminalGrid | null {
  if (sizing.mode === "fixed") return { columns: sizing.columns, rows: sizing.rows };
  if (size.width <= 0 || size.height <= 0) return null;
  const cell = cellSize(geometry, sizing.fontSize / NATIVE_FONT_SIZE, pixelRatio);
  return {
    columns: Math.max(1, Math.min(MAX_COLUMNS, Math.floor(size.width / cell.width))),
    rows: Math.max(1, Math.min(MAX_ROWS, Math.floor(size.height / cell.height)))
  };
}

export function fittedScale(size: TerminalSize, geometry: TerminalGeometry, isPrimary: boolean, sizing: TerminalSizingState): number {
  const maximum = isPrimary && sizing.mode === "auto" ? sizing.fontSize / NATIVE_FONT_SIZE : Infinity;
  return Math.max(0, Math.min(maximum,
    size.width / (geometry.columns * geometry.cellWidth),
    size.height / (geometry.rows * geometry.cellHeight)));
}
import type { TerminalGeometry, TerminalGrid, TerminalSize, TerminalSizing, TerminalSizingState } from "./types.js";
