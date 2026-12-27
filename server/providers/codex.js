// Codex:通过官方 `codex app-server` 协议读取账号与额度
import fs from 'node:fs';
import path from 'node:path';
import { spawnTool, cleanEnv, findBinary, killTree } from '../exec.js';
import { HOME, PROBE_DIR } from '../store.js';
import { ProviderError, clampPct, num } from './common.js';

function rpc(bin, env, calls, timeoutMs = 60000) {
  return new Promise((resolve, reject) => {
    const child = spawnTool(bin, ['app-server'], { env, cwd: PROBE_DIR, stdio: ['pipe', 'pipe', 'ignore'] });
    const results = {};
    let buffer = '';
    let settled = false;
    const finish = (err) => {
      if (settled) return;
      settled = true;
      clearTimeout(timer);
      killTree(child);
      if (err) reject(err); else resolve(results);
    };
    const send = (msg) => child.stdin.write(JSON.stringify(msg) + '\n');
    // 额度拿到就算成功,附加信息超时不算失败
    const timer = setTimeout(() => finish(results.rate ? null : new ProviderError('unavailable', 'Codex 响应超时')), timeoutMs);
    child.on('error', (e) => finish(new ProviderError('unavailable', `无法启动 codex:${e.code || e.message}`)));
    child.on('exit', () => finish(results.rate ? null : new ProviderError('unavailable', 'codex 进程意外退出')));
    child.stdin.on('error', () => {});
    child.stdout.setEncoding('utf8').on('data', (chunk) => {
      buffer += chunk;
      let i;
      while ((i = buffer.indexOf('\n')) >= 0) {
        const line = buffer.slice(0, i);
        buffer = buffer.slice(i + 1);
        let msg;
        try { msg = JSON.parse(line); } catch { continue; }
        if (msg.id === 0) {
          send({ method: 'initialized' });
          calls.forEach(([name, method, params], n) => send({ id: n + 1, method, params }));
        } else if (typeof msg.id === 'number' && calls[msg.id - 1]) {
          results[calls[msg.id - 1][0]] = msg;
          if (Object.keys(results).length === calls.length) finish();
        }
      }
    });
    send({ id: 0, method: 'initialize', params: { clientInfo: { name: 'ai-quota', title: 'AI Quota', version: '1.0.0' } } });
  });
}

// 账号级的官方 token 数(含其他设备)。服务器以后可能只给最近一段,所以和上次记下的合并
function officialUsage(result, previous) {
  if (!result) return previous || null;
  const days = new Map((previous?.daily || []).map((d) => [d.day, d.tokens]));
  for (const b of result.dailyUsageBuckets || []) days.set(b.startDate, num(b.tokens) ?? 0);
  return {
    total: num(result.summary?.lifetimeTokens),
    daily: [...days].map(([day, tokens]) => ({ day, tokens })).sort((a, b) => b.day.localeCompare(a.day)),
  };
}

function windowFrom(w, idPrefix, namePrefix) {
  const mins = num(w.windowDurationMins);
  let label = '额度';
  if (mins === 300) label = '5 小时';
  else if (mins === 1440) label = '每日';
  else if (mins === 10080) label = '本周';
  else if (mins >= 40000) label = '本月';
  else if (mins) label = mins >= 2880 ? `${Math.round(mins / 1440)} 天` : `${Math.round(mins / 60)} 小时`;
  return {
    id: `${idPrefix}:${mins}`,
    label: namePrefix ? `${namePrefix} · ${label}` : label,
    usedPercent: clampPct(num(w.usedPercent) ?? 0),
    resetsAt: w.resetsAt ? w.resetsAt * 1000 : null,
    periodMs: mins ? mins * 60e3 : null,
  };
}

// 代号对照和 Codex 自己的叫法一致;Pro 按月费分三档,官方没有公布互相差几倍
const PLANS = {
  prolite: ['Pro', '100'], pro: ['Pro', '200'], promax: ['Pro', '500'],
  team: ['Business'], self_serve_business_usage_based: ['Business'], self_serve_business_prolite: ['Business Premium'],
  business: ['Enterprise'], ent26: ['Enterprise'],
};

export function planOf(planType) {
  const raw = String(planType || '').toLowerCase();
  if (!raw || raw === 'unknown') return { plan: null, scale: null };
  const [plan, scale] = PLANS[raw] || [raw.startsWith('enterprise') ? 'Enterprise' : raw.split('_').filter(Boolean).map((w) => w[0].toUpperCase() + w.slice(1)).join(' ')];
  return { plan, scale: scale || null };
}

