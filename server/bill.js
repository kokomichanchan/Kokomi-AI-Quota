// DeepSeek 官网「用量」页导出的账单:一个 ZIP,里面是 cost-起_止.csv(每天每个模型花了多少)
// 和 amount-起_止.csv(每天每个模型的 token 和请求次数)。只留按天按模型的合计,用户编号和 Key 不保存。
import { unzip } from './zip.js';

/** CSV → 每行一个对象,列名取第一行 */
export function readCsv(text) {
  const rows = [];
  let row = [];
  let cell = '';
  let quoted = false;
  const s = text.replace(/^\uFEFF/, '');
  for (let i = 0; i <= s.length; i++) {
    const c = s[i];
    if (quoted) {
      if (c === '"' && s[i + 1] === '"') { cell += '"'; i++; } else if (c === '"' || c === undefined) quoted = false; else cell += c;
    } else if (c === '"') quoted = true;
    else if (c === ',' || c === '\n' || c === undefined) {
      row.push(cell.trim());
      cell = '';
      if (c !== ',') { if (row.some(Boolean)) rows.push(row); row = []; }
    } else cell += c;
  }
  const [head = [], ...rest] = rows;
  return rest.map((r) => Object.fromEntries(head.map((name, i) => [name.toLowerCase(), r[i] ?? ''])));
}

const DAY = 86400e3;
const KINDS = { input_cache_hit_tokens: 'hit', input_cache_miss_tokens: 'miss', output_tokens: 'output', request_count: 'requests' };
const dayKey = (ts) => new Date(ts).toISOString().slice(0, 10); // 官网按 UTC 分天
const CHANGED = '账单的格式变了,这一版还读不了';

/** 文件名里写着是哪几天:cost-2026-11-28_2026-12-27.csv;早先一个月一份,是 cost-2026-12.csv */
function spanOf(name) {
  const m = /(?:^|\/)(cost|amount)-(\d{4})-(\d{1,2})(?:-(\d{2})(?:_(\d{4}-\d{2}-\d{2}))?)?[^/]*\.csv$/i.exec(name);
  if (!m) return null;
  const month = `${m[2]}-${m[3].padStart(2, '0')}`;
  const from = `${month}-${m[4] || '01'}`;
  return { kind: m[1].toLowerCase(), from, to: m[5] || (m[4] ? from : dayKey(Date.UTC(Number(m[2]), Number(m[3]), 0))) };
}

/**
 * 一份导出文件 → { parts: [{ from, to, rows: [{ day, model, currency, cost, hit, miss, output, requests }] }], tails }。
 * tails:里面出现过的 Key 的尾号(官网自己打过码),只用来认是哪个账号的,不保存
 */
export function readBill(buf) {
  if (buf.length < 4) throw new Error('文件是空的');
  if (buf.readUInt32LE(0) !== 0x04034b50) throw new Error('要选官网下载的那个 ZIP,不用解压');
  const parts = new Map();
  const tails = new Set();
  for (const { name, data } of unzip(buf, /\.csv$/i)) {
    const span = spanOf(name);
    if (!span) continue;
    const id = `${span.from}_${span.to}`;
    if (!parts.has(id)) parts.set(id, { from: span.from, to: span.to, kinds: new Set(), rows: new Map() });
    const part = parts.get(id);
    part.kinds.add(span.kind);
    for (const r of readCsv(data.toString('utf8'))) {
      const tail = /\*([^*]{4})$/.exec(r.api_key || '')?.[1];
      if (tail) tails.add(tail);
      if (span.kind === 'amount' && !KINDS[r.type]) continue; // 联网搜索次数之类,没有 token
      const date = /^(\d{4})-?(\d{2})-?(\d{2})/.exec(r.utc_date || '');
      const day = date ? date.slice(1).join('-') : '';
      const value = Number(span.kind === 'cost' ? r.cost : r.amount);
      if (day < span.from || day > span.to || !Number.isFinite(value)) throw new Error(CHANGED);
      const model = r.model || r.name || '其他'; // 联网搜索这类收费项没有模型,只有名字
      const key = `${day}|${model}`;
      if (!part.rows.has(key)) part.rows.set(key, []);
      const same = part.rows.get(key);
      // token 和次数不分币种,记在同一天同一模型的头一行里
      let row = span.kind === 'amount' ? same[0] : same.find((x) => !x.currency || x.currency === r.currency);
      if (!row) same.push(row = { day, model, currency: '', cost: 0, hit: 0, miss: 0, output: 0, requests: 0 });
      if (span.kind === 'cost') { row.currency = r.currency; row.cost += value; } else row[KINDS[r.type]] += value;
    }
  }
  const whole = [...parts.values()].filter((p) => p.kinds.size === 2);
  if (!whole.length) throw new Error('里面没有 DeepSeek 的账单。要用量页「导出」下载的那个 ZIP');
  return { parts: whole.map(({ from, to, rows }) => ({ from, to, rows: [...rows.values()].flat() })), tails };
}

