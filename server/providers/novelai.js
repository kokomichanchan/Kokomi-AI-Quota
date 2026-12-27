// NovelAI 官方、Takoma 和其他兼容 NovelAI 接口的中转站:都是 GET /user/subscription,只查账号,不出图、不花额度。
// 登录码的整理办法和 Takoma 多出来的字段,都对着真账号核过
import { newApiQuota } from './apikey.js';
import { addLegacy, openWeb } from './takomaweb.js';
import { ProviderError, clampPct, num, shortHash, httpJson, checkHttp } from './common.js';

const OFFICIAL = 'https://image.novelai.net';
const TAKOMA = 'https://api.takoma.app';
const TIERS = ['Free', 'Tablet', 'Scroll', 'Opus'];
const IMAGE = 26; // Takoma:一张标准图(1024×1024、23 步)折 26 点,它自己的页面也这么换算
const FOREVER = Date.UTC(2100, 0, 1);
const DAY = 86400e3;
const BAD_CODE = 'Takoma 登录码格式不对,应该是 XXXX-XXXX-XXXX-XXXX';

const plain = (v) => String(v || '').normalize('NFKC').trim().replace(/^(?:bearer[\s:]+)+/i, '');

/** Takoma 登录码整理成 XXXX-XXXX-XXXX-XXXX:大小写、空格、横杠、全角都不影响。不是登录码返回空(字母表里没有 I、O、0、1) */
export function takomaCode(value) {
  const v = plain(value).replace(/[^A-Za-z0-9]/g, '').toUpperCase();
  return /^[A-HJ-NP-Z2-9]{16}$/.test(v) ? v.match(/.{4}/g).join('-') : '';
}