export default {
  type: 'codex',
  name: 'Codex',
  login: true,
  fields: [{ key: 'configDir', label: 'CODEX_HOME 目录(留空=新建独立目录)', placeholder: '例如 C:\\Users\\你\\.codex' }],
  defaultDir: () => path.join(HOME, '.codex'),

  async query(account, ctx) {
    const bin = findBinary('codex', ctx.settings.binaries.codex);
    if (!bin) throw new ProviderError('not_installed', '没找到 codex 命令(请安装 Codex 桌面版或 CLI)');
    const dir = account.fields?.configDir;
    if (dir) fs.mkdirSync(dir, { recursive: true });
    const env = cleanEnv(dir ? { CODEX_HOME: dir } : {});
    const r = await rpc(bin, env, [
      ['account', 'account/read', { refreshToken: false }],
      ['rate', 'account/rateLimits/read', {}],
      ['usage', 'account/usage/read', null],
    ]);
    const acct = r.account?.result?.account;
    if (!acct) throw new ProviderError('signed_out', '未登录');
    if (acct.type !== 'chatgpt') throw new ProviderError('unavailable', '当前是 API Key 登录,没有订阅额度');
    const rate = r.rate?.result;
    if (!rate) {
      const msg = r.rate?.error?.message || '';
      if (/401|unauthor|token|log ?in/i.test(msg)) throw new ProviderError('signed_out', '登录已过期');
      throw new ProviderError(/429|rate/i.test(msg) ? 'rate_limited' : 'unavailable', msg.slice(0, 160) || '没有拿到额度');
    }
    const chatgptId = r.account.result.workspaceRouting?.chatgptAccountId || rate.accountId || '';
    const windows = [];
    const balances = [];
    const sets = Object.values(rate.rateLimitsByLimitId || {});
    for (const set of sets.length ? sets : [rate.rateLimits]) {
      const prefix = set.limitId === 'codex' ? '' : set.limitName || set.limitId;
      for (const key of ['primary', 'secondary']) {
        if (set[key]) windows.push({ ...windowFrom(set[key], `${set.limitId}:${key}`, prefix), ...prefix && { group: set.limitId } });
      }
      if (set.limitId === 'codex' && set.credits?.hasCredits) {
        balances.push({ id: 'credits', label: '附加积分', amount: num(set.credits.balance), currency: set.credits.unlimited ? '无限' : '积分' });
      }
    }
    const notes = [];
    const reset = rate.rateLimitResetCredits;
    if (reset?.availableCount) {
      // 最早到期的那张重置券什么时候作废,过期就白给了
      const ends = (reset.credits || []).filter((c) => c.status === 'available' && c.expiresAt).map((c) => c.expiresAt);
      const until = ends.length ? new Date(Math.min(...ends) * 1000) : null;
      notes.push(`可用的限额重置次数:${reset.availableCount}${until ? `,最早 ${until.getMonth() + 1}月${until.getDate()}日到期` : ''}`);
    }
    const summary = r.usage?.result?.summary;
    if (summary?.lifetimeTokens) notes.push(`官方累计 token:${(summary.lifetimeTokens / 1e6).toFixed(1)}M`);
    const planType = rate.rateLimits?.planType || acct.planType;
    const key = `codex:${acct.email}|${chatgptId}`;
    const previous = ctx.previous?.identity?.key === key ? ctx.previous.official : null;
    return {
      ...planOf(planType),
      identity: { key, email: acct.email },
      windows, balances, notes,
      official: officialUsage(r.usage?.result, previous),
    };
  },

  loginCommand(account, ctx) {
    const bin = findBinary('codex', ctx.settings.binaries.codex);
    if (!bin) throw new ProviderError('not_installed', '没找到 codex 命令');
    const dir = account.fields?.configDir;
    if (dir) fs.mkdirSync(dir, { recursive: true });
    return {
      title: `登录 ${account.label}`,
      bin,
      args: ['login'],
      env: dir ? { CODEX_HOME: dir } : {},
      tips: [`正在为「${account.label}」登录 ChatGPT 账号。`, '浏览器里登着别的号时,请用无痕窗口打开下面的链接。'],
    };
  },
};
