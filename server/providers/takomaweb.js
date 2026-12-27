// Takoma 网页上的「旧模型今日张数」(今日 X / Y 张不耗能量):登录码能查的接口里没有,网站登录后才看得到。
// 可选。用户在单独一份浏览器配置里自己登录一次(人机验证也由他自己过),之后随刷新打开工作台,看页面自己拿到了什么。
// 不读登录令牌;这个数是点开顶栏 Anlas 面板时才请求的,所以只点那一个按钮,页面上别的都不碰。
import fs from 'node:fs';
import path from 'node:path';
import { spawn } from 'node:child_process';
import { fileURLToPath } from 'node:url';
import { readPage, profileBusy, findBrowser, signIn, signingIn, awaitSignIn } from '../browser.js';
import { ACCOUNTS_DIR, DATA_DIR } from '../store.js';
import { num, clampPct } from './common.js';

const pageUrl = () => process.env.AIQ_TAKOMA_URL || 'https://staging.takoma.app/image/';
const homeOf = (id) => path.join(ACCOUNTS_DIR, id);
const profileOf = (id) => path.join(homeOf(id), 'edge');
const sleep = (ms) => new Promise((resolve) => setTimeout(resolve, ms));
const HOUR = 3600e3;
const DAY = 24 * HOUR;

// 生成按钮上也写着 Anlas,所以两个条件都要:会弹面板,而且文字是“Anlas:数字”
const OPEN_PANEL = `(() => {
  const chip = [...document.querySelectorAll('button[aria-haspopup="dialog"]')].find((b) => /^Anlas\\s*[::]?\\s*[\\d,]+$/.test(b.textContent.trim()));
  if (!chip) return false;
  if (chip.getAttribute('aria-expanded') !== 'true') chip.click();
  return true;
})()`;

/** 从页面收到的回复里挑两样:今日张数,以及套餐编号(核对网页登的是不是同一个账号) */
export function collector() {
  const got = { entitlement: '' };
  return {
    got,
    parse(body) {
      let j;
      try { j = JSON.parse(body); } catch { return null; }
      if (j?.tier_benefits?.entitlement?.id) got.entitlement = String(j.tier_benefits.entitlement.id);
      if (num(j?.my_fanout_quota) === null && num(j?.legacy_quota) === null) return null;
      // 和网站自己的算法一样:新规则下旧模型单独计数,老规则下和 V5 合在一起计
      const own = j.legacy_ladder_enabled === true;
      const quota = (own ? num(j.legacy_quota) : null) ?? num(j.my_fanout_quota) ?? 0;
      const used = (own ? num(j.legacy_used_today) : null) ?? num(j.my_fanout_used_today) ?? 0;
      return { used, quota, shared: !own };
    },
  };
}

/** 北京时间零点换日 */
const nextDay = (now) => (Math.floor((now + 8 * HOUR) / DAY) + 1) * DAY - 8 * HOUR;

export const legacyWindow = ({ used, quota, shared }, now = Date.now()) => (quota > 0 ? {
  id: 'legacy', label: shared ? '今日免费张数' : '旧模型 · 今日', periodMs: DAY, resetsAt: nextDay(now),
  usedPercent: clampPct((used * 100) / quota),
  detail: `已用 ${used.toLocaleString('en-US')} / ${quota.toLocaleString('en-US')} 张`,
  aux: true, // 用完了也还能出图,只是变慢:不进折叠显示,也不提醒
} : null);

/**
 * 读一次。返回 { state, window, why }:ok 读到了 / open 登录窗口开着 / signed_out 没登录 / other 登的是另一个账号 /
 * fail 没读到(why 说明卡在哪一步)
 */