/** 存一份账单。at:文件是什么时候下载的,账单只算到那一刻。同一天有好几份时听最后下载的。返回导了哪几天 [{ from, to }] */
export function saveBill(db, accountId, buf, at, now = Date.now()) {
  const { parts } = readBill(buf);
  const had = db.prepare('SELECT taken FROM bill_days WHERE account_id=? AND day=?');
  const add = db.prepare('INSERT INTO bill VALUES(?,?,?,?,?,?,?,?,?)');
  db.exec('BEGIN');
  try {
    const saved = parts.map(({ from, to, rows }) => {
      let taken = Math.min(Number(at) || now, now);
      if (taken <= Date.parse(from)) taken = now; // 文件时间不对(比如复制时丢了)
      const last = dayKey(Math.min(Date.parse(to), taken - 1));
      for (let start = Date.parse(from); start <= Date.parse(last); start += DAY) {
        const day = dayKey(start);
        if (had.get(accountId, day)?.taken > taken) continue;
        db.prepare('DELETE FROM bill WHERE account_id=? AND day=?').run(accountId, day);
        db.prepare('INSERT OR REPLACE INTO bill_days VALUES(?,?,?,?)').run(accountId, day, Math.min(taken, start + DAY), taken);
        for (const r of rows) if (r.day === day) add.run(accountId, day, r.model, r.currency, r.cost, r.hit, r.miss, r.output, r.requests);
      }
      return { from, to: last };
    });
    db.exec('COMMIT');
    return saved;
  } catch (e) { db.exec('ROLLBACK'); throw e; }
}

export function forgetBill(db, accountId) {
  for (const table of ['bill', 'bill_days']) db.prepare(`DELETE FROM ${table} WHERE account_id=?`).run(accountId);
}

const covered = (db, accountId) => new Map(db.prepare('SELECT day, until FROM bill_days WHERE account_id=? ORDER BY day').all(accountId).map((r) => [r.day, r.until]));

/** 导入过的每一天:{ until: Map(天 → 账单算到哪一刻), cost: Map(天 → 花费) };没导入过是 null */
export function billDays(db, accountId, currency) {
  const until = covered(db, accountId);
  if (!until.size) return null;
  const rows = db.prepare('SELECT day, sum(cost) cost FROM bill WHERE account_id=? AND currency=? GROUP BY day').all(accountId, currency);
  return { until, cost: new Map(rows.map((r) => [r.day, r.cost])) };
}
/** 这一天有没有盖满:只有下载那天不满 */
export const wholeDay = (day, until) => until >= Date.parse(day) + DAY;
export const billDayOf = dayKey;

/** 账单里最近连着的那些天(最多 30 天)的明细,主页面卡片用 */
export function billPart(db, accountId, currency) {
  const until = covered(db, accountId);
  const to = [...until.keys()].at(-1);
  if (!to) return null;
  let from = to;
  for (let n = 1; n < 30; n++) {
    const day = dayKey(Date.parse(from) - DAY);
    if (!until.has(day)) break;
    from = day;
  }
  const models = db.prepare(`SELECT model, sum(CASE WHEN currency=? THEN cost ELSE 0 END) cost, sum(hit) hit, sum(miss) miss, sum(output) output, sum(requests) requests
    FROM bill WHERE account_id=? AND day>=? AND day<=? GROUP BY model ORDER BY cost DESC, requests DESC`).all(currency, accountId, from, to);
  const sum = (key) => models.reduce((total, m) => total + m[key], 0);
  const [cost, hit, miss, output, requests] = ['cost', 'hit', 'miss', 'output', 'requests'].map(sum);
  return {
    from, to, until: until.get(to), currency, cost, requests, tokens: hit + miss + output, output,
    hit: hit + miss > 0 ? (hit / (hit + miss)) * 100 : null,
    models: models.slice(0, 3).map((m) => ({ model: m.model, cost: m.cost, requests: m.requests })),
  };
}
