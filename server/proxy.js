// 本地代理:把请求原样转给上游,顺手记下模型、token 数和耗时。
// 不保存对话内容和密钥;默认关闭,只转发到设置里写好的地址。
import http from 'node:http';
import https from 'node:https';
import zlib from 'node:zlib';
import { randomUUID } from 'node:crypto';
import { openDb, USAGE_UPSERT } from './store.js';

const MAX_REQUEST = 64 * 1024 * 1024;
const MAX_PARSE = 16 * 1024 * 1024;
const DROP_REQUEST = new Set(['host', 'connection', 'keep-alive', 'proxy-authorization', 'te', 'trailer', 'transfer-encoding', 'upgrade', 'content-length', 'accept-encoding', 'origin', 'referer', 'cookie', 'expect']);
const DROP_RESPONSE = new Set(['connection', 'keep-alive', 'transfer-encoding', 'upgrade']);

const n = (v) => (Number.isFinite(Number(v)) ? Number(v) : 0);

// 网页里的脚本不能借这个代理发请求;命令行工具和桌面应用不带 http 来源
const fromWebPage = (origin) => !!origin && (origin === 'null' || (/^https?:/i.test(origin) && !/^https?:\/\/(127\.0\.0\.1|localhost)(:\d+)?$/i.test(origin)));

/** 边转发边认出几种常见接口返回的用量 */
function meter() {
  const out = { kind: '', id: '', model: '', usage: {}, first: false };
  const merge = (u) => {
    for (const [k, v] of Object.entries(u)) out.usage[k] = Math.max(out.usage[k] || 0, n(v));
  };
  const anthropic = (u) => u && merge({
    input: u.input_tokens, output: u.output_tokens, cacheRead: u.cache_read_input_tokens, cacheWrite: u.cache_creation_input_tokens,
    cacheWrite1h: u.cache_creation?.ephemeral_1h_input_tokens, reasoning: u.output_tokens_details?.thinking_tokens, fast: u.speed === 'fast' ? 1 : 0,
  });
  const responses = (u) => {
    if (!u) return;
    const cached = n(u.input_tokens_details?.cached_tokens);
    const written = n(u.input_tokens_details?.cache_write_tokens);
    merge({ input: n(u.input_tokens) - cached - written, cacheRead: cached, cacheWrite: written, output: u.output_tokens, reasoning: u.output_tokens_details?.reasoning_tokens });
  };
  const chat = (u) => {
    if (!u) return;
    const cached = n(u.prompt_tokens_details?.cached_tokens) || n(u.prompt_cache_hit_tokens);
    merge({ input: n(u.prompt_tokens) - cached, cacheRead: cached, output: u.completion_tokens, reasoning: u.completion_tokens_details?.reasoning_tokens });
  };

  /** 喂一个 JSON 对象(一个事件,或整个非流式回复) */
  const eat = (j) => {
    if (!j || typeof j !== 'object') return;
    if (Array.isArray(j)) return j.forEach(eat);
    const type = String(j.type || '');
    if (type === 'message_start' || type === 'message') {
      const m = j.message || j;
      Object.assign(out, { kind: 'anthropic', id: m.id, model: m.model });
      anthropic(m.usage);
    } else if (type === 'message_delta') {
      anthropic(j.usage);
    } else if (type === 'content_block_delta') {
      out.first = true;
    } else if (type.startsWith('response.') || j.object === 'response') {
      const r = j.response || (j.object === 'response' ? j : null);
      if (type.endsWith('.delta')) out.first = true;
      if (r) {
        Object.assign(out, { kind: 'responses', id: r.id || out.id, model: r.model || out.model });
        responses(r.usage);
      }
    } else if (j.usageMetadata || j.candidates) {
      const u = j.usageMetadata || {};
      Object.assign(out, { kind: 'gemini', id: j.responseId || out.id, model: j.modelVersion || out.model });
      if (j.candidates) out.first = true;
      const cached = n(u.cachedContentTokenCount);
      merge({ input: n(u.promptTokenCount) - cached, cacheRead: cached, output: n(u.candidatesTokenCount) + n(u.thoughtsTokenCount), reasoning: u.thoughtsTokenCount });
    } else if (j.choices || j.usage) {
      Object.assign(out, { kind: 'chat', id: j.id || out.id, model: j.model || out.model });
      const d = j.choices?.[0]?.delta;
      if (d && (d.content || d.reasoning_content || d.reasoning || d.tool_calls)) out.first = true;
      chat(j.usage);
    }
  };
  return { out, eat };
}

