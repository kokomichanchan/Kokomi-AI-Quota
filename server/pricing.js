// 按 API 单价折算(美元 / 百万 token)。订阅用户并不按这个付钱,只用来衡量"用掉了多少价值"。
// 优先级:用户改过的价(prices.json,设置页可改)> 公开价目表(LiteLLM,每天更新)
// > 内置的 Claude 官方价(价目表里没有或还没下载到时兜底;价目表缺的 fast 倍率也从这里补)
import fs from 'node:fs';
import path from 'node:path';
import { DATA_DIR } from './store.js';

export const PRICES_PATH = path.join(DATA_DIR, 'prices.json');
export const PRICE_TABLE_URL = 'https://raw.githubusercontent.com/BerriAI/litellm/main/model_prices_and_context_window.json';
const TABLE_PATH = path.join(DATA_DIR, 'price-table.json');
// 只认模型原厂,不认转售商的价;顺序就是优先级(dashscope 也转售别家模型,所以靠后)
const PROVIDERS = ['openai', 'anthropic', 'gemini', 'deepseek', 'moonshot', 'minimax', 'zai', 'xai', 'dashscope'];
const PROVIDER_PREFIXES = ['', ...PROVIDERS.map((p) => p + '/')];
const TABLE_KEY = new RegExp(`^(?:(?:${PROVIDERS.join('|')})\\/)?[^/]+$`, 'i');
const TABLE_VERSION = 2; // 筛选规则变了就加一,下次启动重新下载

const P = (input, output, cacheRead, write5m, write1h, extra = {}) => ({ input, output, cacheRead, write5m, write1h, ...extra });
// Claude:platform.claude.com/docs/en/about-claude/pricing(2026-12-26 查询)
const DEFAULT_PRICES = {
  'claude-fable-5-2': P(8, 40, 0.2, 10, 16, { fast: 2 }),
  'claude-fable-5-1': P(10, 50, 0.25, 12.5, 20),
  'claude-fable-5': P(10, 50, 1, 12.5, 20),
  'claude-opus-5-6': P(4, 20, 0.2, 5, 8, { fast: 2 }),
  'claude-opus-5-5': P(4, 20, 0.2, 5, 8, { fast: 2 }),
  'claude-opus-5': P(5, 25, 0.5, 6.25, 10, { fast: 2 }),
  'claude-opus-4': P(5, 25, 0.5, 6.25, 10),
  'claude-sonnet-5-6': P(2, 10, 0.1, 2.5, 4),
  'claude-sonnet-5-5': P(2, 10, 0.1, 2.5, 4),
  'claude-sonnet-5': P(2, 10, 0.2, 2.5, 4),
  'claude-sonnet-4': P(3, 15, 0.3, 3.75, 6),
  'claude-haiku-5-5': P(0.1, 0.5, 0.01, 0.125, 0.2, { longOver100k: 5 }),
  'claude-haiku-4-5': P(1, 5, 0.1, 1.25, 2),
};

// ---------- 公开价目表 ----------
const price = (v) => (Number.isFinite(v) && v >= 0 ? Math.round(v * 1e12) / 1e6 : null); // 每 token → 每百万

/** 取某一档(长上下文 tier、优先档 pr)写明了的那几项 */
function pick(e, tier, pr) {
  const out = {
    input: price(e[`input_cost_per_token${tier}${pr}`]),
    output: price(e[`output_cost_per_token${tier}${pr}`]),
    cacheRead: price(e[`cache_read_input_token_cost${tier}${pr}`]),
    write5m: price(e[`cache_creation_input_token_cost${tier}${pr}`]),
    write1h: price(e[`cache_creation_input_token_cost_above_1hr${tier}${pr}`]),
  };
  return Object.fromEntries(Object.entries(out).filter(([, v]) => v !== null));
}

// 缓存价没写的按输入价算
const complete = (r) => {
  const write5m = r.write5m ?? r.input;
  return { ...r, cacheRead: r.cacheRead ?? r.input, write5m, write1h: r.write1h ?? write5m };
};

