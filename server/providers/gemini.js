// Gemini App(网页版和桌面版共用的额度,和反重力分开):没有官方接口。
// 做法是在单独一份浏览器配置里由用户自己登录,之后打开官方用量页,看页面自己拿到了什么。
import fs from 'node:fs';
import path from 'node:path';
import { readPage, profileBusy, findBrowser, signIn, signingIn } from '../browser.js';
import { DATA_DIR } from '../store.js';
import { ProviderError, clampPct, num } from './common.js';

const pageUrl = () => process.env.AIQ_GEMINI_URL || 'https://gemini.google.com/usage';
const profileOf = (account) => path.join(account.fields.configDir, 'edge');
const HOUR = 3600e3;

const KINDS = {
  five_hour: { id: 'five_hour', label: '当前用量 · 5 小时', periodMs: 5 * HOUR },
  week: { id: 'week', label: '本周', periodMs: 7 * 24 * HOUR },
};
const window_ = (kind, usedPercent, resetsAt) => ({ ...KINDS[kind], usedPercent: clampPct(usedPercent), resetsAt: resetsAt || null });
const inOrder = (windows) => windows.sort((a, b) => a.periodMs - b.periodMs);

/** 带用量数据的请求:页面本身(数据直接嵌在里面),以及它之后可能发的两种查询 */
export const wanted = (url) => url.pathname.endsWith('/usage')
  || url.pathname.endsWith('/executeQuery')
  || (url.pathname.endsWith('/batchexecute') && (url.searchParams.get('rpcids') || '').split(',').includes('qpEbW'));

function findAll(node, key, out = []) {
  if (!node || typeof node !== 'object') return out;
  if (Object.hasOwn(node, key)) out.push(node[key]);
  for (const child of Object.values(node)) findAll(child, key, out);
  return out;
}

// 档位代号取自 Gemini 网页自己的代码:NEON 是低一档的 Ultra,HELIUM 是 Plus;倍率是官方写的“AI Pro 的几倍”
const TIERS = { TIER0: ['Free'], TIER_HELIUM: ['Plus'], TIER1: ['Pro'], TIER_NEON: ['Ultra', '5x'], TIER2: ['Ultra', '20x'] };

// GraphQL 写法:…getUsageInfo.pools[{ poolType, percentageUsed: 0~1, gxu.windowRefreshesAt }]
function fromQuery(json) {
  // 页面里可能有好几份:有的只带剩余点数、没有百分比,读错那份会显示成“没用过”
  const found = findAll(json, 'getUsageInfo').filter(Boolean);
  const info = found.find((i) => i.pools?.some((p) => 'percentageUsed' in p || p.gxu)) || found[0];
  if (!info) return findAll(json, 'viewer').includes(null) ? { signedOut: true } : null;
  const windows = [];
  for (const pool of info.pools || []) {
    const kind = { GXU_FIVE_HOURLY: 'five_hour', GXU_WEEKLY: 'week' }[pool.poolType];
    const used = num(pool.percentageUsed ?? 0); // 一点没用时接口会省略这个字段
    if (kind && used !== null) windows.push(window_(kind, used * 100, Date.parse(pool.gxu?.windowRefreshesAt) || null));
  }
  const [plan = null, scale = null] = TIERS[info.subscriptionTier] || [];
  return windows.length ? { windows: inOrder(windows), plan, scale } : null;
}

// batchexecute 写法:每行 [[_, 类型, _], 单位, 已用百分比, [重置时间秒], …],类型 2 是按算力算的那两条
function fromRpc(text, now) {
  for (const line of text.split('\n')) {
    if (!line.startsWith('[')) continue;
    let frames;
    try { frames = JSON.parse(line); } catch { continue; }
    for (const frame of frames) {
      if (frame?.[0] !== 'wrb.fr' || frame[1] !== 'qpEbW' || typeof frame[2] !== 'string') continue;
      let rows;
      try { rows = JSON.parse(frame[2])[0]; } catch { continue; }
      const meters = (Array.isArray(rows) ? rows : [])
        .filter((r) => r?.[0]?.[1] === 2 && num(r[2]) !== null)
        .map((r) => ({ used: num(r[2]), resetsAt: num(r[3]?.[0]) ? num(r[3][0]) * 1000 : null }))
        .sort((a, b) => (a.resetsAt ?? Infinity) - (b.resetsAt ?? Infinity));
      if (!meters.length) continue;
      const kinds = meters.length > 1 ? ['five_hour', 'week'] : [meters[0].resetsAt - now <= 6 * HOUR ? 'five_hour' : 'week'];
      return { windows: inOrder(meters.slice(0, 2).map((m, i) => window_(kinds[i], m.used, m.resetsAt))), plan: null };
    }
  }
  return null;
}

// 没登录时页面不一定跳到登录域名,可能只是摆一个“登录”按钮
const loggedOut = (page) => page.host === 'accounts.google.com' || (page.signIn && !page.account);

