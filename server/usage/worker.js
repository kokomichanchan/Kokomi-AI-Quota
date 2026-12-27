// 后台线程:增量扫描各家工具写在本机的会话记录,提取 token 数(只读,不保存任何对话内容)
import fs from 'node:fs';
import path from 'node:path';
import zlib from 'node:zlib';
import { DatabaseSync } from 'node:sqlite';
import { workerData, parentPort } from 'node:worker_threads';
import { openDb, USAGE_UPSERT } from '../store.js';
import { syncUsage } from './sync.js';

const db = openDb(workerData.dbPath);

const upsert = db.prepare(USAGE_UPSERT);
const getFile = db.prepare('SELECT size, mtime, offset, state FROM files WHERE path=?');
const setFile = db.prepare('INSERT INTO files VALUES(?,?,?,?,?) ON CONFLICT(path) DO UPDATE SET size=excluded.size, mtime=excluded.mtime, offset=excluded.offset, state=excluded.state');

const n = (v) => (Number.isFinite(Number(v)) ? Number(v) : 0);
// 不到 0.2 秒或超过半小时的多半是时间戳对错了行,不算
const elapsed = (from, to, min = 200) => (from && to - from >= min && to - from <= 30 * 60e3 ? Math.round(to - from) : 0);
function record(src, key, ts, model, project, session, u) {
  if (!ts || !(u.input || u.cacheWrite || u.cacheRead || u.output)) return;
  upsert.run(key, src.source, src.accountId, Math.round(ts), model || 'unknown', project || '', session || '',
    n(u.input), n(u.cacheWrite), n(u.cacheWrite1h), n(u.cacheRead), n(u.output), n(u.reasoning), u.fast ? 1 : 0,
    Math.round(n(u.ms)), Math.round(n(u.ttft)), '');
}

function walk(dir, test, out = []) {
  let entries;
  try { entries = fs.readdirSync(dir, { withFileTypes: true }); } catch { return out; }
  for (const e of entries) {
    const p = path.join(dir, e.name);
    if (e.isDirectory()) walk(p, test, out);
    else if (test(e.name)) out.push(p);
  }
  return out;
}

/** 从 offset 起逐行读,返回最后一个完整行之后的字节位置 */
function readLines(file, offset, onLine) {
  const fd = fs.openSync(file, 'r');
  try {
    const chunk = Buffer.allocUnsafe(1 << 20);
    let carry = [];
    let pos = offset;
    let consumed = offset;
    for (;;) {
      const got = fs.readSync(fd, chunk, 0, chunk.length, pos);
      if (!got) break;
      pos += got;
      let start = 0;
      let nl;
      while ((nl = chunk.indexOf(10, start)) >= 0 && nl < got) {
        const piece = chunk.subarray(start, nl);
        const line = carry.length ? Buffer.concat([...carry, piece]) : piece;
        carry = [];
        consumed += line.length + 1;
        onLine(line);
        start = nl + 1;
      }
      if (start < got) carry.push(Buffer.from(chunk.subarray(start, got)));
    }
    return consumed;
  } finally {
    fs.closeSync(fd);
  }
}

const projectName = (cwd) => {
  if (!cwd) return '';
  if (/[\\/]scratch-workspaces[\\/]|[\\/]scratch-\d{4}-\d{2}-\d{2}/i.test(cwd)) return '临时会话';
  return String(cwd).replace(/[\\/]+$/, '').replace(/[\\/]\.claude[\\/]worktrees[\\/].*$/, '').split(/[\\/]/).pop();
};

// ---------- Claude Code ----------
const HAS_USAGE = Buffer.from('"usage"');
const HAS_ASSISTANT = Buffer.from('"type":"assistant"');
// 触发一次请求的行:用户输入、工具结果、附件。记下它们的时间,用来算耗时
const CLAUDE_INPUTS = [Buffer.from('"type":"user"'), Buffer.from('"type":"attachment"')];
const CLAUDE_VERSION = 2; // 解析规则变了就加一,旧文件会重读一遍

