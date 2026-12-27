// token 消耗统计
import { loadPrices, costOf, costParts } from './pricing.js';

const dayKey = (d) => `${d.getFullYear()}-${String(d.getMonth() + 1).padStart(2, '0')}-${String(d.getDate()).padStart(2, '0')}`;

function startOfDay(daysAgo) {
  const d = new Date();
  d.setHours(0, 0, 0, 0);
  d.setDate(d.getDate() - daysAgo);
  return d.getTime();
}

const SUMS = `count(*) requests, sum(input) input, sum(cache_write) cache_write, sum(cache_write_1h) cache_write_1h,
  sum(cache_read) cache_read, sum(output) output, sum(reasoning) reasoning`;
// 有的模型提示词超过某个长度就换价,统计时按超过了哪个分界点分组
const tierColumn = ({ cuts }) => (cuts.length
  ? `CASE ${cuts.map((c) => `WHEN input+cache_write+cache_read > ${c} THEN ${c}`).join(' ')} ELSE 0 END`
  : '0');

const empty = () => ({ requests: 0, input: 0, cacheWrite: 0, cacheRead: 0, output: 0, reasoning: 0, total: 0, cost: 0, costInput: 0, costCacheRead: 0, costCacheWrite: 0, costOutput: 0, saved: 0, unpriced: 0 });

function add(acc, row, prices) {
  const total = row.input + row.cache_write + row.cache_read + row.output;
  acc.requests += row.requests;
  acc.input += row.input;
  acc.cacheWrite += row.cache_write;
  acc.cacheRead += row.cache_read;
  acc.output += row.output;
  acc.reasoning += row.reasoning;
  acc.total += total;
  const parts = costParts(prices, row);
  if (parts === null) {
    acc.unpriced += total;
  } else {
    const cost = parts.input + parts.cacheRead + parts.cacheWrite + parts.output;
    acc.cost += cost;
    acc.costInput += parts.input;
    acc.costCacheRead += parts.cacheRead;
    acc.costCacheWrite += parts.cacheWrite;
    acc.costOutput += parts.output;
    // 缓存省下的:假如提示词全部按普通输入价算要多花多少(写缓存比输入贵,已经扣掉)
    const uncached = { ...row, input: row.input + row.cache_write + row.cache_read, cache_write: 0, cache_write_1h: 0, cache_read: 0 };
    acc.saved += costOf(prices, uncached) - cost;
  }
  return acc;
}

function group(map, key, init) {
  let v = map.get(key);
  if (!v) map.set(key, (v = { ...init, ...empty() }));
  return v;
}

const median = (list) => {
  if (!list.length) return null;
  const s = list.sort((a, b) => a - b);
  return s.length % 2 ? s[(s.length - 1) / 2] : (s[s.length / 2 - 1] + s[s.length / 2]) / 2;
};

/** 从小到大排在 q(0–1)那个位置的数;样本不到十个时说“最慢的一成”没意义 */
const quantile = (list, q) => (list.length < 10 ? null : [...list].sort((a, b) => a - b)[Math.round((list.length - 1) * q)]);

/**
 * 响应速度,每个模型分开记:平时(中位数,个别卡住重试的请求不会把它带偏)、慢时(最慢的一成)、
 * 每天的中位数(看是不是变慢了,那天不到三次的不算)。太短的回复算不准速度,不计
 */
function speedStats(db, where, args) {
  const groups = new Map();
  for (const r of db.prepare(`SELECT source, model, output, ms, ttft, date(ts/1000,'unixepoch','localtime') day FROM usage ${where} AND (ms > 0 OR ttft > 0)`).iterate(...args)) {
    const key = `${r.source}|${r.model}`;
    let g = groups.get(key);
    if (!g) groups.set(key, (g = { source: r.source, model: r.model, ttft: [], ms: [], rate: [], days: new Map() }));
    if (r.ttft > 0) g.ttft.push(r.ttft);
    if (r.ms > 0) {
      g.ms.push(r.ms);
      if (r.output >= 100) {
        const rate = (r.output * 1000) / r.ms;
        g.rate.push(rate);
        g.days.get(r.day)?.push(rate) ?? g.days.set(r.day, [rate]);
      }
    }
  }
  const today = dayKey(new Date());
  return [...groups.values()]
    .map((g) => {
      const daily = [...g.days].filter(([, list]) => list.length >= 3).sort(([a], [b]) => (a < b ? -1 : 1)).map(([day, list]) => ({ day, rate: median(list), n: list.length }));
      const last = daily.at(-1);
      return {
        source: g.source, model: g.model, samples: g.ms.length, ttftSamples: g.ttft.length,
        ttft: median(g.ttft), ms: median(g.ms), rate: median(g.rate),
        slow: quantile(g.rate, 0.1), msSlow: quantile(g.ms, 0.9), ttftSlow: quantile(g.ttft, 0.9),
        today: last?.day === today && last.n >= 5 ? last.rate : null, daily: daily.map(({ day, rate }) => ({ day, rate })),
      };
    })
    .filter((g) => g.samples >= 5 || g.ttftSamples >= 5)
    .sort((a, b) => b.samples - a.samples);
}

