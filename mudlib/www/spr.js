// SPR/ACT 解析器（www 真資源渲染形狀，資源使用者自備）。
// RO client 的 sprite 形狀：.spr 圖幀（indexed 調色盤 / RGBA）
// + .act 動作（action -> frame -> layer 引用 spr 圖幀）。
// 本檔只解析使用者自己提供的檔案（瀏覽器本機讀，不上傳、
// repo 不附任何 RO 資源）；www client 已接 entity 渲染
// （drawEntitySprite：方向/動作 frame，無資源退色塊）。
// 形狀依公開格式慣例實作，未以真 client 資源驗證（誠實保留）：
//   SPR: "SP" + u16 version + u16 indexedCount
//        (+ u16 rgbaCount，version >= 0x0201)
//        indexed 幀: u16 w,h + (version>=0x0201 ? RLE : raw) 索引
//        RGBA 幀: u16 w,h + w*h*4（上下翻轉儲存）
//        檔尾 256 色調色盤（RGBA x256，index 0 透明）
//   ACT: "AC" + u16 version + u16 actionCount + 10B reserved
//        action: u32 frameCount；frame: 32B reserved + u32 layerCount
//        layer: i32 x,y + u32 sprIndex + u32 mirror
//               (+ u32 color，version>=0x0200)
//               (+ f32 scaleX,scaleY，version>=0x0204；舊版 f32 scale)
//               (+ i32 rotation + u32 sprType，version>=0x0200)
//        frame 尾: u32 eventId（version>=0x0200 時存在，形狀近似）
// RLE 形狀：0x00 後接 count 表示連續 count 個透明像素。
"use strict";
(function (global) {
  function parseSpr(buf) {
    const v = new DataView(buf);
    const magic = String.fromCharCode(v.getUint8(0), v.getUint8(1));
    if (magic !== "SP") throw new Error("不是 SPR 檔案");
    const version = v.getUint16(2, true);
    const indexedCount = v.getUint16(4, true);
    let off = 6, rgbaCount = 0;
    if (version >= 0x0201) { rgbaCount = v.getUint16(off, true); off += 2; }
    const frames = [];
    for (let i = 0; i < indexedCount; i++) {
      const w = v.getUint16(off, true), h = v.getUint16(off + 2, true);
      off += 4;
      const px = new Uint8Array(w * h);
      if (version >= 0x0201) {
        const size = v.getUint16(off, true); off += 2;
        const end = off + size; let n = 0;
        while (off < end && n < px.length) {
          const b = v.getUint8(off++);
          if (b === 0) { const c = v.getUint8(off++); n += c; }
          else px[n++] = b;
        }
        off = end;
      } else {
        px.set(new Uint8Array(buf, off, w * h)); off += w * h;
      }
      frames.push({ w, h, indexed: px });
    }
    for (let i = 0; i < rgbaCount; i++) {
      const w = v.getUint16(off, true), h = v.getUint16(off + 2, true);
      off += 4;
      const raw = new Uint8Array(buf, off, w * h * 4); off += w * h * 4;
      const px = new Uint8ClampedArray(w * h * 4);
      for (let y = 0; y < h; y++) // RGBA 幀上下翻轉儲存
        px.set(raw.subarray((h - 1 - y) * w * 4, (h - y) * w * 4), y * w * 4);
      frames.push({ w, h, rgba: px });
    }
    let palette = null;
    if (buf.byteLength - off >= 1024)
      palette = new Uint8Array(buf, off, 1024);
    return { version, indexedCount, rgbaCount, frames, palette };
  }

  // indexed 幀 + 調色盤 -> RGBA（index 0 透明）。
  function sprFrameRgba(spr, index) {
    const f = spr.frames[index];
    if (!f) return null;
    if (f.rgba) return { w: f.w, h: f.h, rgba: f.rgba };
    const out = new Uint8ClampedArray(f.w * f.h * 4);
    for (let i = 0; i < f.indexed.length; i++) {
      const c = f.indexed[i];
      if (c === 0 || !spr.palette) continue;
      out[i * 4] = spr.palette[c * 4];
      out[i * 4 + 1] = spr.palette[c * 4 + 1];
      out[i * 4 + 2] = spr.palette[c * 4 + 2];
      out[i * 4 + 3] = 255;
    }
    return { w: f.w, h: f.h, rgba: out };
  }

  function parseAct(buf) {
    const v = new DataView(buf);
    const magic = String.fromCharCode(v.getUint8(0), v.getUint8(1));
    if (magic !== "AC") throw new Error("不是 ACT 檔案");
    const version = v.getUint16(2, true);
    const actionCount = v.getUint16(4, true);
    let off = 16; // header 6 + 10 reserved
    const actions = [];
    for (let a = 0; a < actionCount; a++) {
      const frameCount = v.getUint32(off, true); off += 4;
      const frames = [];
      for (let f = 0; f < frameCount; f++) {
        off += 32; // frame reserved（range 形狀）
        const layerCount = v.getUint32(off, true); off += 4;
        const layers = [];
        for (let l = 0; l < layerCount; l++) {
          const layer = {
            x: v.getInt32(off, true), y: v.getInt32(off + 4, true),
            sprIndex: v.getUint32(off + 8, true),
            mirror: v.getUint32(off + 12, true),
            color: 0xffffffff, scaleX: 1, scaleY: 1,
            rotation: 0, sprType: 0,
          };
          off += 16;
          if (version >= 0x0200) {
            layer.color = v.getUint32(off, true); off += 4;
            if (version >= 0x0204) {
              layer.scaleX = v.getFloat32(off, true);
              layer.scaleY = v.getFloat32(off + 4, true); off += 8;
            } else {
              layer.scaleX = layer.scaleY = v.getFloat32(off, true);
              off += 4;
            }
            layer.rotation = v.getInt32(off, true);
            layer.sprType = v.getUint32(off + 4, true); off += 8;
          }
          layers.push(layer);
        }
        let eventId = -1;
        if (version >= 0x0200) { eventId = v.getInt32(off, true); off += 4; }
        frames.push({ layers, eventId });
      }
      actions.push({ frames });
    }
    // 動作延遲表（version>=0x0202，actionCount 個 f32，形狀近似）
    const delays = [];
    if (version >= 0x0202)
      for (let a = 0; a < actionCount && off + 4 <= buf.byteLength; a++) {
        delays.push(v.getFloat32(off, true)); off += 4;
      }
    return { version, actions, delays };
  }

  // 圖幀 canvas 快取（WeakMap 以 spr 物件為鍵）：entity 每幀
  // 重繪不重做 ImageData。無 document（node 測試未 stub）回 null。
  const frameCanvasCache = new WeakMap();
  function sprFrameCanvas(spr, index) {
    if (typeof document === "undefined") return null;
    let cache = frameCanvasCache.get(spr);
    if (!cache) { cache = new Map(); frameCanvasCache.set(spr, cache); }
    if (cache.has(index)) return cache.get(index);
    const img = sprFrameRgba(spr, index);
    if (!img) return null;
    const c = document.createElement("canvas");
    c.width = img.w; c.height = img.h;
    c.getContext("2d").putImageData(
      new ImageData(img.rgba, img.w, img.h), 0, 0);
    const entry = { canvas: c, w: img.w, h: img.h };
    cache.set(index, entry);
    return entry;
  }

  // 把 ACT 指定 action/frame 的 layers 畫到 canvas ctx（cx,cy 為錨點，
  // scale 為整體縮放，預設 1）。回實際畫出的 layer 數。
  function drawActFrame(ctx, spr, act, action, frame, cx, cy, scale) {
    if (!spr || !act || !act.actions.length) return 0;
    const s = scale > 0 ? scale : 1;
    const a = act.actions[action % act.actions.length];
    if (!a || !a.frames.length) return 0;
    const fr = a.frames[frame % a.frames.length];
    let drawn = 0;
    for (const layer of fr.layers) {
      const entry = sprFrameCanvas(spr, layer.sprIndex);
      if (!entry) continue;
      ctx.save();
      ctx.translate(cx + layer.x * s, cy + layer.y * s);
      if (layer.mirror) ctx.scale(-1, 1);
      ctx.scale((layer.scaleX || 1) * s, (layer.scaleY || 1) * s);
      if (layer.rotation) ctx.rotate(layer.rotation * Math.PI / 180);
      ctx.drawImage(entry.canvas, -entry.w / 2, -entry.h / 2);
      ctx.restore();
      drawn++;
    }
    return drawn;
  }

  // ---- entity 渲染（www 地圖實體接真資源）--------------------------
  // RO 方向慣例：0 南、1 西南、2 西、3 西北、4 北、5 東北、
  // 6 東、7 東南（地圖座標 y 向北）。ACT action 以 8 方向一組
  // 排列（idle 0-7、walk 8-15、sit 16-23、attack 24-31、
  // hurt 32-39、die 40-47 為常見玩家形狀；怪形狀組數較少），
  // 資源組數不足時退回 idle 方向組、再不足退回 action 0，
  // 不假設使用者資源一定是完整玩家形狀。
  const MOTION_BASE = { idle: 0, walk: 8, sit: 16, attack: 24,
                        hurt: 32, die: 40 };

  function dirFromDelta(dx, dy) {
    if (!dx && !dy) return 0;
    // 以南（0,-1）為 0、逆時針（南->西南->西->...）每 45 度一格
    const ang = Math.atan2(-dx, -dy); // 南=0、西=pi/2、北=pi、東=-pi/2
    let dir = (Math.round(ang / (Math.PI / 4)) % 8) + 0; // 去 -0
    if (dir < 0) dir += 8;
    return dir;
  }

  function actionIndex(motion, dir, actionCount) {
    if (!actionCount || actionCount < 1) return 0;
    const d = ((dir | 0) % 8 + 8) % 8;
    const base = MOTION_BASE[motion] || 0;
    if (base + d < actionCount) return base + d;
    if (d < actionCount) return d;   // 退回 idle 方向組
    return 0;
  }

  // 依 ACT 延遲表（秒/幀）算目前 frame；無延遲表用 150ms。
  function frameAt(act, action, elapsedMs) {
    if (!act || !act.actions.length) return 0;
    const a = act.actions[action % act.actions.length];
    if (!a || !a.frames.length) return 0;
    const delay = act.delays && act.delays[action] > 0
      ? act.delays[action] * 1000 : 150;
    const t = elapsedMs > 0 ? elapsedMs : 0;
    return Math.floor(t / delay) % a.frames.length;
  }

  // 把一個 entity 以 sprite 畫在 (x,y)（腳底錨點）。
  // opts: { dir, motion, time（ms，動畫時鐘）, scale }
  // 無 spr 回 0（呼叫端退回色塊）；只有 spr 無 act 時畫第 0 幀。
  function drawEntitySprite(ctx, spr, act, x, y, opts) {
    if (!ctx || !spr || !spr.frames.length) return 0;
    const o = opts || {};
    const scale = o.scale > 0 ? o.scale : 1;
    if (act && act.actions.length) {
      const action = actionIndex(o.motion || "idle", o.dir || 0,
                                 act.actions.length);
      const frame = frameAt(act, action, o.time || 0);
      return drawActFrame(ctx, spr, act, action, frame, x, y, scale);
    }
    const entry = sprFrameCanvas(spr, 0);
    if (!entry) return 0;
    ctx.save();
    ctx.translate(x, y);
    ctx.scale(scale, scale);
    ctx.drawImage(entry.canvas, -entry.w / 2, -entry.h);
    ctx.restore();
    return 1;
  }

  const api = { parseSpr, parseAct, sprFrameRgba, drawActFrame,
                drawEntitySprite, dirFromDelta, actionIndex, frameAt,
                MOTION_BASE };
  if (typeof module !== "undefined") module.exports = api;
  global.NeolithSpr = api;
})(typeof window !== "undefined" ? window : globalThis);