export function fromLiteLLM(e) {
  const base = pick(e, '', '');
  if (base.input === undefined || base.output === undefined) return null;
  const priority = pick(e, '', '_priority');
  const out = complete(base);
  if (priority.input !== undefined) out.priority = complete({ ...base, ...priority });
  const thresholds = Object.keys(e).map((k) => /^input_cost_per_token_above_(\d+)k_tokens$/.exec(k)?.[1]).filter(Boolean).map(Number).sort((a, b) => a - b);
  if (thresholds.length) {
    out.tiers = thresholds.map((k) => {
      const t = `_above_${k}k_tokens`;
      const tier = { above: k * 1000, ...complete({ ...base, ...pick(e, t, '') }) };
      const tierPriority = pick(e, t, '_priority');
      if (tierPriority.input !== undefined) tier.priority = complete({ ...base, ...tierPriority });
      return tier;
    });
  }
  if (e.provider_specific_entry?.fast > 0) out.fast = Number(e.provider_specific_entry.fast);
  return out;
}

let cache = { mtime: 0, fetchedAt: null, prices: {} };

function loadTable() {
  let mtime;
  try { mtime = fs.statSync(TABLE_PATH).mtimeMs; } catch { return cache; }
  if (mtime !== cache.mtime) {
    try { cache = { mtime, ...JSON.parse(fs.readFileSync(TABLE_PATH, 'utf8')) }; } catch {}
  }
  return cache;
}

/** 一天最多下载一次;下载失败就继续用上一份。请求里不带任何本机信息 */
export async function refreshPriceTable() {
  const current = loadTable();
  if (current.version === TABLE_VERSION && Date.now() - (current.fetchedAt || 0) < 24 * 3600e3) return;
  const res = await fetch(PRICE_TABLE_URL, { signal: AbortSignal.timeout(30000) });
  if (!res.ok) throw new Error(`HTTP ${res.status}`);
  const prices = {};
  for (const [key, e] of Object.entries(await res.json())) {
    const name = key.toLowerCase();
    if (!TABLE_KEY.test(name) || prices[name] || !e || typeof e !== 'object') continue;
    const p = fromLiteLLM(e);
    if (p) prices[name] = p;
    else if (typeof e.alias_of === 'string') prices[name] = { alias: e.alias_of.toLowerCase() };
  }
  if (Object.keys(prices).length < 100) throw new Error('价目表内容异常');
  fs.writeFileSync(TABLE_PATH + '.tmp', JSON.stringify({ version: TABLE_VERSION, fetchedAt: Date.now(), prices }));
  fs.renameSync(TABLE_PATH + '.tmp', TABLE_PATH);
}

// ---------- 查价与计算 ----------
function normalize(p) {
  if (!p.longOver100k) return p;
  const k = p.longOver100k;
  return { ...p, tiers: [{ above: 100000, input: p.input * k, output: p.output * k, cacheRead: p.cacheRead * k, write5m: p.write5m * k, write1h: p.write1h * k }] };
}

function readOverrides() {
  try { return JSON.parse(fs.readFileSync(PRICES_PATH, 'utf8')); } catch { return {}; }
}

function writeOverrides(user) {
  fs.writeFileSync(PRICES_PATH + '.tmp', JSON.stringify(user, null, 2));
  fs.renameSync(PRICES_PATH + '.tmp', PRICES_PATH);
}

// 早期版本第一次运行时把内置价整份写进了 prices.json,会挡住内置价的更新:和内置一样的条目去掉
export function initPrices() {
  if (!fs.existsSync(PRICES_PATH)) return writeOverrides({});
  const user = readOverrides();
  const kept = Object.fromEntries(Object.entries(user).filter(([k, v]) => JSON.stringify(v) !== JSON.stringify(DEFAULT_PRICES[k])));
  if (Object.keys(kept).length < Object.keys(user).length) writeOverrides(kept);
}

export function loadPrices() {
  const user = Object.fromEntries(Object.entries(readOverrides()).map(([k, v]) => [k.toLowerCase(), v]));
  const own = Object.fromEntries(Object.entries({ ...DEFAULT_PRICES, ...user }).map(([k, v]) => [k, normalize(v)]));
  const { prices: table, fetchedAt } = loadTable();
  // 长上下文的分界点,统计时要按它们给请求分组
  const cuts = [...new Set([...Object.values(own), ...Object.values(table)].flatMap((p) => (p.tiers || []).map((t) => t.above)))]
    .filter(Number.isInteger).sort((a, b) => b - a);
  return { own, custom: new Set(Object.keys(user)), table, fetchedAt, cuts };
}

const FREE = { input: 0, output: 0, cacheRead: 0, write5m: 0, write1h: 0 };