function claudeLine(src, line, state) {
  const reply = line.indexOf(HAS_ASSISTANT) >= 0;
  if (!reply && !CLAUDE_INPUTS.some((m) => line.indexOf(m) >= 0)) return;
  if (reply && line.indexOf(HAS_USAGE) < 0) return;
  let j;
  try { j = JSON.parse(line.toString('utf8')); } catch { return; }
  if (j.type === 'user' || j.type === 'attachment') {
    state.input = Date.parse(j.timestamp) || state.input;
    return;
  }
  const m = j.message;
  const u = m?.usage;
  if (j.type !== 'assistant' || !u || m.model === '<synthetic>') return;
  let input = n(u.input_tokens);
  let output = n(u.output_tokens);
  let cacheRead = n(u.cache_read_input_tokens);
  let cacheWrite = n(u.cache_creation_input_tokens);
  let cacheWrite1h = n(u.cache_creation?.ephemeral_1h_input_tokens);
  if (!input && !output && !cacheRead && !cacheWrite && u.iterations?.length) {
    for (const it of u.iterations) {
      input += n(it.input_tokens);
      output += n(it.output_tokens);
      cacheRead += n(it.cache_read_input_tokens);
      cacheWrite += n(it.cache_creation_input_tokens);
    }
    cacheWrite1h = Math.min(cacheWrite, cacheWrite1h);
  }
  const key = m.id ? `claude:${m.id}:${j.requestId || ''}` : `claude:${j.uuid}`;
  const ts = Date.parse(j.timestamp);
  // 一个回复分好几行写,中间可能夹着工具结果:起点按这个回复第一次出现时算
  if (state.req !== key) { state.req = key; state.from = state.input || 0; }
  record(src, key, ts, m.model, projectName(j.cwd), j.sessionId, {
    input, output, cacheRead, cacheWrite, cacheWrite1h,
    reasoning: u.output_tokens_details?.thinking_tokens, fast: u.speed === 'fast', ms: elapsed(state.from, ts),
  });
}

// ---------- Codex ----------
const CODEX_RECORD = Buffer.from('"type":"token_usage_record"');
const CODEX_VERSION = 3; // 解析规则变了就加一,旧文件会重读一遍
const CODEX_MARKS = [CODEX_RECORD, ...['"token_count"', '"turn_context"', '"session_meta"', '"thread_settings_applied"', '"task_complete"'].map((s) => Buffer.from(s))];
// 这些行出现说明下一个请求可以发出了;每行开头就是时间,不必整行解析(工具输出可能很大)
const CODEX_INPUTS = ['_call_output"', '"role":"user"', '"type":"task_started"'].map((s) => Buffer.from(s));
const CODEX_STAMP = Buffer.from('{"timestamp":"');
const setTtft = db.prepare('UPDATE usage SET ttft=? WHERE key=?');

// Codex 的 input 含缓存,拆开后和其他来源口径一致
function codexUsage(u) {
  const cached = n(u.cached_input_tokens);
  const written = n(u.cache_write_input_tokens);
  return {
    input: Math.max(0, n(u.input_tokens) - cached - written), cacheRead: cached, cacheWrite: written,
    output: u.output_tokens, reasoning: u.reasoning_output_tokens,
  };
}