export function createProxy(app) {
  let db = null;
  let upsert = null;
  const queue = [];

  // 扫描线程正在写库时不能在这里干等(会卡住正在转发的请求),记不进去就过一会儿再记
  const flush = () => {
    if (!db) {
      db = openDb();
      db.exec('PRAGMA busy_timeout=50');
      upsert = db.prepare(USAGE_UPSERT);
    }
    while (queue.length) {
      try {
        upsert.run(...queue[0]);
      } catch (e) {
        if (/locked|busy/i.test(e.message)) return void setTimeout(flush, 1000).unref();
        console.error('代理记录失败:', e.message);
      }
      queue.shift();
    }
  };

  const fail = (res, status, message) => {
    res.writeHead(status, { 'Content-Type': 'application/json; charset=utf-8' });
    res.end(JSON.stringify({ error: { message, type: 'aiq_proxy' } }));
  };

  return async function proxy(req, res, url) {
    const cfg = app.config.settings.proxy;
    const match = /^\/proxy\/([\w.-]+)(\/.*)?$/.exec(url.pathname);
    const upstream = cfg.enabled && match && cfg.upstreams.find((u) => u.name === match[1]);
    if (!upstream) return fail(res, 404, cfg.enabled ? '没有这个上游名字,去设置里添加' : '本地代理没有开启');
    if (fromWebPage(req.headers.origin)) return fail(res, 403, '不接受网页发来的请求');

    const chunks = [];
    let size = 0;
    for await (const chunk of req) {
      size += chunk.length;
      if (size > MAX_REQUEST) return fail(res, 413, '请求太大');
      chunks.push(chunk);
    }
    let body = Buffer.concat(chunks);
    let asked = {};
    try {
      asked = JSON.parse(body.toString('utf8'));
      // 这类接口流式返回时默认不带用量,要开口要
      if (asked.stream && !asked.stream_options && /\/chat\/completions$/.test(url.pathname)) {
        body = Buffer.from(JSON.stringify({ ...asked, stream_options: { include_usage: true } }));
      }
    } catch {}

    const target = new URL(upstream.url.replace(/\/+$/, '') + (match[2] || '') + url.search);
    const headers = Object.fromEntries(Object.entries(req.headers).filter(([k]) => !DROP_REQUEST.has(k)));
    headers['accept-encoding'] = 'identity';
    if (body.length || !['GET', 'HEAD'].includes(req.method)) headers['content-length'] = String(body.length);

    const started = Date.now();
    const up = (target.protocol === 'https:' ? https : http).request(target, { method: req.method, headers }, (r) => {
      res.writeHead(r.statusCode, Object.fromEntries(Object.entries(r.headers).filter(([k]) => !DROP_RESPONSE.has(k))));
      const ok = r.statusCode === 200;
      const type = String(r.headers['content-type'] || '');
      const encoding = r.headers['content-encoding'];
      const sse = ok && !encoding && type.includes('event-stream');
      const { out, eat } = meter();
      let firstAt = 0;
      let text = '';
      let whole = [];
      let wholeSize = 0;
      let done = false;

      const eatLines = (lines) => {
        for (const line of lines) {
          if (!line.startsWith('data:')) continue;
          try { eat(JSON.parse(line.slice(5))); } catch {}
        }
        if (out.first && !firstAt) firstAt = Date.now();
      };
      const decoder = new TextDecoder();

      const finish = () => {
        if (done || !ok) return;
        done = true;
        try {
          if (sse) {
            eatLines([text]);
          } else if (wholeSize <= MAX_PARSE) {
            let data = Buffer.concat(whole);
            if (encoding === 'gzip') data = zlib.gunzipSync(data);
            else if (encoding === 'br') data = zlib.brotliDecompressSync(data);
            eat(JSON.parse(data.toString('utf8')));
          }
        } catch {}
        const u = out.usage;
        if (!(u.input || u.output || u.cacheRead || u.cacheWrite)) return;
        // 和日志用同样的编号规则,同一个请求不会记两遍
        const key = out.kind === 'anthropic' && out.id ? `claude:${out.id}:${r.headers['request-id'] || ''}`
          : out.kind === 'responses' && out.id ? `codex:resp:${out.id}`
            : `proxy:${out.id || randomUUID()}`;
        const now = Date.now();
        queue.push([key, 'proxy', '', now, String(out.model || asked.model || 'unknown'), upstream.name, '',
          Math.max(0, u.input || 0), u.cacheWrite || 0, u.cacheWrite1h || 0, u.cacheRead || 0, u.output || 0, u.reasoning || 0,
          u.fast || asked.service_tier === 'priority' ? 1 : 0, now - started, firstAt ? firstAt - started : 0, '']);
        flush();
      };

      r.on('data', (chunk) => {
        if (!res.write(chunk)) {
          r.pause();
          res.once('drain', () => r.resume());
        }
        if (sse) {
          const lines = (text + decoder.decode(chunk, { stream: true })).split('\n');
          text = lines.pop();
          eatLines(lines);
        } else if (ok && (wholeSize += chunk.length) <= MAX_PARSE) {
          whole.push(chunk);
        }
      });
      r.on('error', () => {}); // 断开在 close 里处理
      r.on('end', () => { finish(); res.end(); });
      // 中途断开也按已经拿到的用量记下,上游照样计费
      r.on('close', () => { finish(); if (!res.writableEnded) res.end(); });
    });

    up.setTimeout(10 * 60e3, () => up.destroy(new Error('上游超时')));
    up.on('error', (e) => {
      if (!res.headersSent) fail(res, 502, '连不上上游:' + e.message);
      else res.destroy();
    });
    res.on('close', () => { if (!res.writableFinished) up.destroy(); });
    up.end(body);
  };
}

/** 设置页填的上游列表:名字 + 地址,不合规的直接报错 */
export function checkUpstreams(list, port) {
  if (!Array.isArray(list) || list.length > 30) throw new Error('上游列表格式不对');
  const seen = new Set();
  return list.map(({ name, url }) => {
    const id = String(name || '').trim();
    if (!/^[\w.-]{1,40}$/.test(id) || seen.has(id)) throw new Error(`上游名字要用字母数字且不能重复:${id || '(空)'}`);
    seen.add(id);
    let target;
    try { target = new URL(String(url).trim()); } catch { throw new Error(`地址不对:${url}`); }
    if (!['http:', 'https:'].includes(target.protocol)) throw new Error('地址要以 http:// 或 https:// 开头');
    if (['127.0.0.1', 'localhost', '[::1]'].includes(target.hostname) && Number(target.port) === port) throw new Error('上游不能是本工具自己');
    return { name: id, url: target.href.replace(/\/+$/, '') };
  });
}