/** 填的内容 → 查哪里、用什么密钥。认不出来就不发:免得把一家的密钥发给另一家 */
export function siteOf(fields = {}) {
  const key = plain(fields.apiKey);
  const chosen = fields.site || ''; // 表单里选的登录方式;没有就看密钥的样子
  if (!key) throw new ProviderError('no_key', { takoma: '还没填 Takoma 登录码', official: '还没填 API Token' }[chosen] || '还没填 Key');
  const typed = ['takoma', 'official'].includes(chosen) ? '' : String(fields.baseUrl || '').trim();
  const code = takomaCode(key);
  if (chosen === 'takoma' && !code) throw new ProviderError('bad_key', BAD_CODE);
  if (chosen === 'official' && (code || !/^(?:pst-|eyJ)/.test(key))) throw new ProviderError('bad_key', code ? '这是 Takoma 登录码,登录方式要选「Takoma 中转」' : 'NovelAI 的 API Token 以 pst- 开头');
  if (chosen === 'relay' && !typed) throw new ProviderError('no_key', '还没填中转站地址');
  if (!typed) {
    if (code) return { site: 'takoma', base: TAKOMA, key: code };
    if (/^(?:pst-|eyJ)/.test(key)) return { site: 'official', base: OFFICIAL, key };
    throw new ProviderError('bad_key', '认不出这个密钥:NovelAI 的以 pst- 开头,Takoma 登录码是 16 位(没有 I、O、0、1),别的中转站还要填地址');
  }
  let url;
  try { url = new URL(/^https?:\/\//i.test(typed) ? typed : `https://${typed}`); } catch { throw new ProviderError('no_key', '中转站地址不对,应该像 https://api.example.com'); }
  if (/(^|\.)takoma\.app$/i.test(url.hostname)) {
    if (!code) throw new ProviderError('bad_key', BAD_CODE);
    return { site: 'takoma', base: TAKOMA, key: code };
  }
  const base = (url.origin + url.pathname).replace(/\/+$/, '').replace(/\/(?:ai\/generate-image|user\/subscription)$/, '');
  return { site: /(^|\.)novelai\.net$/i.test(url.hostname) ? 'official' : 'relay', base, key };
}

const day = (ms) => { const d = new Date(ms); return `${d.getFullYear()}-${String(d.getMonth() + 1).padStart(2, '0')}-${String(d.getDate()).padStart(2, '0')}`; };
const ms = (v) => { const n = num(v); return n > 0 ? (n > 1e12 ? n : n * 1000) : null; };
const count = (credits) => Math.floor(credits / IMAGE);
const FULL = 1730; // 官方:满格约 1,730 张,同样按标准图算(journal.novelai.net/opus-usage-limit-explained)。Takoma 的 100% 正好是它的 5 倍
const images = (percent) => `约 ${Math.round((percent * FULL) / 100).toLocaleString('en-US')} 张`;

/** 官方的 V5 用量:percent 是还剩多少,匀速回升,每 timeUntilNextPercent 秒涨 1% */
function officialV5(u, now, site) {
  const left = num(u?.percent);
  if (left === null) return null;
  const step = num(u.timeUntilNextPercent);
  return {
    id: 'v5', label: 'V5 额度', usedPercent: clampPct(u.isNegative ? 100 : 100 - left), resetsAt: null,
    fullAt: left < 100 && step > 0 ? now + (100 - left) * step * 1000 : null,
    perDay: step > 0 ? DAY / 1000 / step : null, // 每天恢复百分之几;实测 step 是固定值,不是倒计时
    // 别的中转站也许改过总量,不替它换算
    ...site === 'official' ? { detail: images(u.isNegative ? 0 : left), perDayText: step > 0 ? images(DAY / 1000 / step) : '' } : {},
  };
}

const until = (t) => (t && t < FOREVER ? `${day(t)} 起到期` : '');

/** Takoma 的 Anlas 有有效期,过期后还能用几天(宽限),到点清零。只说最早没的那一批 */
function anlasDue(list, whole, now) {
  const left = (Array.isArray(list) ? list : [])
    .map((x) => ({ amount: num(x?.amount), ends: ms(x?.expires_at), last: ms(x?.grace_ends_at) || ms(x?.expires_at) }))
    .filter((x) => x.amount > 0 && x.last > now && x.last < FOREVER).sort((a, b) => a.last - b.last)[0];
  if (!left) return '';
  const part = left.amount < whole ? `其中 ${left.amount.toLocaleString('en-US')} ` : '';
  return left.ends <= now ? `${part}已过有效期,宽限到 ${day(left.last)},之后清零` : `${part}${day(left.ends)} 到期`;
}

/** Takoma 的 V5 能量:会恢复的是套餐,一次性的是额度包 */
function takomaV5(n5, now) {
  const out = { windows: [], balances: [] };
  for (const b of Array.isArray(n5?.buckets) ? n5.buckets : []) {
    const left = num(b?.available_credits);
    const total = num(b?.total_credits);
    if (left === null) continue;
    if (b.mode === 'oneshot') {
      if (count(left) > 0) out.balances.push({ id: 'pack', label: '额度包', amount: count(left), currency: '张', due: until(ms(b.next_expires_at)) });
      continue;
    }
    if (!(total > 0)) continue;
    const daily = num(b.daily_recovery_credits);
    const missing = total - left - (num(b.reserved_credits) || 0);
    // 百分比的取整和 Takoma 页面一样:往下取整,还够一张图就至少 1%
    const percent = Math.max(left >= IMAGE ? 1 : 0, Math.min(100, Math.floor((left * 100) / total)));
    out.windows.push({
      id: 'v5', label: 'V5 额度', usedPercent: 100 - percent, resetsAt: null,
      detail: `约 ${count(left).toLocaleString('en-US')} 张`,
      fullAt: daily > 0 && missing > 0 ? now + (missing / daily) * DAY : null,
      perDay: daily > 0 ? (daily * 100) / total : null,
      perDayText: daily > 0 ? `约 ${Math.round(daily / IMAGE).toLocaleString('en-US')} 张` : '',
    });
  }
  return out;
}

const isSubscription = (j) => !!j && typeof j === 'object' && (num(j.tier) !== null || !!j.trainingStepsLeft || !!j.takoma);

export function readSubscription(j, site, now = Date.now()) {
  if (!isSubscription(j)) throw new ProviderError('unavailable', '返回的内容不是 NovelAI 的订阅信息');
  const tk = j.takoma && typeof j.takoma === 'object' ? j.takoma : null;
  const { windows, balances } = takomaV5(tk?.n5_balance, now);
  if (!windows.length && !balances.length) {
    const w = officialV5(j.usage, now, site);
    if (w) windows.push(w);
  }
  // 旧模型额度包:单独兑换的,按整张算。套餐里每天免计的张数这个接口不给
  const old = num(tk?.legacy_balance?.available_credits);
  if (old > 0) balances.push({ id: 'legacy', label: '旧模型额度包', amount: old, currency: '张', due: until(ms(tk.legacy_balance.next_expires_at)) });
  const steps = j.trainingStepsLeft || {};
  const given = num(steps.fixedTrainingStepsLeft);
  const bought = num(steps.purchasedTrainingSteps);
  if (given !== null || bought !== null) {
    const amount = (given || 0) + (bought || 0);
    const due = anlasDue(tk?.anlas_expiry, amount, now);
    const large = num(tk?.anlas_breakdown?.large_only);
    balances.push({
      id: 'anlas', label: 'Anlas', amount, currency: 'Anlas',
      detail: site === 'official' && bought > 0 ? `订阅送的 ${(given || 0).toLocaleString('en-US')} · 购买的 ${bought.toLocaleString('en-US')}`
        : large > 0 ? `大图专用 ${large.toLocaleString('en-US')}` : '',
      due, // 日期只在主页面显示,悬浮窗不放
    });
  }
  const paid = tk?.api_anlas_continuation;
  const notes = [];
  if (paid === false) notes.push('额度用完自动扣 Anlas:关');
  if (paid === true) notes.push('注意:额度用完会自动扣 Anlas,想关要找 Takoma 客服');
  const ends = ms(j.expiresAt);
  const lapsed = j.active === false || (ends && ends <= now);
  if (ends >= FOREVER) notes.push('长期有效');
  else if (ends && (num(j.tier) || tk)) notes.push(lapsed ? `${day(ends)} 已到期` : `本期到 ${day(ends)}`);
  const tier = tk ? (typeof tk.tier_name === 'string' ? tk.tier_name.trim() : '') : TIERS[num(j.tier)];
  return { plan: tier || null, windows, balances, notes };
}

const TAKOMA_ERRORS = { E_AUTH_INVALID: '登录码无效、已冻结或已吊销', E_API_TIER_FORBIDDEN: '当前套餐不含兼容 API,查不了额度' };

export default {
  type: 'novelai', name: 'NovelAI', pick: 'NovelAI(含 Takoma 等中转站)', login: false,
  fields: [
    // 三种登录方式,选哪个就只显示它要填的;looks:粘进来的一看就是另一家的,自动切过去
    { key: 'site', label: '登录方式', tabs: [
      { id: 'official', name: 'NovelAI 官方', hint: '只查订阅档位、V5 额度和 Anlas,不出图。', looks: '^\\s*(?:pst-|eyJ)' },
      { id: 'takoma', name: 'Takoma 中转', hint: '登录码可在 Takoma 网页查看。只查套餐和额度,不出图。', looks: '^[\\s-]*(?:[A-HJ-NP-Z2-9][\\s-]*){16}$' },
      { id: 'relay', name: '其他中转站', hint: '先按 NovelAI 的接口查,没有就按 New API / One API 的格式查。' },
    ], start: 'takoma' },
    { key: 'baseUrl', label: '中转站地址', placeholder: 'https://api.example.com', only: 'relay' },
    {
      key: 'apiKey', label: 'Key', secret: true, per: {
        official: { label: 'API Token', placeholder: 'pst- 开头,在 NovelAI 网页「设置 → 账号」里生成' },
        takoma: { label: 'Takoma 登录码', placeholder: 'XXXX-XXXX-XXXX-XXXX,大小写、空格和横杠不影响' },
        relay: { label: '中转站的 Key', placeholder: '站点给你的 Key' },
      },
    },
  ],
  /** 保存前整理:记下是哪种登录方式,用不上的地址不留 */
  tidy(fields) {
    if (!fields.site) { try { fields.site = siteOf(fields).site; } catch { fields.site = fields.baseUrl ? 'relay' : 'official'; } }
    if (fields.site !== 'relay') delete fields.baseUrl;
  },
  /** 已保存的密钥给人看的样子 */
  keyHint: (key) => { const code = takomaCode(key); return code ? `${code.slice(0, 4)}-…-${code.slice(-4)}` : ''; },
  /** Takoma 有自己的 logo */
  logoOf(fields) {
    if (fields?.site === 'takoma') return 'takoma';
    try { return siteOf(fields).site === 'takoma' ? 'takoma' : ''; } catch { return ''; }
  },
  /** 没起名字时用哪个 */
  nameOf(fields) {
    if (fields?.site === 'takoma') return 'Takoma';
    try { return { takoma: 'Takoma', official: 'NovelAI', relay: 'NovelAI 中转站' }[siteOf(fields).site]; } catch { return 'NovelAI'; }
  },
  /** 可选的网页登录(看旧模型今日张数):只有 Takoma 有 */
  web(account) {
    try { return siteOf(account.fields).site === 'takoma'; } catch { return false; }
  },
  openLogin: openWeb,
  async query(account, ctx) {
    const { site, base, key } = siteOf(account.fields);
    const res = await httpJson(`${base}/user/subscription`, { headers: { Authorization: `Bearer ${key}` } });
    const told = TAKOMA_ERRORS[res.json?.error_code];
    if (told) throw new ProviderError('bad_key', told);
    if (res.status === 401) throw new ProviderError('bad_key', '密钥无效或已过期(HTTP 401)');
    const identity = { key: `novelai:${shortHash(`${base}|${key}`)}`, email: `${site === 'takoma' ? '登录码' : 'Key'} …${key.slice(-4)}` };
    // 别的中转站各有各的接口:没有 NovelAI 这个的(404,或者回了一张网页),按 New API / One API 的格式再查
    if (site === 'relay' && ([404, 405].includes(res.status) || (res.status === 200 && !isSubscription(res.json)))) {
      try {
        return { plan: null, windows: [], balances: [], notes: [], ...await newApiQuota(key, { baseUrl: base }), identity };
      } catch (e) {
        if (['bad_key', 'rate_limited'].includes(e.code)) throw e;
        throw new ProviderError('unavailable', '这个中转站查不到额度:NovelAI 和 New API 两种接口都没有');
      }
    }
    const snapshot = { ...readSubscription(checkHttp(res), site), identity };
    if (site === 'takoma' && account.web) await addLegacy(snapshot, account, res.json.takoma?.tier_benefits?.entitlement?.id, ctx?.previous);
    return snapshot;
  },
};
