// 用 API Key 查余额 / 套餐额度的平台。每个账号一个 Key,可以挂任意多个。
import { ProviderError, clampPct, num, shortHash, httpJson, checkHttp } from './common.js';

const bearer = (key) => ({ Authorization: `Bearer ${key}` });
const keyField = (env) => [
  { key: 'apiKey', label: 'API Key', secret: true },
  { key: 'envKey', label: `或者填环境变量名(如 ${env})`, placeholder: env },
];
const balance = (label, amount, currency, extra = {}) => ({ id: label, label, amount, currency, ...extra });
const purse = { track: true }; // 会越花越少的余额:记下变化,好算花了多少
const toMs = (v) => {
  if (v == null || v === '') return null;
  const n = num(v);
  if (n !== null) return n > 1e12 ? n : n * 1000;
  const t = Date.parse(v);
  return Number.isNaN(t) ? null : t;
};

function resolveKey(account) {
  const f = account.fields || {};
  const key = f.apiKey || (f.envKey && process.env[f.envKey]) || '';
  if (!key) throw new ProviderError('no_key', f.envKey ? `环境变量 ${f.envKey} 里没有 Key` : '还没填 API Key');
  return key.trim();
}

function make({ type, name, fields, fetchData, billPage }) {
  return {
    type, name, fields, login: false, billPage,
    async query(account) {
      const key = resolveKey(account);
      const data = await fetchData(key, account.fields || {});
      return {
        plan: null, windows: [], balances: [], notes: [], ...data,
        identity: { key: `${type}:${shortHash(key)}`, email: `Key …${key.slice(-4)}` },
      };
    },
  };
}

const deepseek = make({
  type: 'deepseek', name: 'DeepSeek', fields: keyField('DEEPSEEK_API_KEY'),
  billPage: 'https://platform.deepseek.com/usage', // 接口只给余额;这一页能导出账单,导进来补上以前的花费
  async fetchData(key) {
    const j = checkHttp(await httpJson('https://api.deepseek.com/user/balance', { headers: bearer(key) }));
    const all = (j.balance_infos || []).map((b) => balance('余额', num(b.total_balance), b.currency, { ...purse, id: `余额 ${b.currency}`, granted: num(b.granted_balance) || 0, toppedUp: num(b.topped_up_balance) }));
    // 有钱的币种优先,空币种不显示
    const funded = all.filter((b) => b.amount > 0);
    if (funded.length > 1) for (const b of funded) b.label = b.id;
    const balances = funded.length ? funded : all.slice(0, 1);
    return { balances: balances.length ? balances : [balance('余额', 0, 'CNY')], notes: j.is_available === false ? ['余额不足,API 已停用'] : [] };
  },
});

const openrouter = make({
  type: 'openrouter', name: 'OpenRouter', fields: keyField('OPENROUTER_API_KEY'),
  async fetchData(key) {
    const k = checkHttp(await httpJson('https://openrouter.ai/api/v1/key', { headers: bearer(key) })).data || {};
    const balances = [];
    const windows = [];
    const c = await httpJson('https://openrouter.ai/api/v1/credits', { headers: bearer(key) });
    if (c.status === 200 && c.json?.data) balances.push(balance('账户余额', num(c.json.data.total_credits) - num(c.json.data.total_usage), 'USD', purse));
    if (num(k.limit) && num(k.limit_remaining) !== null) {
      windows.push({ id: 'key', label: 'Key 限额', usedPercent: clampPct((1 - k.limit_remaining / k.limit) * 100), resetsAt: null });
    }
    if (num(k.usage) !== null) balances.push(balance('此 Key 累计花费', num(k.usage), 'USD'));
    return { balances, windows };
  },
});

const moonshot = make({
  type: 'moonshot', name: 'Kimi 开放平台(Moonshot)',
  fields: [...keyField('MOONSHOT_API_KEY'), { key: 'region', label: '站点', options: ['cn', 'global'] }],
  async fetchData(key, f) {
    const cn = f.region !== 'global';
    const j = checkHttp(await httpJson(`https://api.moonshot.${cn ? 'cn' : 'ai'}/v1/users/me/balance`, { headers: bearer(key) }));
    const d = j.data || j;
    return { balances: [balance('可用余额', num(d.available_balance), cn ? 'CNY' : 'USD', purse)] };
  },
});