export async function readLegacy(id, entitlement, now = Date.now()) {
  const dir = profileOf(id);
  if (signingIn(dir)) return { state: 'open' };
  if (!findBrowser() || !fs.existsSync(dir)) return { state: 'signed_out' };
  for (let i = 0; i < 10 && profileBusy(dir); i++) await sleep(500); // 刚关掉的窗口要一会儿才退干净
  if (profileBusy(dir)) return { state: 'fail', why: '浏览器还没退干净' };
  const { got, parse } = collector();
  let idle = 0;
  let page;
  try {
    page = await readPage(dir, pageUrl(), {
      wanted: (url) => /\/(?:pool\/status|auth\/me)$/.test(url.pathname),
      parse, nudge: OPEN_PANEL, settleMs: 0, args: ['--window-size=1280,900'],
      signIn: 'a[href="#login"]',
      stop: (p) => p.signIn && ++idle > 4, // 首页会先闪一下再进工作台,多看几眼
    });
  } catch { return { state: 'fail', why: '后台浏览器没开起来' }; }
  if (page.value) {
    if (entitlement && got.entitlement && got.entitlement !== entitlement) return { state: 'other' };
    return { state: 'ok', window: legacyWindow(page.value, now) };
  }
  if (page.signIn) return { state: 'signed_out' };
  const why = !page.host ? '打不开 Takoma 网页' : page.nudged ? '网页没回今日张数' : '工作台没加载出来,或者页面改版了';
  try { fs.appendFileSync(path.join(DATA_DIR, 'takoma.log'), `${new Date().toISOString()} ${why} host=${page.host}\n  ${page.requests.slice(0, 30).join('\n  ')}\n`); } catch {}
  return { state: 'fail', why };
}

const AGAIN = [20e3, 60e3, 180e3]; // 没读到就自己再试三次,还不行就等下一轮刷新

/** 把读到的并进这次的额度;没读到时,今天早些时候的数还能用就先留着 */
export async function addLegacy(snapshot, account, entitlement, previous) {
  const now = Date.now();
  const { state, window, why } = await readLegacy(account.id, entitlement, now);
  if (!account.web) return snapshot; // 读的途中被关掉了
  const kept = ['open', 'fail'].includes(state) && previous?.windows?.find((w) => w.id === 'legacy' && w.resetsAt > now);
  if (window || kept) snapshot.windows.push(window || kept);
  const before = !!previous?.web?.ok;
  const tries = state === 'fail' ? (previous?.web?.tries || 0) + 1 : 0;
  snapshot.web = { state, ok: state === 'ok' || (before && state !== 'other'), tries, ...why && { why }, ...AGAIN[tries - 1] && { again: AGAIN[tries - 1] } };
  // 登录窗口开了又关、根本没登的不算,那就当没开这个选项,只在「账号」页里说
  if (state === 'signed_out' && before) snapshot.notes.push('旧模型张数:网页登录过期了,到「账号」页点编辑重新登录');
  if (state === 'other') snapshot.notes.push('旧模型张数没显示:网页登录的是另一个 Takoma 账号');
  return snapshot;
}

// 顶栏那个 Anlas 按钮的名字(网站的五种语言),登录后才有
const SIGNED_IN = ['Anlas 余额', 'Anlas 餘額', 'Anlas balance', 'Anlas 残高', 'Anlas 잔액'];
const WATCHER = path.join(path.dirname(fileURLToPath(import.meta.url)), '..', 'signedin.ps1');

/**
 * 开登录窗口。登录窗口不接调试接口(人机验证要认真人),另开一个小脚本从外面看着,
 * 出现只有登录后才有的按钮就替用户关窗。没认出来也不要紧,用户自己关掉一样会去读。
 * account.web 里已经登着的,这次是来换账号的:等退出再登上才关
 */
export const openWeb = (account, onClose, current) => signIn(profileOf(account.id), pageUrl(), onClose, (child) => {
  if (process.platform !== 'win32' || !child.pid) return;
  const watcher = spawn('powershell.exe', ['-NoProfile', '-NoLogo', '-ExecutionPolicy', 'RemoteSigned', '-File', WATCHER, '-ProcessId', String(child.pid), '-Names', SIGNED_IN.join('|'),
    ...['ok', 'other', 'fail'].includes(current) ? ['-Switch'] : []], { windowsHide: true, stdio: 'ignore', env: { ...process.env, PSModulePath: undefined } });
  watcher.on('error', () => {});
  watcher.unref();
  child.on('exit', () => watcher.kill());
});
export const resumeWeb = (account, onClose) => awaitSignIn(profileOf(account.id), onClose);
export const webOpen = (id) => signingIn(profileOf(id));

/** 不再显示:删掉这份浏览器配置(里面只有这次网页登录) */
export async function forgetWeb(id) {
  if (webOpen(id)) throw new Error('登录窗口还开着,先关掉它');
  for (let i = 0; i < 70 && profileBusy(profileOf(id)); i++) await sleep(500); // 后台正在读:等它读完
  fs.rmSync(homeOf(id), { recursive: true, force: true, maxRetries: 5, retryDelay: 200 });
}
