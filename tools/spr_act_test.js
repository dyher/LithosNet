#!/usr/bin/env node
// SPR/ACT 解析器合成 fixture 測試（自寫 bytes，非真資源）。
"use strict";
const assert = require("assert");
const { parseSpr, parseAct, sprFrameRgba, drawEntitySprite,
        dirFromDelta, actionIndex, frameAt } =
  require("../mudlib/www/spr.js");

// 合成 SPR 2.1：1 indexed 幀 2x2（RLE）+ 1 RGBA 幀 1x2 + 調色盤
function makeSpr() {
  const parts = [];
  const head = Buffer.alloc(8);
  head.write("SP"); head.writeUInt16LE(0x0201, 2);
  head.writeUInt16LE(1, 4); head.writeUInt16LE(1, 6);
  parts.push(head);
  // indexed 2x2: [1,0, 0,2] RLE = 01 00 02 02
  const f1 = Buffer.alloc(6);
  f1.writeUInt16LE(2, 0); f1.writeUInt16LE(2, 2); f1.writeUInt16LE(4, 4);
  parts.push(f1, Buffer.from([1, 0, 2, 2]));
  // RGBA 1x2: 儲存序下->上：下=(0,0,255,255) 上=(255,0,0,255)
  const f2 = Buffer.alloc(4);
  f2.writeUInt16LE(1, 0); f2.writeUInt16LE(2, 2);
  parts.push(f2, Buffer.from([0, 0, 255, 255, 255, 0, 0, 255]));
  const pal = Buffer.alloc(1024);
  pal.set([255, 0, 0, 255], 4);   // index1 紅
  pal.set([0, 255, 0, 255], 8);   // index2 綠
  parts.push(pal);
  return Buffer.concat(parts);
}
const sprBuf = makeSpr();
const spr = parseSpr(sprBuf.buffer.slice(
  sprBuf.byteOffset, sprBuf.byteOffset + sprBuf.length));
assert.strictEqual(spr.version, 0x0201);
assert.strictEqual(spr.frames.length, 2);
const img0 = sprFrameRgba(spr, 0);
assert.deepStrictEqual([...img0.rgba.slice(0, 4)], [255, 0, 0, 255]);
assert.deepStrictEqual([...img0.rgba.slice(4, 8)], [0, 0, 0, 0]);
assert.deepStrictEqual([...img0.rgba.slice(12, 16)], [0, 255, 0, 255]);
const img1 = sprFrameRgba(spr, 1); // 翻轉後上=紅
assert.deepStrictEqual([...img1.rgba.slice(0, 4)], [255, 0, 0, 255]);
assert.deepStrictEqual([...img1.rgba.slice(4, 8)], [0, 0, 255, 255]);

// 合成 ACT 2.5：1 action、2 frames、每 frame 1 layer + 延遲表
function makeAct() {
  const head = Buffer.alloc(16);
  head.write("AC"); head.writeUInt16LE(0x0205, 2);
  head.writeUInt16LE(1, 4);
  const parts = [head];
  const ac = Buffer.alloc(4); ac.writeUInt32LE(2, 0); parts.push(ac);
  for (let f = 0; f < 2; f++) {
    parts.push(Buffer.alloc(32));
    const lc = Buffer.alloc(4); lc.writeUInt32LE(1, 0); parts.push(lc);
    const layer = Buffer.alloc(36);
    layer.writeInt32LE(f, 0); layer.writeInt32LE(-f, 4);
    layer.writeUInt32LE(f, 8); layer.writeUInt32LE(0, 12);
    layer.writeUInt32LE(0xffffffff, 16);
    layer.writeFloatLE(1, 20); layer.writeFloatLE(1, 24);
    layer.writeInt32LE(0, 28); layer.writeUInt32LE(0, 32);
    parts.push(layer);
    const ev = Buffer.alloc(4); ev.writeInt32LE(-1, 0); parts.push(ev);
  }
  const delay = Buffer.alloc(4); delay.writeFloatLE(0.15, 0);
  parts.push(delay);
  return Buffer.concat(parts);
}
const actBuf = makeAct();
const act = parseAct(actBuf.buffer.slice(
  actBuf.byteOffset, actBuf.byteOffset + actBuf.length));
assert.strictEqual(act.actions.length, 1);
assert.strictEqual(act.actions[0].frames.length, 2);
assert.strictEqual(act.actions[0].frames[1].layers[0].sprIndex, 1);
assert.strictEqual(act.actions[0].frames[1].layers[0].x, 1);
assert.ok(Math.abs(act.delays[0] - 0.15) < 1e-6);