function codexLine(src, line, state) {
  if (CODEX_INPUTS.some((m) => line.indexOf(m) >= 0) && line.subarray(0, CODEX_STAMP.length).equals(CODEX_STAMP)) {
    state.sent = Date.parse(line.toString('latin1', CODEX_STAMP.length, line.indexOf(34, CODEX_STAMP.length))) || 0;
  }
  if (!CODEX_MARKS.some((m) => line.indexOf(m) >= 0)) return;
  let j;
  try { j = JSON.parse(line.toString('utf8')); } catch { return; }
  const p = j.payload || {};
  if (j.type === 'session_meta') {
    state.session ||= p.id;
    state.cwd ||= p.cwd;
  } else if (j.type === 'turn_context') {
    if (p.model) state.model = p.model;
    if (p.cwd) state.cwd = p.cwd;
  } else if (j.type === 'event_msg' && p.type === 'thread_settings_applied') {
    state.fast = ['priority', 'ultrafast'].includes(p.thread_settings?.service_tier);
  } else if (j.type === 'token_usage_record' && p.usage) {
    // 新版日志:每个请求一条、带编号,压缩上下文这类 token_count 里没有的请求也在;复制出来的历史按编号自然去重
    state.records = true;
    const key = `codex:resp:${p.response_id || `${state.session}:${j.timestamp}`}`;
    const ts = Date.parse(j.timestamp);
    record(src, key, ts, state.model, projectName(state.cwd), state.session,
      { ...codexUsage(p.usage), fast: state.fast, ms: elapsed(state.sent, ts) });
    state.sent = 0;
    // 首字延迟按轮记,算到这一轮的第一个请求上
    if (p.turn_id && state.turn !== p.turn_id) { state.turn = p.turn_id; state.turnKey = key; }
  } else if (j.type === 'event_msg' && p.type === 'task_complete') {
    if (p.time_to_first_token_ms > 0 && state.turn === p.turn_id) setTtft.run(Math.round(p.time_to_first_token_ms), state.turnKey);
  } else if (!state.records && j.type === 'event_msg' && p.type === 'token_count' && p.info) {
    // 只有旧格式记录的日志才用它
    const total = p.info.total_token_usage;
    const last = p.info.last_token_usage;
    if (!total || !last || total.total_tokens === state.total) return;
    state.total = total.total_tokens;
    const ts = Date.parse(j.timestamp);
    record(src, `codex:${state.session}:${total.total_tokens}:${last.total_tokens}`, ts,
      state.model, projectName(state.cwd), state.session, { ...codexUsage(last), fast: state.fast, ms: elapsed(state.sent, ts) });
    state.sent = 0;
  }
}

function fileContains(file, marker) {
  const fd = fs.openSync(file, 'r');
  try {
    const chunk = Buffer.allocUnsafe(1 << 20);
    let keep = 0;
    for (;;) {
      const got = fs.readSync(fd, chunk, keep, chunk.length - keep, null);
      if (!got) return false;
      const size = keep + got;
      if (chunk.subarray(0, size).includes(marker)) return true;
      keep = Math.min(size, marker.length - 1); // 标记可能跨两块
      chunk.copy(chunk, 0, size - keep, size);
    }
  } finally {
    fs.closeSync(fd);
  }
}

/** recordMark:文件里只要出现它,state.records 就置位(要在逐行处理之前知道) */
function scanJsonl(src, file, stat, handleLine, recordMark, version) {
  const prev = getFile.get(file);
  const mtime = Math.round(stat.mtimeMs);
  const saved = JSON.parse(prev?.state || '{}');
  const current = !version || saved.v === version;
  if (prev && current && prev.size === stat.size && prev.mtime === mtime) return;
  const compressed = file.endsWith('.zst');
  let offset = 0;
  let state = {};
  if (prev && current && !compressed && stat.size >= prev.offset) {
    offset = prev.offset;
    state = saved;
  }
  if (version) state.v = version;
  db.exec('BEGIN');
  try {
    let end = stat.size;
    if (compressed) {
      const data = zlib.zstdDecompressSync(fs.readFileSync(file));
      if (recordMark && data.includes(recordMark)) state.records = true;
      let start = 0;
      let nl;
      while (start < data.length) {
        nl = data.indexOf(10, start);
        if (nl < 0) nl = data.length;
        handleLine(src, data.subarray(start, nl), state);
        start = nl + 1;
      }
    } else {
      if (recordMark && !state.records && fileContains(file, recordMark)) state.records = true;
      end = readLines(file, offset, (line) => handleLine(src, line, state));
    }
    setFile.run(file, stat.size, mtime, end, JSON.stringify(state));
    db.exec('COMMIT');
  } catch (e) {
    db.exec('ROLLBACK');
    throw e;
  }
}