const siliconflow = make({
  type: 'siliconflow', name: '硅基流动', fields: keyField('SILICONFLOW_API_KEY'),
  async fetchData(key) {
    const j = checkHttp(await httpJson('https://api.siliconflow.cn/v1/user/info', { headers: bearer(key) }));
    return { balances: [balance('总余额', num(j.data?.totalBalance), 'CNY', purse)] };
  },
});

const zhipu = make({
  type: 'zhipu', name: '智谱 GLM Coding Plan',
  fields: [...keyField('ZAI_API_KEY'), { key: 'region', label: '站点', options: ['cn', 'global'] }],
  async fetchData(key, f) {
    const base = f.region === 'global' ? 'https://api.z.ai' : 'https://open.bigmodel.cn';
    const url = `${base}/api/monitor/usage/quota/limit`;
    let res = await httpJson(url, { headers: bearer(key) });
    if (res.status === 401 || res.json?.code === 401) res = await httpJson(url, { headers: { Authorization: key } });
    const j = checkHttp(res);
    if (j.success === false) throw new ProviderError('unavailable', String(j.msg || '接口返回失败').slice(0, 160));
    const limits = j.data?.limits || j.limits || [];
    const windows = [];
    for (const l of limits) {
      if (l.type === 'TIME_LIMIT') {
        windows.push({ id: 'web', label: '联网搜索(月)', usedPercent: clampPct((num(l.currentValue) / num(l.usage)) * 100 || 0), resetsAt: toMs(l.nextResetTime) });
      } else if (num(l.percentage) !== null) {
        const label = l.unit === 6 ? '本周' : l.unit === 3 ? '5 小时' : `额度 ${l.unit ?? ''}`;
        windows.push({ id: `tok${l.unit}`, label, usedPercent: clampPct(num(l.percentage)), resetsAt: toMs(l.nextResetTime) });
      }
    }
    if (!windows.length) throw new ProviderError('unavailable', '没有找到套餐额度(可能未订阅 Coding Plan)');
    return { windows, plan: j.data?.level || null };
  },
});

const minimax = make({
  type: 'minimax', name: 'MiniMax Token Plan',
  fields: [...keyField('MINIMAX_API_KEY'), { key: 'region', label: '站点', options: ['cn', 'global'] }],
  async fetchData(key, f) {
    const base = f.region === 'global' ? 'https://www.minimax.io' : 'https://api.minimaxi.com';
    const j = checkHttp(await httpJson(`${base}/v1/token_plan/remains`, { headers: bearer(key) }));
    if (j.base_resp?.status_code) throw new ProviderError('bad_key', String(j.base_resp.status_msg).slice(0, 160));
    const windows = [];
    for (const m of j.model_remains || j.data?.model_remains || []) {
      for (const [prefix, label, endKey] of [['current_interval', '5 小时', 'end_time'], ['current_weekly', '本周', 'weekly_end_time']]) {
        const pct = num(m[`${prefix}_remaining_percent`]);
        const total = num(m[`${prefix}_total_count`]);
        const left = num(m[`${prefix}_usage_count`]); // 该接口里这个字段实际是"剩余次数"
        let used = null;
        if (pct !== null) used = 100 - pct;
        else if (total > 0 && left !== null) used = (1 - left / total) * 100;
        if (used !== null) windows.push({ id: `${m.model_name}:${prefix}`, group: m.model_name, label: `${m.model_name} · ${label}`, usedPercent: clampPct(used), resetsAt: toMs(m[endKey]) });
      }
    }
    if (!windows.length) throw new ProviderError('unavailable', '没有找到套餐额度');
    return { windows };
  },
});