function listed(table, name) {
  for (const prefix of PROVIDER_PREFIXES) {
    let p = table[prefix + name];
    if (p?.alias) p = table[p.alias] || table[prefix + p.alias];
    if (p && !p.alias) return p;
  }
  return null;
}

export function lookup(prices, model) {
  const exact = String(model).toLowerCase().replace(/\[[^\]]*\]$/, '');
  // 去掉日期、思考档位这类后缀:claude-opus-5-5-high → claude-opus-5-5,gemini-4-hydrogen-tiered-high → gemini-4-hydrogen
  const base = exact.replace(/-\d{8}$/, '').replace(/-(thinking|minimal|low|medium|high|xhigh|max)$/, '').replace(/-tiered$/, '');
  const names = [...new Set([exact, base])];
  for (const name of names) if (prices.custom.has(name)) return { price: prices.own[name], source: 'custom' };
  if (exact.startsWith('ollama/')) return { price: FREE, source: 'local' }; // 本机跑的模型
  for (const name of names) {
    const found = listed(prices.table, name);
    const builtin = prices.own[name];
    if (found) return { price: builtin?.fast && !found.fast ? { ...found, fast: builtin.fast } : found, source: 'table' };
    if (builtin) return { price: builtin, source: 'builtin' };
  }
  return { price: null, source: 'none' };
}

export const priceOf = (prices, model) => lookup(prices, model).price;

const PRICE_FIELDS = ['input', 'output', 'cacheRead', 'write5m', 'write1h'];

/** 设置页用:出现过的模型现在按什么价算 */
export function listPrices(models) {
  const prices = loadPrices();
  const seen = new Set(models.map((m) => m.model.toLowerCase()));
  const extra = [...prices.custom].filter((k) => !seen.has(k)).map((model) => ({ model, tokens: 0 }));
  return [...models, ...extra].map(({ model, tokens }) => {
    const { price, source } = lookup(prices, model);
    return {
      model, tokens, source, tiered: !!price?.tiers?.length,
      price: price && Object.fromEntries(PRICE_FIELDS.map((f) => [f, price[f]])),
    };
  });
}

/** price 为 null 时去掉自定义,回到默认 */
export function setPrice(model, price) {
  const key = String(model || '').trim().toLowerCase();
  if (!key || key.length > 200 || key === '__proto__') throw new Error('模型名不对');
  const user = readOverrides();
  for (const k of Object.keys(user)) if (k.toLowerCase() === key) delete user[k];
  if (price) {
    const num = (v) => (v === '' || v === null || v === undefined ? null : Number(v));
    const values = Object.fromEntries(PRICE_FIELDS.map((f) => [f, num(price[f])]));
    if (values.input === null || values.output === null) throw new Error('输入价和输出价都要填');
    values.cacheRead ??= values.input;
    values.write5m ??= values.input;
    values.write1h ??= values.write5m;
    if (Object.values(values).some((v) => !Number.isFinite(v) || v < 0)) throw new Error('单价要是不小于 0 的数字');
    user[key] = values;
  }
  writeOverrides(user);
}

/**
 * 一组请求按四项分开算钱:普通输入和缓存写入是缓存外,缓存读取是缓存内,再加输出。
 * row: {model,input,cache_write,cache_write_1h,cache_read,output,fast,tier};tier 是这组请求超过的最大分界点
 */
export function costParts(prices, row) {
  const p = priceOf(prices, row.model);
  if (!p) return null;
  let r = p;
  for (const t of p.tiers || []) if (row.tier >= t.above) r = t;
  let multiplier = 1;
  if (row.fast) {
    if (p.fast) multiplier = p.fast; // Claude fast:整体乘倍数
    else if (r.priority) r = r.priority; // Codex 优先档:单独的价
  }
  const write1h = Math.min(row.cache_write_1h, row.cache_write);
  const usd = (v) => (multiplier * v) / 1e6;
  return {
    input: usd(row.input * r.input),
    cacheRead: usd(row.cache_read * r.cacheRead),
    cacheWrite: usd((row.cache_write - write1h) * r.write5m + write1h * r.write1h),
    output: usd(row.output * r.output),
  };
}

export function costOf(prices, row) {
  const c = costParts(prices, row);
  return c && c.input + c.cacheRead + c.cacheWrite + c.output;
}