// ---------- Antigravity(protobuf) ----------
function protobuf(buf) {
  const out = [];
  let i = 0;
  const varint = () => {
    let r = 0;
    let mul = 1;
    for (;;) {
      if (i >= buf.length) throw new Error('eof');
      const b = buf[i++];
      r += (b & 0x7f) * mul;
      if (!(b & 0x80)) return r;
      mul *= 128;
    }
  };
  while (i < buf.length) {
    const key = varint();
    const field = Math.floor(key / 8);
    const wire = key % 8;
    let value;
    if (wire === 0) value = varint();
    else if (wire === 2) { const len = varint(); value = buf.subarray(i, i + len); i += len; }
    else if (wire === 1) { i += 8; }
    else if (wire === 5) { i += 4; }
    else throw new Error('wire');
    out.push([field, value]);
  }
  return out;
}
const field = (msg, f) => msg.find((x) => x[0] === f)?.[1];
const sub = (msg, f) => { const v = field(msg, f); return v ? protobuf(v) : null; };
const subs = (msg, f) => msg.filter((x) => x[0] === f && typeof x[1] === 'object')
  .flatMap((x) => { try { return [protobuf(x[1])]; } catch { return []; } });
const text = (msg, f) => { const v = field(msg, f); return v ? Buffer.from(v).toString('utf8') : ''; };

// 一个请求的用量可能记在 gen_metadata、步骤、以及它们的重试列表里,靠用量块自带的编号认出是同一个
const AG_VERSION = '3';
const ID_RANK = { 11: 0, 12: 1, 7: 2, 0: 3 };

function agUsage(u) {
  const num = (f) => n(field(u, f));
  const ids = [11, 12, 7].filter((f) => typeof field(u, f) === 'object').map((f) => `${f}:${text(u, f)}`);
  return {
    ids, modelId: num(1), input: num(2), output: Math.max(num(3), num(9) + num(10)),
    cacheWrite: num(4), cacheRead: num(5), reasoning: num(9),
  };
}

const TOKEN_KEYS = ['input', 'output', 'cacheWrite', 'cacheRead', 'reasoning', 'ms'];

function mergeBlocks(blocks) {
  const parent = new Map();
  const find = (x) => { while (parent.has(x)) x = parent.get(x); return x; };
  for (const b of blocks) {
    for (const id of b.ids.slice(1)) {
      const a = find(b.ids[0]);
      const c = find(id);
      if (a !== c) parent.set(c, a);
    }
  }
  const groups = new Map();
  for (const b of blocks) {
    const root = find(b.ids[0]);
    const g = groups.get(root);
    if (!g) { groups.set(root, { ...b, ids: [...b.ids] }); continue; }
    for (const k of TOKEN_KEYS) g[k] = Math.max(g[k], b[k]);
    g.ids.push(...b.ids);
    if (b.main && !g.main) Object.assign(g, { main: true, ts: b.ts, model: b.model });
  }
  return [...groups.values()];
}