/** 近 7 天用得最多的三个模型平时多快;次数太少的不给 */
function usualSpeeds(db, source, prefix, now) {
  return speedStats(db, "WHERE ts>=? AND (?='' OR source=?) AND model LIKE ? AND machine=''", [now - 7 * 86400e3, source, source, `${prefix}%`]).filter((s) => s.rate !== null).slice(0, 3);
}

/**
 * 一张账号卡片上的本机消耗:今天、近 7 天、近 30 天,每天的量,用得最多的模型,缓存命中率。
 * 按来源(source)或按模型名前缀(prefix)选记录。按前缀时只算查得到官方单价的模型:
 * 同名前缀的本地改版(deepseek-…-uncensored 之类)不花余额,不混进来。算一次用一分钟
 */
const usageCache = new Map();
export function accountUsage(db, { source = '', prefix = '' }, now = Date.now()) {
  const id = `${source}|${prefix}`;
  const kept = usageCache.get(id);
  if (kept && now - kept.at < 60e3 && now >= kept.at) return kept.value;
  const prices = loadPrices();
  const rows = db.prepare(`SELECT date(ts/1000,'unixepoch','localtime') day, model, fast, ${tierColumn(prices)} tier, ${SUMS}
    FROM usage WHERE ts>=? AND (?='' OR source=?) AND model LIKE ? GROUP BY day, model, fast, tier`).all(startOfDay(29), source, source, `${prefix}%`);
  const spans = { today: [dayKey(new Date(startOfDay(0))), empty()], week: [dayKey(new Date(startOfDay(6))), empty()], month: ['', empty()] };
  const byDay = new Map();
  const byModel = new Map();
  for (const r of rows) {
    if (prefix && costOf(prices, r) === null) continue;
    for (const [from, acc] of Object.values(spans)) if (r.day >= from) add(acc, r, prices);
    add(group(byDay, r.day, {}), r, prices);
    add(group(byModel, r.model, { model: r.model }), r, prices);
  }
  const brief = (acc) => ({ total: acc.total, cost: acc.cost, requests: acc.requests });
  const month = spans.month[1];
  const prompt = month.input + month.cacheWrite + month.cacheRead;
  const value = {
    today: brief(spans.today[1]), week: brief(spans.week[1]), month: brief(month),
    speeds: usualSpeeds(db, source, prefix, now),
    hit: prompt > 0 ? (month.cacheRead / prompt) * 100 : null,
    models: [...byModel.values()].sort((a, b) => b.total - a.total).slice(0, 3).map((m) => ({ model: m.model, share: month.total ? (m.total / month.total) * 100 : 0 })),
    daily: Array.from({ length: 30 }, (_, i) => {
      const day = dayKey(new Date(startOfDay(29 - i)));
      return { day, ...brief(byDay.get(day) || empty()) };
    }),
  };
  usageCache.set(id, { at: now, value });
  return value;
}

