// Claude:只调用官方 claude 命令(auth status / /usage),不读取也不使用任何令牌
import fs from 'node:fs';
import path from 'node:path';
import { run, cleanEnv, findBinary } from '../exec.js';
import { HOME, PROBE_DIR, NO_HOOKS_PATH } from '../store.js';
import { ProviderError, clampPct } from './common.js';

const MONTHS = { jan: 0, feb: 1, mar: 2, apr: 3, may: 4, jun: 5, jul: 6, aug: 7, sep: 8, oct: 9, nov: 10, dec: 11 };

function wallClock(ts, timeZone) {
  const parts = new Intl.DateTimeFormat('en-US', {
    timeZone, hourCycle: 'h23', year: 'numeric', month: 'numeric', day: 'numeric', hour: 'numeric', minute: 'numeric',
  }).formatToParts(ts);
  const get = (t) => Number(parts.find((p) => p.type === t).value);
  return { y: get('year'), mo: get('month') - 1, d: get('day'), h: get('hour') % 24, mi: get('minute') };
}

function zonedToUtc(y, mo, d, h, mi, timeZone) {
  const target = Date.UTC(y, mo, d, h, mi);
  let guess = target;
  for (let i = 0; i < 2; i++) {
    const w = wallClock(guess, timeZone);
    guess += target - Date.UTC(w.y, w.mo, w.d, w.h, w.mi);
  }
  return guess;
}

/** "Dec 27, 3:20am (Europe/London)" / "3am" → 时间戳 */
export function parseReset(text, now = Date.now()) {
  if (!text) return null;
  const m = /^(?:([A-Za-z]{3})[a-z]*\s+(\d{1,2})(?:,\s*(\d{4}))?(?:,|\s+at)?\s+)?(\d{1,2})(?::(\d{2}))?\s*([ap])m(?:\s*\(([^)]+)\))?/i.exec(text.trim());
  if (!m) return null;
  const [, mon, day, year, hour, min, ap, zone] = m;
  const timeZone = zone || Intl.DateTimeFormat().resolvedOptions().timeZone;
  try {
    const today = wallClock(now, timeZone);
    const h = (Number(hour) % 12) + (ap.toLowerCase() === 'p' ? 12 : 0);
    const mi = Number(min || 0);
    if (mon) {
      let y = year ? Number(year) : today.y;
      let ts = zonedToUtc(y, MONTHS[mon.toLowerCase()], Number(day), h, mi, timeZone);
      if (!year && ts < now - 2 * 86400e3) ts = zonedToUtc(y + 1, MONTHS[mon.toLowerCase()], Number(day), h, mi, timeZone);
      return ts;
    }
    let ts = zonedToUtc(today.y, today.mo, today.d, h, mi, timeZone);
    if (ts < now - 60e3) ts = zonedToUtc(today.y, today.mo, today.d + 1, h, mi, timeZone);
    return ts;
  } catch {
    return null;
  }
}

function windowFor(label) {
  if (/^current session$/i.test(label)) return { id: 'session', label: '5 小时', periodMs: 5 * 3600e3 };
  const week = /^current week(?:\s*\((.+)\))?$/i.exec(label);
  if (week) {
    const scope = week[1] || 'all models';
    if (/all models/i.test(scope)) return { id: 'week', label: '本周 · 全部模型', periodMs: 7 * 86400e3 };
    return { id: 'week:' + scope.toLowerCase(), label: `本周 · ${scope.replace(/\s*only$/i, '')}`, periodMs: 7 * 86400e3 };
  }
  return { id: label.toLowerCase(), label, periodMs: null };
}

export function parseUsageText(text) {
  const windows = [];
  const balances = [];
  const notes = [];
  for (const line of String(text).split(/\r?\n/)) {
    let m = /^\s*([^:]+?):\s*(\d+(?:\.\d+)?)%\s*used(?:\s*[·•]\s*resets?\s+(.+?))?\s*$/i.exec(line);
    if (m) {
      windows.push({ ...windowFor(m[1].trim()), usedPercent: clampPct(Number(m[2])), resetsAt: parseReset(m[3]) });
      continue;
    }
    m = /^\s*(extra usage[^:]*):\s*\$([\d,.]+)\s*(?:\/|of)\s*\$([\d,.]+)/i.exec(line);
    if (m) {
      const used = Number(m[2].replace(/,/g, ''));
      const total = Number(m[3].replace(/,/g, ''));
      balances.push({ id: 'extra', label: '额外用量(已花 / 上限)', amount: total - used, total, used, currency: 'USD' });
      continue;
    }
    m = /^Last (24h|7d)\s*·\s*([\d,]+) requests?\s*·\s*([\d,]+) sessions?/i.exec(line.trim());
    if (m) notes.push(`${m[1] === '24h' ? '近 24 小时' : '近 7 天'}:${m[2]} 次请求 · ${m[3]} 个会话(仅本机)`);
  }
  return { windows, balances, notes };
}