function scanAntigravity(src, file) {
  let stat;
  try { stat = fs.statSync(file); } catch { return; }
  let size = stat.size;
  let mtime = stat.mtimeMs;
  try { const w = fs.statSync(file + '-wal'); size += w.size; mtime = Math.max(mtime, w.mtimeMs); } catch {}
  mtime = Math.round(mtime);
  const prev = getFile.get(file);
  if (prev && prev.size === size && prev.mtime === mtime && prev.state === AG_VERSION) return;
  const conv = new DatabaseSync(file, { readOnly: true });
  try {
    conv.exec('PRAGMA busy_timeout=3000');
    let project = '';
    try {
      const blob = conv.prepare('SELECT data FROM trajectory_metadata_blob LIMIT 1').get()?.data;
      const uri = blob && /file:\/\/\/[^\x00-\x1f"]+/.exec(Buffer.from(blob).toString('utf8'));
      if (uri) project = projectName(decodeURIComponent(uri[0].slice(8)));
    } catch {}
    const stepTime = conv.prepare('SELECT metadata FROM steps WHERE idx<=? ORDER BY idx DESC LIMIT 4');
    const stampOf = (meta) => {
      const ts = meta && sub(meta, 1);
      return ts && field(ts, 1) > 1.6e9 ? field(ts, 1) * 1000 : 0;
    };
    const timeOf = (idx) => {
      for (const row of stepTime.all(idx)) {
        try { const ts = stampOf(protobuf(row.metadata)); if (ts) return ts; } catch {}
      }
      return stat.mtimeMs;
    };
    const session = path.basename(file, '.db');
    const blocks = [];
    const models = new Map(); // 模型编号 → 名字(步骤里只记编号)
    let lastModel = '';
    const add = (msg, ts, model, main = false, ms = 0) => {
      if (!msg) return;
      const u = agUsage(msg);
      if (!(u.input || u.output || u.cacheWrite || u.cacheRead)) return;
      if (!u.ids.length) u.ids = [`0:${session}:${blocks.length}`];
      blocks.push({ ...u, ts, model, main, ms });
    };
    for (const row of conv.prepare('SELECT idx, data FROM gen_metadata ORDER BY idx').iterate()) {
      try {
        const gen = sub(protobuf(row.data), 1);
        if (!gen) continue;
        let step = 1e9;
        for (const kv of subs(gen, 20)) if (text(kv, 1) === 'last_step_index') step = Number(text(kv, 2));
        const usage = sub(gen, 4);
        const model = text(gen, 19);
        if (model) {
          lastModel = model;
          if (usage) models.set(n(field(usage, 1)), model);
        }
        const ts = timeOf(step);
        add(usage, ts, model, true);
        for (const retry of subs(gen, 17)) for (const u of subs(retry, 2)) add(u, ts, model);
      } catch {}
    }
    for (const row of conv.prepare('SELECT idx, metadata FROM steps WHERE metadata IS NOT NULL ORDER BY idx').iterate()) {
      try {
        const meta = protobuf(row.metadata);
        const ts = stampOf(meta) || timeOf(row.idx);
        // 步骤的创建时间(1)到完成时间(8)
        const at = (f) => { const t = sub(meta, f); return t && field(t, 1) > 1.6e9 ? field(t, 1) * 1000 + n(field(t, 2)) / 1e6 : 0; };
        add(sub(meta, 9), ts, '', false, elapsed(at(1), at(8)));
        for (const retry of subs(meta, 28)) for (const u of subs(retry, 2)) add(u, ts, '');
      } catch {}
    }
    db.exec('BEGIN');
    try {
      // 旧版按行号记的记录换成按请求编号记
      db.prepare("DELETE FROM usage WHERE source='antigravity' AND session=? AND key NOT LIKE 'ag:id:%'").run(session);
      for (const g of mergeBlocks(blocks)) {
        const rank = (id) => ID_RANK[id.slice(0, id.indexOf(':'))];
        const id = g.ids.sort((a, b) => rank(a) - rank(b) || a.localeCompare(b))[0];
        record(src, `ag:id:${id}`, g.ts, g.model || models.get(g.modelId) || lastModel, project, session, g);
      }
      setFile.run(file, size, mtime, 0, AG_VERSION);
      db.exec('COMMIT');
    } catch (e) {
      db.exec('ROLLBACK');
      throw e;
    }
  } finally {
    conv.close();
  }
}

// ---------- 整个文件重读的格式(压缩过,或会原地改写) ----------
function scanWhole(file, version, read) {
  const stat = fs.statSync(file);
  const mtime = Math.round(stat.mtimeMs);
  const prev = getFile.get(file);
  if (prev && prev.size === stat.size && prev.mtime === mtime && prev.state === version) return;
  db.exec('BEGIN');
  try {
    read(fs.readFileSync(file));
    setFile.run(file, stat.size, mtime, 0, version);
    db.exec('COMMIT');
  } catch (e) {
    db.exec('ROLLBACK');
    throw e;
  }
}

function* jsonLines(buf) {
  for (let start = 0, nl; start < buf.length; start = nl + 1) {
    nl = buf.indexOf(10, start);
    if (nl < 0) nl = buf.length;
    if (nl === start) continue;
    try { yield JSON.parse(buf.toString('utf8', start, nl)); } catch {}
  }
}

// ---------- DeepSeek Harness(dsh) ----------
function scanDsh(src, file) {
  scanWhole(file, '1', (raw) => {
    let session = '';
    let project = '';
    let started = 0;
    for (const e of jsonLines(file.endsWith('.zstd') ? zlib.zstdDecompressSync(raw) : raw)) {
      const d = e.data || {};
      if (e.type === 'session') {
        session = e.id;
        project = projectName(e.cwd);
      } else if (e.type === 'step/start') {
        started = e.time;
      } else if ((e.type === 'assistant/message' || e.type === 'compaction/summary') && d.usage) {
        const u = d.usage;
        const reply = e.type === 'assistant/message';
        const from = d.message?.source || {};
        let model = from.model || d.model;
        if (/ollama/i.test(from.provider || '')) model = `ollama/${model}`; // 本机模型,不算钱
        const first = d.stream?.[0];
        // 消息编号在分叉出来的会话里不变,按它去重
        record(src, reply && d.message?.id ? `dsh:${d.message.id}` : `dsh:${e.time}:${u.inputTokens}:${u.outputTokens}`,
          e.time, model, project, session, {
            input: u.inputTokens, output: u.outputTokens, cacheRead: u.cacheReadTokens, cacheWrite: u.cacheWriteTokens,
            ms: reply ? elapsed(started, e.time) : 0,
            ttft: reply && first ? elapsed(started, first.time ?? first.time0, 1) : 0,
          });
        if (reply) started = 0;
      }
    }
  });
}

// ---------- WorkBuddy ----------
function scanWorkBuddy(src, file) {
  scanWhole(file, '1', (raw) => {
    for (const e of jsonLines(raw)) {
      const p = e.providerData;
      const u = p?.rawUsage;
      if (!u) continue;
      const cacheRead = n(u.prompt_tokens_details?.cached_tokens) || n(u.prompt_cache_hit_tokens) || n(u.cache_read_input_tokens);
      const cacheWrite = n(u.cache_creation_input_tokens) || n(u.prompt_cache_write_tokens);
      record(src, `wb:${p.messageId || e.id}`, e.timestamp, p.model || p.requestModelId, projectName(e.cwd), e.sessionId, {
        input: Math.max(0, n(u.prompt_tokens) - cacheRead - cacheWrite), cacheRead, cacheWrite,
        output: u.completion_tokens, reasoning: u.completion_tokens_details?.reasoning_tokens,
      });
    }
  });
}

// ---------- Gemini CLI ----------(按它源码里的记录格式写的)
function scanGemini(src, file) {
  scanWhole(file, '1', (raw) => {
    const items = file.endsWith('.json')
      ? JSON.parse(raw.toString('utf8')).messages || []
      : [...jsonLines(raw)].flatMap((l) => l.$set?.messages || [l]);
    let session = path.basename(file).replace(/\.jsonl?$/, '');
    let project = '';
    try { project = projectName(fs.readFileSync(path.join(path.dirname(file), '..', '.project_root'), 'utf8').trim()); } catch {}
    for (const m of items) {
      if (m.sessionId) session = m.sessionId;
      const t = m.tokens;
      if (m.type !== 'gemini' || !t) continue;
      record(src, `gcli:${m.id}`, Date.parse(m.timestamp), m.model, project, session, {
        input: Math.max(0, n(t.input) - n(t.cached)) + n(t.tool), cacheRead: t.cached,
        output: n(t.output) + n(t.thoughts), reasoning: t.thoughts,
      });
    }
  });
}

// ---------- 自带 sqlite 用量表的工具(ZCode / MiniMax) ----------
const SQL_SOURCES = {
  zcode: {
    sql: `SELECT id, session_id AS session, model_id AS model, started_at AS ts, input_tokens AS input, output_tokens AS output,
          reasoning_tokens AS reasoning, cache_creation_input_tokens AS cacheWrite, cache_read_input_tokens AS cacheRead
          FROM model_usage WHERE started_at>=?`,
  },
  minimax: {
    sql: `SELECT id, session_id AS session, model, ts, input_tokens AS input, output_tokens AS output,
          reasoning_tokens AS reasoning, cache_write_tokens AS cacheWrite, cache_read_tokens AS cacheRead
          FROM local_runtime_token_usage WHERE ts>=?`,
  },
};

function scanSqlite(src, file) {
  if (!fs.existsSync(file)) return;
  const conn = new DatabaseSync(file, { readOnly: true });
  try {
    conn.exec('PRAGMA busy_timeout=3000');
    const from = Number(db.prepare('SELECT max(ts) t FROM usage WHERE source=?').get(src.source).t || 0);
    for (const r of conn.prepare(SQL_SOURCES[src.source].sql).iterate(Math.max(0, from - 86400e3))) {
      const ts = r.ts < 1e12 ? r.ts * 1000 : r.ts;
      record(src, `${src.source}:${r.id}`, ts, r.model, '', r.session, r);
    }
  } finally {
    conn.close();
  }
}

// ---------- 代理记录和本地日志对账 ----------
// 走代理的工具如果自己也写日志,同一个请求会有两条:token 数完全一样、时间挨着的算同一个,
// 保留日志那条,把代理量到的耗时补上去
function mergeProxyRows() {
  const rows = db.prepare("SELECT key, ts, input+cache_write+cache_read prompt, output, ms, ttft FROM usage WHERE source='proxy' AND machine='' AND ts > ?")
    .all(Date.now() - 7 * 86400e3);
  const twin = db.prepare(`SELECT key FROM usage WHERE ts BETWEEN ? AND ? AND source<>'proxy' AND machine=''
    AND output=? AND input+cache_write+cache_read=? LIMIT 1`);
  const give = db.prepare('UPDATE usage SET ttft=max(ttft,?), ms=CASE WHEN ?>0 THEN ? ELSE ms END WHERE key=?');
  const drop = db.prepare('DELETE FROM usage WHERE key=?');
  for (const r of rows) {
    if (!r.prompt || !r.output) continue;
    const found = twin.get(r.ts - 300e3, r.ts + 300e3, r.output, r.prompt);
    if (!found) continue;
    give.run(r.ttft, r.ms, r.ms, found.key);
    drop.run(r.key);
  }
}

// ---------- 主流程 ----------
function jobsFor(src) {
  if (src.source === 'claude') {
    return walk(path.join(src.dir, 'projects'), (f) => f.endsWith('.jsonl'))
      .map((file) => () => scanJsonl(src, file, fs.statSync(file), claudeLine, null, CLAUDE_VERSION));
  }
  if (src.source === 'codex') {
    return ['sessions', 'archived_sessions']
      .flatMap((d) => walk(path.join(src.dir, d), (f) => f.endsWith('.jsonl') || f.endsWith('.jsonl.zst')))
      .map((file) => () => scanJsonl(src, file, fs.statSync(file), codexLine, CODEX_RECORD, CODEX_VERSION));
  }
  if (src.source === 'antigravity') {
    return ['antigravity', 'antigravity-cli', 'antigravity-ide']
      .flatMap((d) => walk(path.join(src.dir, d, 'conversations'), (f) => f.endsWith('.db')))
      .map((file) => () => scanAntigravity(src, file));
  }
  const whole = {
    dsh: [/^session(\.v\d+)?\.jsonl(\.zstd)?$/, scanDsh],
    workbuddy: [/\.jsonl$/, scanWorkBuddy],
    gemini: [/^session-.*\.jsonl?$/, scanGemini],
  }[src.source];
  if (whole) return walk(src.dir, (f) => whole[0].test(f)).map((file) => () => whole[1](src, file));
  return [() => scanSqlite(src, src.dir)];
}

const jobs = workerData.sources.flatMap(jobsFor);
let done = 0;
let failed = 0;
let lastReport = 0;
for (const job of jobs) {
  try { job(); } catch (e) { failed++; if (failed <= 3) parentPort.postMessage({ type: 'warn', message: String(e.message || e) }); }
  done++;
  if (Date.now() - lastReport > 400) {
    lastReport = Date.now();
    parentPort.postMessage({ type: 'progress', done, total: jobs.length });
  }
}
const warn = (e) => parentPort.postMessage({ type: 'warn', message: String(e.message || e) });
try { mergeProxyRows(); } catch (e) { warn(e); }
if (workerData.sync) {
  try { syncUsage(db, workerData.sync); } catch (e) { warn(e); }
}
db.close();
parentPort.postMessage({ type: 'done', done, total: jobs.length, failed });