// 页面源码里预先嵌好的查询结果:<script data-bg3-relay-preload>{ events: [{ chunk: "<JSON 字符串>" }] }</script>
function fromPage(html) {
  const streams = new Map(); // 一个结果分好几段写进页面,按 id 接起来才是完整的 JSON
  for (const [, script] of html.matchAll(/<script\b[^>]*\bdata-bg3-relay-preload\b[^>]*>([\s\S]*?)<\/script>/g)) {
    try {
      for (const event of JSON.parse(script).events || []) {
        if (typeof event.chunk === 'string') streams.set(event.id, (streams.get(event.id) || '') + event.chunk);
      }
    } catch {}
  }
  const results = [];
  for (const text of streams.values()) {
    try { results.push(JSON.parse(text)); } catch {}
  }
  const result = fromQuery(results);
  return result?.windows ? result : null; // 是不是没登录,由页面上有没有“登录”按钮来定
}

export function parseResponse(body, now = Date.now()) {
  if (body.startsWith('<')) return fromPage(body);
  if (body.includes('"wrb.fr"')) return fromRpc(body, now);
  try { return fromQuery(JSON.parse(body.replace(/^\)\]\}'/, ''))); } catch { return null; }
}

// 兜底:页面上的字。「重置时间:5:29」是最近的下一个 5:29,「12月27日15:29」带日期
function resetFrom(text, now) {
  const m = /重置时间[:：]\s*(?:(\d{1,2})月(\d{1,2})日)?\s*(\d{1,2}):(\d{2})/.exec(text);
  if (!m) return null;
  const at = new Date(now);
  if (m[1]) at.setMonth(Number(m[1]) - 1, Number(m[2]));
  at.setHours(Number(m[3]), Number(m[4]), 0, 0);
  if (at.getTime() < now - HOUR) {
    if (m[1]) at.setFullYear(at.getFullYear() + 1);
    else at.setDate(at.getDate() + 1);
  }
  return at.getTime();
}

export function parseText(text, now = Date.now()) {
  const marks = [['five_hour', /当前用量|Current usage/i], ['week', /每周限额|Weekly limit/i]]
    .map(([kind, pattern]) => ({ kind, at: text.search(pattern) }))
    .filter((m) => m.at >= 0)
    .sort((a, b) => a.at - b.at);
  const windows = [];
  marks.forEach((mark, i) => {
    const block = text.slice(mark.at, marks[i + 1]?.at ?? mark.at + 200);
    const used = /已使用\s*(\d+(?:\.\d+)?)\s*%|(\d+(?:\.\d+)?)\s*%\s*used/i.exec(block);
    if (used) windows.push(window_(mark.kind, Number(used[1] ?? used[2]), resetFrom(block, now)));
  });
  return windows.length ? inOrder(windows) : null;
}

// 认不出数据时记一笔页面发过哪些请求(只有地址,没有内容),方便跟着页面改版
function note(page) {
  try {
    fs.appendFileSync(path.join(DATA_DIR, 'gemini.log'), `${new Date().toISOString()} 没认出用量数据 host=${page.host}\n  ${page.requests.slice(0, 40).join('\n  ')}\n`);
  } catch {}
}

export default {
  type: 'gemini',
  name: 'Gemini',
  login: true,
  isolated: true, // 只能在本工具自己的浏览器配置里登录,没有“本机当前账号”可用
  fields: [{ key: 'configDir', label: '浏览器配置目录' }],

  async query(account) {
    if (!findBrowser()) throw new ProviderError('not_installed', '没找到 Edge 浏览器');
    const dir = account.fields?.configDir && profileOf(account);
    // 没登录过就根本不去打开 Google 的页面
    if (!dir || !fs.existsSync(dir)) throw new ProviderError('signed_out', '还没登录:点“登录”,在弹出的浏览器窗口里登你的 Google 账号');
    if (signingIn(dir) || profileBusy(dir)) throw new ProviderError('unavailable', '登录窗口还开着,关掉它就开始查询');

    const page = await readPage(dir, pageUrl(), { wanted, parse: parseResponse, stop: loggedOut });
    if (!page.value?.windows && (loggedOut(page) || page.value?.signedOut)) throw new ProviderError('signed_out', '未登录或登录已过期');
    const windows = page.value?.windows || parseText(page.text);
    if (!windows) {
      note(page);
      const error = new ProviderError('unavailable', '用量页没给出认得的数据(可能页面改版了),详情看数据目录里的 gemini.log');
      throw Object.assign(error, { retryAfter: 30 }); // 重开一次页面不便宜,隔久一点
    }
    const email = /[\w.+-]+@[\w-]+(?:\.[\w-]+)+/.exec(page.account)?.[0] || '';
    return {
      plan: page.value?.plan || null,
      scale: page.value?.scale || null,
      identity: email ? { key: `gemini:${email}`, email } : null,
      windows, balances: [], notes: [],
    };
  },

  openLogin: (account, onClose) => signIn(profileOf(account), pageUrl(), onClose),
};