const kimicode = make({
  type: 'kimicode', name: 'Kimi Code 套餐', fields: keyField('KIMI_API_KEY'),
  async fetchData(key) {
    const j = checkHttp(await httpJson('https://api.kimi.com/coding/v1/usages', { headers: bearer(key) }));
    const windows = [];
    const add = (id, label, d) => {
      const limit = num(d?.limit);
      const used = num(d?.used) ?? (num(d?.remaining) !== null ? limit - num(d.remaining) : null);
      if (limit > 0 && used !== null) windows.push({ id, label, usedPercent: clampPct((used / limit) * 100), resetsAt: toMs(d.resetTime || d.resetAt || d.reset_at) });
    };
    (j.limits || []).forEach((l, i) => {
      const w = l.window || {};
      const unit = String(w.timeUnit || '');
      const hours = /MINUTE/i.test(unit) ? w.duration / 60 : /HOUR/i.test(unit) ? w.duration : w.duration * 24;
      add(`limit${i}`, hours ? `${Math.round(hours)} 小时` : '短周期', l.detail || l);
    });
    add('week', '本周', j.usage);
    if (!windows.length) throw new ProviderError('unavailable', '没有找到套餐额度');
    return { windows };
  },
});

/** New API / One API 类中转站的额度;NovelAI 的中转站没有 NovelAI 接口时也用这个查 */
export async function newApiQuota(key, f) {
  const base = String(f.baseUrl || '').replace(/\/+$/, '').replace(/\/v1$/, '');
  if (!/^https?:\/\//.test(base)) throw new ProviderError('no_key', '请填写 http(s):// 开头的站点地址');
  const sub = checkHttp(await httpJson(`${base}/v1/dashboard/billing/subscription`, { headers: bearer(key) }));
  const end = new Date(Date.now() + 86400e3).toISOString().slice(0, 10);
  const start = new Date(Date.now() - 99 * 86400e3).toISOString().slice(0, 10);
  const use = checkHttp(await httpJson(`${base}/v1/dashboard/billing/usage?start_date=${start}&end_date=${end}`, { headers: bearer(key) }));
  const total = num(sub.hard_limit_usd);
  const used = (num(use.total_usage) || 0) / 100;
  if (total === null) throw new ProviderError('unavailable', '这个站点不支持额度查询接口');
  if (total >= 1e8) return { balances: [balance('已用', used, 'USD')], notes: ['此 Key 为无限额度'] };
  return {
    balances: [balance('剩余', total - used, 'USD', { ...purse, total, used })],
    windows: total > 0 ? [{ id: 'quota', label: '总额度', usedPercent: clampPct((used / total) * 100), resetsAt: null }] : [],
  };
}

const newapi = make({
  type: 'newapi', name: '中转站(New API / One API)',
  fields: [{ key: 'baseUrl', label: '站点地址', placeholder: 'https://api.example.com' }, ...keyField('OPENAI_API_KEY')],
  fetchData: newApiQuota,
});

const pick = (obj, pathText) => String(pathText || '').split('.').filter(Boolean).reduce((o, k) => (o == null ? o : o[k]), obj);

const custom = make({
  type: 'custom', name: '自定义接口',
  fields: [
    { key: 'url', label: '查询地址(GET,返回 JSON)', placeholder: 'https://…/balance' },
    ...keyField('MY_API_KEY'),
    { key: 'header', label: '认证头(默认 Authorization: Bearer {key})', placeholder: 'Authorization: Bearer {key}' },
    { key: 'balancePath', label: '余额字段路径', placeholder: 'data.balance' },
    { key: 'percentPath', label: '已用百分比字段路径(可选)', placeholder: 'data.used_percent' },
    { key: 'currency', label: '单位', placeholder: 'CNY' },
  ],
  async fetchData(key, f) {
    if (!/^https?:\/\//.test(f.url || '')) throw new ProviderError('no_key', '请填写 http(s):// 开头的查询地址');
    const [hName, ...rest] = String(f.header || 'Authorization: Bearer {key}').split(':');
    const j = checkHttp(await httpJson(f.url, { headers: { [hName.trim()]: rest.join(':').trim().replace('{key}', key) } }));
    const balances = [];
    const windows = [];
    const amount = num(pick(j, f.balancePath));
    if (f.balancePath && amount !== null) balances.push(balance('余额', amount, f.currency || '', purse));
    const pct = num(pick(j, f.percentPath));
    if (f.percentPath && pct !== null) windows.push({ id: 'pct', label: '额度', usedPercent: clampPct(pct), resetsAt: null });
    if (!balances.length && !windows.length) throw new ProviderError('unavailable', '按你填的字段路径没取到数字');
    return { balances, windows };
  },
});

export default [deepseek, zhipu, moonshot, kimicode, minimax, siliconflow, openrouter, newapi, custom];
