(function () {
  "use strict";

  // ------------------------------------------------------------------
  // 1. Offline ISO/IEC 18004 QR Code SVG Generator (Versions 1..8, EC-L)
  // ------------------------------------------------------------------
  const EXP = new Uint8Array(512);
  const LOG = new Uint8Array(256);
  (function initGf() {
    let x = 1;
    for (let i = 0; i < 255; i++) {
      EXP[i] = x;
      LOG[x] = i;
      x <<= 1;
      if (x & 0x100) x ^= 0x11d;
    }
    for (let i = 255; i < 512; i++) EXP[i] = EXP[i - 255];
  })();

  function gfMul(a, b) {
    if (a === 0 || b === 0) return 0;
    return EXP[LOG[a] + LOG[b]];
  }

  function rsGenPoly(deg) {
    let p = [1];
    for (let i = 0; i < deg; i++) {
      const next = new Array(p.length + 1).fill(0);
      const factor = EXP[i];
      for (let j = 0; j < p.length; j++) {
        next[j] ^= p[j];
        next[j + 1] ^= gfMul(p[j], factor);
      }
      p = next;
    }
    return p;
  }

  function rsRemainder(data, ecLen) {
    const gen = rsGenPoly(ecLen);
    const res = data.slice().concat(new Array(ecLen).fill(0));
    for (let i = 0; i < data.length; i++) {
      const coef = res[i];
      if (coef !== 0) {
        for (let j = 1; j < gen.length; j++) {
          res[i + j] ^= gfMul(gen[j], coef);
        }
      }
    }
    return res.slice(data.length);
  }

  // Versions 1..8 EC Level L: [totalDataCodewords, blocksCount, ecPerBlock, alignCoords]
  const QR_VER = [
    null,
    { data: 19,  blocks: 1, ec: 7,  align: [] },
    { data: 34,  blocks: 1, ec: 10, align: [6, 18] },
    { data: 55,  blocks: 1, ec: 15, align: [6, 22] },
    { data: 80,  blocks: 1, ec: 20, align: [6, 26] },
    { data: 108, blocks: 1, ec: 26, align: [6, 30] },
    { data: 136, blocks: 2, ec: 18, align: [6, 34] },
    { data: 156, blocks: 2, ec: 20, align: [6, 22, 38] },
    { data: 194, blocks: 2, ec: 24, align: [6, 24, 42] }
  ];

  function encodeQrMatrix(text) {
    const bytes = new TextEncoder().encode(String(text || "TaraQuiz"));
    let ver = 1;
    while (ver < QR_VER.length && bytes.length + 2 > QR_VER[ver].data) ver++;
    if (ver >= QR_VER.length) ver = QR_VER.length - 1;
    const spec = QR_VER[ver];
    const maxPayload = Math.min(bytes.length, spec.data - 2);

    const bits = [];
    const pushBits = (val, len) => {
      for (let i = len - 1; i >= 0; i--) bits.push((val >>> i) & 1);
    };

    pushBits(0b0100, 4); // Byte mode
    pushBits(maxPayload, 8);
    for (let i = 0; i < maxPayload; i++) pushBits(bytes[i], 8);
    const totalBits = spec.data * 8;
    for (let i = 0; i < 4 && bits.length < totalBits; i++) bits.push(0);
    while (bits.length % 8 !== 0) bits.push(0);
    let padByte = 0xec;
    while (bits.length < totalBits) {
      pushBits(padByte, 8);
      padByte = padByte === 0xec ? 0x11 : 0xec;
    }

    const dataBytes = [];
    for (let i = 0; i < bits.length; i += 8) {
      let b = 0;
      for (let k = 0; k < 8; k++) b = (b << 1) | bits[i + k];
      dataBytes.push(b);
    }

    // Split into blocks
    const blocksData = [];
    const blocksEc = [];
    const baseLen = Math.floor(spec.data / spec.blocks);
    const extra = spec.data % spec.blocks;
    let offset = 0;
    for (let b = 0; b < spec.blocks; b++) {
      const len = baseLen + (b >= spec.blocks - extra ? 1 : 0);
      const slice = dataBytes.slice(offset, offset + len);
      offset += len;
      blocksData.push(slice);
      blocksEc.push(rsRemainder(slice, spec.ec));
    }

    const interleaved = [];
    const maxD = baseLen + (extra > 0 ? 1 : 0);
    for (let i = 0; i < maxD; i++) {
      for (let b = 0; b < spec.blocks; b++) {
        if (i < blocksData[b].length) interleaved.push(blocksData[b][i]);
      }
    }
    for (let i = 0; i < spec.ec; i++) {
      for (let b = 0; b < spec.blocks; b++) interleaved.push(blocksEc[b][i]);
    }

    const size = ver * 4 + 17;
    const mod = Array.from({ length: size }, () => new Int8Array(size));
    const func = Array.from({ length: size }, () => new Uint8Array(size));

    const setFunc = (r, c, v) => {
      if (r < 0 || c < 0 || r >= size || c >= size) return;
      mod[r][c] = v ? 1 : 0;
      func[r][c] = 1;
    };

    const drawFinder = (top, left) => {
      for (let dr = -1; dr <= 7; dr++) {
        for (let dc = -1; dc <= 7; dc++) {
          const r = top + dr, c = left + dc;
          if (r < 0 || c < 0 || r >= size || c >= size) continue;
          const inBox = dr >= 0 && dr <= 6 && dc >= 0 && dc <= 6;
          const isDark = inBox && (
            dr === 0 || dr === 6 || dc === 0 || dc === 6 ||
            (dr >= 2 && dr <= 4 && dc >= 2 && dc <= 4)
          );
          setFunc(r, c, isDark);
        }
      }
    };

    drawFinder(0, 0);
    drawFinder(0, size - 7);
    drawFinder(size - 7, 0);

    // Timing patterns
    for (let i = 8; i < size - 8; i++) {
      setFunc(6, i, i % 2 === 0);
      setFunc(i, 6, i % 2 === 0);
    }

    // Alignment patterns
    const coords = spec.align;
    for (let i = 0; i < coords.length; i++) {
      for (let j = 0; j < coords.length; j++) {
        const cr = coords[i], cc = coords[j];
        if (func[cr][cc]) continue;
        for (let dr = -2; dr <= 2; dr++) {
          for (let dc = -2; dc <= 2; dc++) {
            const dark = Math.max(Math.abs(dr), Math.abs(dc)) !== 1;
            setFunc(cr + dr, cc + dc, dark);
          }
        }
      }
    }

    // Dark module + reserve format areas
    setFunc(4 * ver + 9, 8, true);
    for (let i = 0; i < 9; i++) {
      if (!func[8][i]) func[8][i] = 1;
      if (!func[i][8]) func[i][8] = 1;
    }
    for (let i = 0; i < 8; i++) {
      if (!func[8][size - 1 - i]) func[8][size - 1 - i] = 1;
      if (!func[size - 1 - i][8]) func[size - 1 - i][8] = 1;
    }
    if (ver >= 7) {
      for (let i = 0; i < 6; i++) {
        for (let j = 0; j < 3; j++) {
          func[i][size - 11 + j] = 1;
          func[size - 11 + j][i] = 1;
        }
      }
    }

    // Place codeword bits in zigzag
    const codeBits = [];
    for (let i = 0; i < interleaved.length; i++) {
      const byteVal = interleaved[i];
      for (let b = 7; b >= 0; b--) codeBits.push((byteVal >>> b) & 1);
    }

    let bitIdx = 0;
    let upward = true;
    for (let right = size - 1; right >= 1; right -= 2) {
      if (right === 6) right = 5;
      for (let step = 0; step < size; step++) {
        const r = upward ? (size - 1 - step) : step;
        for (let k = 0; k < 2; k++) {
          const c = right - k;
          if (!func[r][c]) {
            mod[r][c] = bitIdx < codeBits.length ? codeBits[bitIdx++] : 0;
          }
        }
      }
      upward = !upward;
    }

    const maskFn = (m, r, c) => {
      switch (m) {
        case 0: return (r + c) % 2 === 0;
        case 1: return r % 2 === 0;
        case 2: return c % 3 === 0;
        case 3: return (r + c) % 3 === 0;
        case 4: return (Math.floor(r / 2) + Math.floor(c / 3)) % 2 === 0;
        case 5: return ((r * c) % 2 + (r * c) % 3) === 0;
        case 6: return (((r * c) % 2 + (r * c) % 3) % 2) === 0;
        default: return (((r + c) % 2 + (r * c) % 3) % 2) === 0;
      }
    };

    const writeFormat = (grid, mask) => {
      // EC Level L = 01
      const raw = (0b01 << 3) | mask;
      let rem = raw << 10;
      const poly = 0b10100110111;
      for (let i = 14; i >= 10; i--) {
        if ((rem >>> i) & 1) rem ^= poly << (i - 10);
      }
      const fmt = ((raw << 10) | rem) ^ 0b101010000010010;
      for (let i = 0; i < 6; i++) {
        const bit = (fmt >>> i) & 1;
        grid[8][i] = bit;
        grid[size - 1 - i][8] = bit;
      }
      grid[8][7] = (fmt >>> 6) & 1;
      grid[size - 7][8] = (fmt >>> 6) & 1;
      grid[8][8] = (fmt >>> 7) & 1;
      grid[8][size - 8] = (fmt >>> 7) & 1;
      grid[7][8] = (fmt >>> 8) & 1;
      grid[8][size - 7] = (fmt >>> 8) & 1;
      for (let i = 9; i < 15; i++) {
        const bit = (fmt >>> i) & 1;
        grid[14 - i][8] = bit;
        grid[8][size - 15 + i] = bit;
      }
    };

    const writeVersion = (grid) => {
      if (ver < 7) return;
      let rem = ver << 12;
      const poly = 0b1111100100101;
      for (let i = 17; i >= 12; i--) {
        if ((rem >>> i) & 1) rem ^= poly << (i - 12);
      }
      const vbits = (ver << 12) | rem;
      for (let i = 0; i < 18; i++) {
        const bit = (vbits >>> i) & 1;
        const a = Math.floor(i / 3), b = size - 11 + (i % 3);
        grid[a][b] = bit;
        grid[b][a] = bit;
      }
    };

    let bestMask = 0;
    let bestScore = Infinity;
    let bestGrid = null;

    for (let m = 0; m < 8; m++) {
      const g = mod.map((row, r) => row.map((v, c) => func[r][c] ? v : (v ^ (maskFn(m, r, c) ? 1 : 0))));
      writeFormat(g, m);
      writeVersion(g);
      let score = 0;
      for (let r = 0; r < size; r++) {
        let run = 1;
        for (let c = 1; c < size; c++) {
          if (g[r][c] === g[r][c - 1]) run++;
          else { if (run >= 5) score += run - 2; run = 1; }
        }
        if (run >= 5) score += run - 2;
      }
      for (let c = 0; c < size; c++) {
        let run = 1;
        for (let r = 1; r < size; r++) {
          if (g[r][c] === g[r - 1][c]) run++;
          else { if (run >= 5) score += run - 2; run = 1; }
        }
        if (run >= 5) score += run - 2;
      }
      for (let r = 0; r < size - 1; r++) {
        for (let c = 0; c < size - 1; c++) {
          const s = g[r][c] + g[r + 1][c] + g[r][c + 1] + g[r + 1][c + 1];
          if (s === 0 || s === 4) score += 3;
        }
      }
      if (score < bestScore) { bestScore = score; bestMask = m; bestGrid = g; }
    }

    return { grid: bestGrid, size };
  }

  window.tqRenderQrSvg = function (containerId, text) {
    try {
      const host = document.getElementById(containerId);
      if (!host) return false;
      const { grid, size } = encodeQrMatrix(text);
      const qz = 2;
      const vb = size + qz * 2;
      let d = "";
      for (let r = 0; r < size; r++) {
        for (let c = 0; c < size; c++) {
          if (grid[r][c]) {
            d += "M" + (c + qz) + "," + (r + qz) + "h1v1h-1z";
          }
        }
      }
      host.innerHTML =
        '<svg viewBox="0 0 ' + vb + ' ' + vb + '" width="100%" height="100%" shape-rendering="crispEdges" role="img" aria-label="Room QR Code">' +
        '<rect width="' + vb + '" height="' + vb + '" rx="2" fill="#ffffff"/>' +
        '<path d="' + d + '" fill="#0D1117"/>' +
        '</svg>';
      return true;
    } catch (_) {
      return false;
    }
  };

  // ------------------------------------------------------------------
  // 2. Clipboard helper
  // ------------------------------------------------------------------
  window.tqCopyText = async function (text) {
    try {
      if (navigator.clipboard && navigator.clipboard.writeText) {
        await navigator.clipboard.writeText(text);
        return true;
      }
    } catch (_) {}
    try {
      const ta = document.createElement("textarea");
      ta.value = text;
      ta.style.position = "fixed";
      ta.style.opacity = "0";
      document.body.appendChild(ta);
      ta.focus();
      ta.select();
      const ok = document.execCommand("copy");
      document.body.removeChild(ta);
      return !!ok;
    } catch (_) {
      return false;
    }
  };

  // ------------------------------------------------------------------
  // 3. Lightweight WebAudio Duel Sound FX (no external MP3s needed)
  // ------------------------------------------------------------------
  let audioCtx = null;
  function getCtx() {
    if (!audioCtx) {
      const Ctx = window.AudioContext || window.webkitAudioContext;
      if (Ctx) audioCtx = new Ctx();
    }
    if (audioCtx && audioCtx.state === "suspended") {
      audioCtx.resume().catch(function () {});
    }
    return audioCtx;
  }

  function tone(freq, dur, type, vol, delay) {
    const ctx = getCtx();
    if (!ctx) return;
    const now = ctx.currentTime + (delay || 0);
    const osc = ctx.createOscillator();
    const gain = ctx.createGain();
    osc.type = type || "sine";
    osc.frequency.setValueAtTime(freq, now);
    gain.gain.setValueAtTime(0.0001, now);
    gain.gain.exponentialRampToValueAtTime(vol || 0.08, now + 0.015);
    gain.gain.exponentialRampToValueAtTime(0.0001, now + dur);
    osc.connect(gain);
    gain.connect(ctx.destination);
    osc.start(now);
    osc.stop(now + dur + 0.02);
  }

  window.tqDuelSfx = function (kind, enabled) {
    if (enabled === false) return;
    try {
      switch (kind) {
        case "tick":
          tone(680, 0.06, "triangle", 0.04, 0);
          break;
        case "buzz":
          tone(520, 0.09, "sawtooth", 0.07, 0);
          tone(780, 0.14, "triangle", 0.08, 0.06);
          break;
        case "correct":
          tone(587.3, 0.11, "triangle", 0.08, 0);
          tone(880, 0.18, "triangle", 0.09, 0.08);
          break;
        case "wrong":
          tone(240, 0.14, "sawtooth", 0.06, 0);
          tone(185, 0.2, "sawtooth", 0.06, 0.1);
          break;
        case "emote":
          tone(740, 0.07, "sine", 0.05, 0);
          tone(980, 0.09, "sine", 0.05, 0.04);
          break;
        case "start":
          tone(440, 0.1, "triangle", 0.07, 0);
          tone(554.4, 0.1, "triangle", 0.07, 0.09);
          tone(659.3, 0.18, "triangle", 0.08, 0.18);
          break;
        case "victory":
          tone(523.3, 0.11, "triangle", 0.08, 0);
          tone(659.3, 0.11, "triangle", 0.08, 0.1);
          tone(784, 0.13, "triangle", 0.08, 0.2);
          tone(1046.5, 0.28, "triangle", 0.09, 0.31);
          break;
      }
    } catch (_) {}
  };

  // ------------------------------------------------------------------
  // 4. Keyboard shortcuts (1-4 / A-D to answer, Space to buzz)
  // ------------------------------------------------------------------
  let keyHandler = null;
  window.tqBindDuelKeys = function (dotNetRef) {
    window.tqUnbindDuelKeys();
    keyHandler = function (e) {
      if (!e || e.metaKey || e.ctrlKey || e.altKey) return;
      const tag = (e.target && e.target.tagName) ? e.target.tagName.toUpperCase() : "";
      if (tag === "INPUT" || tag === "TEXTAREA" || tag === "SELECT" || (e.target && e.target.isContentEditable)) return;
      const k = (e.key || "").toLowerCase();
      let idx = -1;
      if (k === "1" || k === "a") idx = 0;
      else if (k === "2" || k === "b") idx = 1;
      else if (k === "3" || k === "c") idx = 2;
      else if (k === "4" || k === "d") idx = 3;
      else if (k === " " || k === "enter") idx = 99;
      if (idx >= 0) {
        if (idx === 99) e.preventDefault();
        dotNetRef.invokeMethodAsync("OnDuelHotKeyAsync", idx).catch(function () {});
      }
    };
    window.addEventListener("keydown", keyHandler);
  };

  window.tqUnbindDuelKeys = function () {
    if (keyHandler) {
      window.removeEventListener("keydown", keyHandler);
      keyHandler = null;
    }
  };
})();