// ---- entity 渲染 helpers -------------------------------------------
// 方向：地圖 y 向北，0 南逆時針 8 方向
assert.strictEqual(dirFromDelta(0, -1), 0);   // 南
assert.strictEqual(dirFromDelta(-1, -1), 1);  // 西南
assert.strictEqual(dirFromDelta(-1, 0), 2);   // 西
assert.strictEqual(dirFromDelta(-1, 1), 3);   // 西北
assert.strictEqual(dirFromDelta(0, 1), 4);    // 北
assert.strictEqual(dirFromDelta(1, 1), 5);    // 東北
assert.strictEqual(dirFromDelta(1, 0), 6);    // 東
assert.strictEqual(dirFromDelta(1, -1), 7);   // 東南
assert.strictEqual(dirFromDelta(0, 0), 0);    // 無位移退南
// action 選取：完整形狀 walk=8+dir；組數不足退 idle 方向組/0
assert.strictEqual(actionIndex("idle", 6, 48), 6);
assert.strictEqual(actionIndex("walk", 6, 48), 14);
assert.strictEqual(actionIndex("attack", 0, 48), 24);
assert.strictEqual(actionIndex("walk", 6, 8), 6);   // 只有 idle 組
assert.strictEqual(actionIndex("walk", 6, 1), 0);   // 只有 1 action
assert.strictEqual(actionIndex("unknown", 3, 48), 3);
// frame 時鐘：延遲表 0.15s/幀，2 frames 循環；無表退 150ms
assert.strictEqual(frameAt(act, 0, 0), 0);
assert.strictEqual(frameAt(act, 0, 149), 0);
assert.strictEqual(frameAt(act, 0, 151), 1); // f32 延遲略大於 150ms
assert.strictEqual(frameAt(act, 0, 301), 0);
assert.strictEqual(frameAt({ actions: act.actions, delays: [] },
                           0, 150), 1);
assert.strictEqual(frameAt(null, 0, 150), 0);

// drawEntitySprite：stub document/ImageData/ctx 記錄 drawImage
let putCount = 0;
global.ImageData = class { constructor(rgba, w, h) {
  this.data = rgba; this.width = w; this.height = h; } };
global.document = { createElement: () => ({
  width: 0, height: 0,
  getContext: () => ({ putImageData: () => { putCount++; } }),
}) };
function fakeCtx() {
  const calls = { drawImage: 0, translate: [] };
  return { calls,
    save() {}, restore() {}, scale() {}, rotate() {},
    translate(x, y) { calls.translate.push([x, y]); },
    drawImage() { calls.drawImage++; } };
}
let ctx = fakeCtx();
// 有 SPR+ACT：畫 1 layer，錨點含 layer offset（frame0 x=0,y=0）
assert.strictEqual(drawEntitySprite(ctx, spr, act, 100, 200,
  { dir: 0, motion: "idle", time: 0, scale: 1 }), 1);
assert.strictEqual(ctx.calls.drawImage, 1);
assert.deepStrictEqual(ctx.calls.translate[0], [100, 200]);
// frame1（time 200ms）：layer offset x=1,y=-1，scale 2 放大 offset
ctx = fakeCtx();
assert.strictEqual(drawEntitySprite(ctx, spr, act, 100, 200,
  { dir: 0, motion: "idle", time: 200, scale: 2 }), 1);
assert.deepStrictEqual(ctx.calls.translate[0], [102, 198]);
// 只有 SPR（無 ACT）：畫第 0 幀
ctx = fakeCtx();
assert.strictEqual(drawEntitySprite(ctx, spr, null, 10, 20, {}), 1);
assert.strictEqual(ctx.calls.drawImage, 1);
// 無資源回 0（www 退色塊），不畫任何東西
ctx = fakeCtx();
assert.strictEqual(drawEntitySprite(ctx, null, null, 0, 0, {}), 0);
assert.strictEqual(ctx.calls.drawImage, 0);
// 圖幀 canvas 快取：同 spr 重複繪製不重做 putImageData
const before = putCount;
drawEntitySprite(fakeCtx(), spr, act, 0, 0, { time: 0 });
drawEntitySprite(fakeCtx(), spr, act, 0, 0, { time: 200 });
assert.strictEqual(putCount, before);
console.log("spr_act_test PASS");