export function computeStats(db, { days = 30, source = '', machine = '' } = {}) {
  const prices = loadPrices();
  const tier = tierColumn(prices);
  const since = days > 0 ? startOfDay(days - 1) : 0;
  // machine:空 = 全部电脑,local = 本机,其他 = 同步来的那台
  const scope = `(? = '' OR source = ?) AND (? = '' OR (? = 'local' AND machine = '') OR machine = ?)`;
  const scopeArgs = [source, source, machine, machine, machine];
  const where = `WHERE ts >= ? AND ${scope}`;
  const args = [since, ...scopeArgs];

  const rows = db.prepare(`SELECT date(ts/1000,'unixepoch','localtime') day, source, model, fast, ${tier} tier, ${SUMS}
    FROM usage ${where} GROUP BY day, source, model, fast, tier`).all(...args);

  const totals = empty();
  const byDay = new Map();
  const byModel = new Map();
  const bySource = new Map();
  for (const r of rows) {
    add(totals, r, prices);
    add(group(bySource, r.source, { source: r.source }), r, prices);
    add(group(byModel, `${r.source}|${r.model}`, { source: r.source, model: r.model }), r, prices);
    const day = group(byDay, r.day, { day: r.day, sources: {}, sourcesNoCache: {}, sourcesCost: {}, sourcesRequests: {} });
    add(day, r, prices);
    day.sources[r.source] = (day.sources[r.source] || 0) + r.input + r.cache_write + r.cache_read + r.output;
    day.sourcesNoCache[r.source] = (day.sourcesNoCache[r.source] || 0) + r.input + r.cache_write + r.output;
    day.sourcesCost[r.source] = (day.sourcesCost[r.source] || 0) + (costOf(prices, r) || 0);
    day.sourcesRequests[r.source] = (day.sourcesRequests[r.source] || 0) + r.requests;
  }

  // 补齐没有数据的日期,时间轴才是连续的
  const daily = [];
  const first = days > 0 ? since : db.prepare(`SELECT min(ts) t FROM usage ${where}`).get(...args).t || startOfDay(0);
  for (const d = new Date(first); d.getTime() <= Date.now(); d.setDate(d.getDate() + 1)) {
    const k = dayKey(d);
    daily.push(byDay.get(k) || { day: k, sources: {}, sourcesNoCache: {}, sourcesCost: {}, sourcesRequests: {}, ...empty() });
  }

  const projectRows = db.prepare(`SELECT project, model, fast, ${tier} tier, ${SUMS} FROM usage ${where} AND project <> ''
    GROUP BY project, model, fast, tier`).all(...args);
  const byProject = new Map();
  for (const r of projectRows) add(group(byProject, r.project, { project: r.project }), r, prices);

  const heat = Array.from({ length: 7 }, () => new Array(24).fill(0));
  for (const r of db.prepare(`SELECT CAST(strftime('%w',ts/1000,'unixepoch','localtime') AS INTEGER) wd,
      CAST(strftime('%H',ts/1000,'unixepoch','localtime') AS INTEGER) hr, sum(input+cache_write+output) v
      FROM usage ${where} GROUP BY wd, hr`).all(...args)) heat[r.wd][r.hr] = r.v;

  const period = (from) => {
    const acc = empty();
    for (const r of db.prepare(`SELECT model, fast, ${tier} tier, ${SUMS} FROM usage ${where}
      GROUP BY model, fast, tier`).all(from, ...scopeArgs)) add(acc, r, prices);
    return acc;
  };

  const speed = speedStats(db, where, args);

  const sessions = db.prepare(`SELECT count(DISTINCT source||session) c FROM usage ${where}`).get(...args).c;
  const desc = (map) => [...map.values()].sort((a, b) => b.total - a.total);

  return {
    totals: { ...totals, sessions },
    priceTableAt: prices.fetchedAt || null,
    today: period(startOfDay(0)),
    week: period(startOfDay(6)),
    month: period(startOfDay(29)),
    daily,
    bySource: desc(bySource),
    byModel: desc(byModel),
    byProject: desc(byProject).slice(0, 15),
    heat,
    speed,
    sources: db.prepare('SELECT DISTINCT source FROM usage ORDER BY source').all().map((r) => r.source),
    machines: db.prepare("SELECT DISTINCT machine FROM usage WHERE machine <> '' ORDER BY machine").all().map((r) => r.machine),
  };
}

export function exportCsv(db) {
  const prices = loadPrices();
  const tier = tierColumn(prices);
  const rows = db.prepare(`SELECT date(ts/1000,'unixepoch','localtime') day, source, model, fast, ${tier} tier, ${SUMS}
    FROM usage GROUP BY day, source, model, fast, tier ORDER BY day, source, model`).all();
  const merged = new Map();
  for (const r of rows) add(group(merged, `${r.day}|${r.source}|${r.model}`, { day: r.day, source: r.source, model: r.model }), r, prices);
  const esc = (v) => (/[",\n]/.test(String(v)) ? `"${String(v).replace(/"/g, '""')}"` : v);
  const head = ['日期', '来源', '模型', '请求数', '输入', '缓存写入', '缓存读取', '输出', '合计', '估算美元', '普通输入美元', '缓存读取美元', '缓存写入美元', '输出美元'];
  const body = [...merged.values()].map((m) => [m.day, m.source, m.model, m.requests, m.input, m.cacheWrite, m.cacheRead, m.output, m.total,
    ...[m.cost, m.costInput, m.costCacheRead, m.costCacheWrite, m.costOutput].map((v) => (m.unpriced ? '' : v.toFixed(4)))].map(esc).join(','));
  return '\ufeff' + [head.join(','), ...body].join('\r\n');
}