// Max 20x 现已改名 Ultra,Max 5x 改叫 Max;接口返回的档位代号没变。
// 倍率照官网现在写的每周用量(Pro 的几倍):代号里还是 20x 的 Ultra 如今是 10x
const TIERS = { max_5x: { plan: 'Max', scale: '5x' }, max_20x: { plan: 'Ultra', scale: '10x' } };
const KINDS = { claude_free: 'free', claude_pro: 'pro', claude_max: 'max', claude_team: 'team', claude_enterprise: 'enterprise' };

/**
 * auth status 报的档位是登录那一刻存下的,之后升级降级都不会变;
 * claude 自己定期更新的账号资料(profile)才是现在的,确认是同一个账号就以它为准
 */
export function planOf(auth, profile = null) {
  let raw = String((/^(max_)?other$/.test(auth.planTier || '') ? '' : auth.planTier) || auth.subscriptionType || '');
  const now = profile && auth.orgId && profile.organizationUuid === auth.orgId ? profile : null;
  const kind = KINDS[now?.organizationType];
  if (kind && kind !== 'max') raw = kind;
  else if (kind && now.organizationRateLimitTier) raw = /max_\d+x$/.exec(now.organizationRateLimitTier)?.[0] || kind;
  if (TIERS[raw]) return TIERS[raw];
  if (kind && raw === kind && now.planDisplayName) return { plan: String(now.planDisplayName), scale: null };
  const words = raw.split('_').filter(Boolean);
  const scale = words.find((w) => /^\d+x$/i.test(w)) || null;
  return { plan: words.filter((w) => w !== scale).map((w) => w[0].toUpperCase() + w.slice(1)).join(' ') || null, scale };
}

/**
 * 问一次 /usage。限流时 CLI 的正文里什么都不说,只有调试日志写着接口回了几号、要等多少秒,
 * 所以让它写一份日志,看完就删
 */
async function askUsage(bin, account, env) {
  const args = ['-p', '/usage', '--output-format', 'json', '--no-session-persistence', '--strict-mcp-config', '--settings', NO_HOOKS_PATH];
  const log = path.join(PROBE_DIR, `usage-${account.id}.log`);
  const options = { env, cwd: PROBE_DIR, timeoutMs: 90000 };
  let res = await run(bin, [...args, '--debug-file', log], options);
  if (/unknown option/i.test(res.stderr)) res = await run(bin, args, options); // 旧版 CLI 没有这个参数
  let debug = '';
  try { debug = fs.readFileSync(log, 'utf8'); } catch {}
  try { fs.rmSync(log, { force: true }); } catch {}
  return { ...res, refusal: parseRefusal(debug), lost: lostLogin(debug) };
}

/** 调试日志里的拒绝:{ status, waitSeconds };没有被拒返回 null */
export function parseRefusal(debug) {
  const status = /Failed to load usage data:.*?status code (\d{3})/.exec(debug)?.[1] ?? /fetchUtilization: (\d{3}) remembered/.exec(debug)?.[1];
  if (!status) return null;
  const wait = /not asking again for (\d+)s/.exec(debug)?.[1];
  return { status: Number(status), waitSeconds: wait ? Number(wait) : null };
}

/**
 * 登录失效了没有。auth status 只看本机存着登录就说登着,而额度接口碰到失效的登录回的也是 429,
 * 看着和限流一样;要看日志里续期是不是被官网退回、别的接口是不是都回 401
 */
export const lostLogin = (debug) => /oauth\/token,\s*status=40[01]\b/.test(debug) && /(?:HTTP|status code|fetch failed:?) \(?401\b/i.test(debug);

/** claude 存在本机的资料:账号档位、功能开关这些,登录令牌不在这个文件里 */
function savedOf(account) {
  try { return JSON.parse(fs.readFileSync(path.join(account.fields?.configDir || HOME, '.claude.json'), 'utf8')); } catch { return {}; }
}

/**
 * 官方限时加倍(2026 年节日活动是用掉的只算一半):活动的倍数和起止时间由官网下发,claude 存在本机,提前结束也会跟着撤。
 * 每次活动的代号都不一样,所以认内容:写着“几倍用量”、有起止时间。没有返回 null
 */
export function boostOf(saved, plan) {
  if (!plan || plan === 'Free') return null;
  for (const flag of Object.values({ ...saved?.cachedFeatureFlags, ...saved?.cachedGrowthBookFeatures })) {
    const times = Number(/^(\d+(?:\.\d+)?)x$/i.exec(flag?.label)?.[1]);
    const from = Date.parse(flag?.from), to = Date.parse(flag?.to);
    if (times > 1 && from < to && /\dx usage/i.test(flag.notice || '')) return { times, from, to };
  }
  return null;
}

function envFor(account) {
  const dir = account.fields?.configDir;
  return cleanEnv(dir ? { CLAUDE_CONFIG_DIR: dir } : {});
}

export default {
  type: 'claude',
  name: 'Claude',
  login: true,
  fields: [{ key: 'configDir', label: '配置目录(留空=新建独立目录)', placeholder: '例如 C:\\Users\\你\\.claude' }],
  defaultDir: () => path.join(HOME, '.claude'),

  async query(account, ctx) {
    const bin = findBinary('claude', ctx.settings.binaries.claude);
    if (!bin) throw new ProviderError('not_installed', '没找到 claude 命令(请先安装 Claude Code)');
    const env = envFor(account);
    const authRun = await run(bin, ['auth', 'status', '--json'], { env, cwd: PROBE_DIR, timeoutMs: 45000 });
    let auth = null;
    try { auth = JSON.parse(authRun.stdout.slice(authRun.stdout.indexOf('{'))); } catch {}
    if (!auth) throw new ProviderError('unavailable', authRun.timedOut ? 'claude 响应超时' : '无法读取 Claude 登录状态,请更新 Claude Code');
    if (!auth.loggedIn) throw new ProviderError('signed_out', '未登录或登录已过期');
    if (auth.authMethod !== 'claude.ai') throw new ProviderError('unavailable', '这个目录用的是 API Key,没有订阅额度');

    const identity = { key: `claude:${auth.email}|${auth.orgId}`, email: auth.email };
    // 同一账号刚查过就直接复用,减少 429
    const twin = ctx.freshByIdentity(identity.key);
    if (twin) { const saved = savedOf(account), tier = planOf(auth, saved.oauthAccount); return { ...twin, identity, ...tier, boost: boostOf(saved, tier.plan) }; }

    const res = await askUsage(bin, account, env);
    const saved = savedOf(account); // 查额度时 claude 可能顺带更新了资料,所以查完再读
    const { plan, scale } = planOf(auth, saved.oauthAccount);
    let out = null;
    for (const line of res.stdout.split(/\r?\n/).reverse()) {
      if (line.startsWith('{')) { try { out = JSON.parse(line); break; } catch {} }
    }
    if (!out) throw new ProviderError('unavailable', res.timedOut ? '查询超时' : (res.stderr.trim().split('\n')[0] || 'claude 没有返回结果').slice(0, 160));
    const parsed = parseUsageText(out.result || '');
    if (!parsed.windows.length) {
      if (res.lost) throw new ProviderError('signed_out', '登录失效了,官网不再续期,要重新登录一次');
      const { status, waitSeconds } = res.refusal || {};
      if (status === 429) throw Object.assign(new ProviderError('rate_limited', 'Claude 的额度查询接口限流了(429),不影响正常使用'), { waitSeconds });
      if (status) throw new ProviderError('unavailable', `Claude 没给出额度数据(HTTP ${status})`);
      // 看不出原因就当限流,慢慢退避(15 → 30 → 60 分钟),不能过一两分钟就再问
      throw new ProviderError('rate_limited', 'Claude 暂时没给出额度数据(常见原因是查询接口限流),过一阵自动重试');
    }
    if (plan === 'Ultra') {
      parsed.notes.unshift(parsed.windows.some((w) => w.id === 'session')
        ? '还有 5 小时限制:Ultra 通过官方的自动验证后才会去掉' : 'Ultra 没有 5 小时限制,只看本周额度');
    }
    return { plan, scale, boost: boostOf(saved, plan), identity, ...parsed };
  },

  loginCommand(account, ctx) {
    const bin = findBinary('claude', ctx.settings.binaries.claude);
    if (!bin) throw new ProviderError('not_installed', '没找到 claude 命令');
    const dir = account.fields?.configDir;
    return {
      title: `登录 ${account.label}`,
      bin,
      args: ['auth', 'login'],
      env: dir ? { CLAUDE_CONFIG_DIR: dir } : {},
      tips: [
        `正在为「${account.label}」登录。`,
        '注意:浏览器里如果还登着另一个 Claude 账号,会自动登成那个号。',
        '请先在网页上退出,或把下面显示的链接复制到无痕窗口里打开。',
      ],
    };
  },
};
