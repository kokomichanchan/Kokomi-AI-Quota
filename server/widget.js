// 桌面悬浮窗和托盘图标:内容在这里拼好,widget.ps1 只负责画
import { BRAND, skinFor } from './skins.js';
import fs from 'node:fs';
import path from 'node:path';
import { spawn } from 'node:child_process';
import { randomUUID } from 'node:crypto';
import { fileURLToPath } from 'node:url';
import { DATA_DIR, HOME } from './store.js';
import { ROOT, INSTALL, widgetPrint } from './place.js';
import { cleanEnv, run } from './exec.js';
import { tokens, usd, money, amountText, duration, ago, agoShort, paceOf, severityOf, mainOf, tightestOf, staleOf, logoOf, titleOf, balanceLevel, spanOf, spendText, spendCells, rateText, clock, boostText, comingText, countOf, saidText } from '../web/format.js';

const HERE = path.dirname(fileURLToPath(import.meta.url));
const ICON = path.join(ROOT, 'web', 'icon.png');
const POWERSHELL = path.join(process.env.SystemRoot || 'C:\\Windows', 'System32', 'WindowsPowerShell', 'v1.0', 'powershell.exe');

// 每次启动后台换一个:旧的悬浮窗发现对不上就自己退出,换成新版本
export let INSTANCE = randomUUID().slice(0, 8);

const LEVELS = { ok: 0, warn: 1, crit: 2 };
const LABELS = {
  open: '打开主界面', settings: '设置', refresh: '立即刷新', show: '显示悬浮窗', topmost: '悬浮窗置顶', expand: '全部展开',
  home: '悬浮窗归位', up: '上移', down: '下移', tray: '托盘图标和提醒', strip: '任务栏额度', autostart: '开机自动启动', restart: '重启整个工具', quit: '退出整个工具', alerts: '额度提醒',
};

// 和 web/index.html 的 <title> 一样:靠它认出已经打开的主页面窗口
export const PAGE_TITLE = '扣扣米 AI 额度表';
export const WIDGET_TITLE = '扣扣米的能量值'; // 设置里没填标题时用这个

const hot = new Map(); // 报过“快用完”的额度,用来在它恢复时说一声

// 单色 logo 把矢量路径交给悬浮窗自己画(十几个像素大,缩小位图会糊);彩色渐变的还是用图片
const shapes = new Map();
function logoParts(provider) {
  const logo = logoOf(provider);
  if (!logo) return { logo: '', logoPath: '', logoColor: '' };
  const file = path.join(ROOT, 'web', 'logos', logo.file);
  if (!logo.file.endsWith('.svg')) return { logo: file, logoPath: '', logoColor: '' };
  if (!shapes.has(file)) {
    let svg = '';
    try { svg = fs.readFileSync(file, 'utf8'); } catch {}
    shapes.set(file, { logoPath: / d="([^"]+)"/.exec(svg)?.[1] || '', logoColor: logo.mono ? '' : / fill="(#[0-9a-f]{6})"/i.exec(svg)?.[1] || '' });
  }
  return { logo: '', ...shapes.get(file) };
}

// 点数类余额数字后面跟的小图标(NovelAI 官网的 Anlas 图),网页那边在 style.css 里用同一个文件
let anlasPath = null;
const markOf = (b) => {
  if (b.id !== 'anlas') return '';
  if (anlasPath === null) { try { anlasPath = / d="([^"]+)"/.exec(fs.readFileSync(path.join(ROOT, 'web', 'logos', 'anlas.svg'), 'utf8'))?.[1] || ''; } catch { anlasPath = ''; } }
  return anlasPath;
};

// 托盘提示:一个账号一行,数字是总额度(周或月),没有这种长周期的才写它仅有的那一项。名字、档位、倍率和悬浮窗里一样。Windows 最多放 127 个字,放不下时先省倍率,再省档位(改用账号原名),
// 还放不下就整个账号地省,不把一行切成半截
const TIP_LIMIT = 127;
function tipText(accounts) {
  const line = (...parts) => parts.filter(Boolean).join(' ');
  for (const row of [(a) => line(a.title, a.plan, a.scale, a.total), (a) => line(a.title, a.plan, a.total)]) {
    const text = accounts.map(row).join('\n');
    if (text.length <= TIP_LIMIT) return text;
  }
  const entries = accounts.map((a) => line(a.name, a.total));
  let text = entries.join('\n');
  for (let shown = entries.length - 1; text.length > TIP_LIMIT && shown > 0; shown--) text = [...entries.slice(0, shown), `还有 ${entries.length - shown} 个账号`].join('\n');
  return text.slice(0, TIP_LIMIT);
}

const DAY = 86400e3;
const shortName = (w) => {
  const span = spanOf(w);
  return span >= 20 * DAY ? '本月' : span > DAY ? '本周' : span === DAY ? '每日' : `${Math.round(span / 3600e3)} 小时`;
};

/** 总额度:周或月那一项,优先“全部模型”的 */
const totalOf = (windows) => { const main = mainOf(windows); return main.find((w) => w.id === 'week') || main.find((w) => spanOf(w) > DAY); };

/** 收起时左右两栏:左边总额度,右边短周期(5 小时 / 每日);凑不齐两种返回 null */
function pairOf(windows) {
  const long = totalOf(windows);
  const short = mainOf(windows).find((w) => spanOf(w) && spanOf(w) <= DAY);
  return long && short ? [long, short] : null;
}

function alertsFor(accounts, notifyAt, now) {
  const list = [];
  for (const a of accounts) {
    for (const w of mainOf(a.windows)) {
      const id = `${a.id}|${w.id}`;
      // 匀速恢复的额度(fullAt)没有重置时间,按变紧张的那一天算一轮
      const cycle = w.resetsAt ? Math.round(w.resetsAt / 600e3) : 'fullAt' in w ? hot.get(id) ?? Math.floor(now / DAY) : 0;
      const left = w.resetsAt > now ? `,${duration(w.resetsAt - now)}后重置` : '';
      if (w.usedPercent >= notifyAt) {
        hot.set(id, cycle);
        list.push({ key: `n|${id}|${cycle}`, title: `${a.label} 快用完了`, body: `${w.label} 已用 ${Math.round(w.usedPercent)}%${left}` });
      } else if (hot.has(id) && w.usedPercent < 50) {
        list.push({ key: `r|${id}|${hot.get(id)}`, title: `${a.label} 额度恢复了`, body: `${w.label} 现在剩 ${Math.round(100 - w.usedPercent)}%` });
      }
    }
  }
  return list;
}

/**
 * 展开后的余额账号:余额已经在标题行,这里是一张小表,今天 / 7 天 / 30 天各花了多少钱、多少 token。
 * 花费按余额的变化算,哪台电脑、哪个程序用的都算在内;还没记到那么久的格子放“—”
 */
function balanceRows(a) {
  const extra = [];
  const lines = [];
  const purses = a.balances.filter((b) => b.track);
  a.balances.forEach((b, i) => {
    const cash = (v) => money(v, b.currency);
    const cell = (label, value, level = 'ok') => ({ label, value, level, bar: null, pace: null, sub: '' });
    if (i) extra.push(cell(b.label, cash(b.amount), balanceLevel(b)));
    if (b.granted > 0) extra.push(cell('赠送', cash(b.granted)));
    const s = b.spend;
    if (!s) return;
    const c = spendCells(b, true);
    lines.push({ label: purses.length > 1 ? `花费 ${b.currency}` : '花费', values: [c.today, c.week, c.month, c.total] });
  });
  const rows = Array.from({ length: Math.ceil(extra.length / 2) }, (_, i) => ({ pair: extra.slice(i * 2, i * 2 + 2) }));
  if (lines.length) rows.push({ table: { corner: '', head: ['今天', '7 天', '30 天', '总共'], lines } });
  return rows;
}

/**
 * 任务栏上那一条:每个账号一个 logo 加一两个数字,上面本周,下面短周期(5 小时 / 每日);只有一种就写一个。
 * tip 是鼠标指着这个账号时的说明,那里才写得下每个数字是什么
 */
function stripOf(settings, accounts) {
  const w = settings.widget;
  const line = (...parts) => parts.filter(Boolean).join(' · ');
  const items = accounts.filter((a) => !w.stripSkip?.includes(a.id)).map((a) => {
    const cells = a.pair?.every((c) => c.bar !== null) ? a.pair : a.rows.filter((r) => r.bar !== null && r.bar === a.bar).slice(0, 1);
    const single = { text: ['未登录', '待验证'].includes(a.value) ? '—' : a.value, level: a.level }; // 余额,或者什么都没有
    return {
      id: a.id, color: a.color, logo: a.logo, logoPath: a.logoPath, logoColor: a.logoColor,
      dim: !!(a.when || a.note), // 数据是旧的或者没有
      lines: cells.length ? cells.map((c) => ({ text: `${Math.round(c.bar)}%`, level: c.level })) : [single],
      dot: a.activity?.waiting ? 'waiting' : a.activity?.busy ? 'busy' : '',
      tip: [
        [a.title, a.plan, a.scale].filter(Boolean).join(' '),
        line(a.activity?.busy && `${a.activity.busy} 个会话运行中`, a.activity?.waiting && `${a.activity.waiting} 个在等你回话`),
        ...cells.length ? cells.map((c) => line(`${c.label} ${c.value}`, c.sub)) : [line(a.value, a.sub)],
        cells.length > 0 && line(...a.rows.filter((r) => r.bar === null && r.value).map((r) => `${r.label} ${r.value}`)),
        a.news && `${a.news.name} ${a.news.when}`,
        a.extra, a.note, a.when && `上次没查成,这是 ${a.when}的数据`,
      ].filter(Boolean),
    };
  });
  return { show: !!w.strip, side: w.stripSide === 'left' ? 'left' : 'right', items };
}

/** 预告的下一次重置:收起、展开都框起来,悬浮窗自己一秒一秒往下数。收不到的号不框 */
const newsOf = (r, now) => (r?.next && !r.never ? {
  name: '预告重置', when: comingText(r.next, now), said: r.next.text ? `Tibo:${saidText(r.next)}` : '', day: '天', ...countOf(r.next),
} : null);

/** Codex 展开后最下面:上一次临时重置;收不到的号,预告也写在这里 */
function resetRows({ last, next, never }, now) {
  const line = (label, value, sub) => ({ label, value, level: 'ok', bar: null, pace: null, sub });
  return [
    next && never && line('预告重置', comingText(next, now), '前几次这个号都没收到'),
    line(last.banked ? '上次送重置券' : '上次临时重置', clock(last.at, now), last.got ? '这个号收到了' : last.got === false && !(next && never) ? '这个号没收到' : ''),
  ].filter(Boolean);
}

export function widgetModel(settings, view, now = Date.now()) {
  const remaining = settings.display === 'remaining';
  const percent = (w) => (remaining ? 100 - w.usedPercent : w.usedPercent);
  const value = (w) => `${remaining ? '剩' : '用'} ${Math.round(percent(w))}%`;
  const reset = (w) => (w.fullAt > now ? `${duration(w.fullAt - now)}后回满` : !w.resetsAt ? '' : w.resetsAt <= now ? '等待刷新' : `${duration(w.resetsAt - now)}后重置`);
  const row = (w) => {
    const pace = paceOf(w, now);
    return {
      label: w.label, value: value(w), level: severityOf(w, settings.notifyAt), bar: percent(w),
      pace: pace ? (remaining ? 100 - pace.elapsed : pace.elapsed) : null,
      sub: [w.detail, reset(w)].filter(Boolean).join(' · '),
    };
  };
  // 恢复速率:短的接在后面,带张数的另起一行(悬浮窗窄,一行放不下)
  const subWithRate = (w) => [row(w).sub, rateText(w)].filter(Boolean).join(w.perDayText ? '\n' : ' · ');
  const enabled = view.filter((a) => a.enabled);
  const accounts = enabled.map((a) => {
    const tight = tightestOf(a.windows, now);
    const head = tight && row(tight);
    const balance = a.balances[0];
    const purse = balance?.track && !a.windows.length; // 只有余额的账号:展开后余额仍留在标题行
    const two = pairOf(a.windows);
    // 没有长短两种周期、但有 Anlas 的(NovelAI、Takoma):左边额度,右边 Anlas
    const anlas = !two && head && a.balances.find((b) => b.id === 'anlas');
    const pair = two ? two.map((w) => ({ ...row(w), label: shortName(w) }))
      : anlas ? [{ ...head, sub: reset(tight) }, { label: anlas.label, value: amountText(anlas), mark: markOf(anlas), level: 'ok', bar: null, pace: null, sub: '' }] : null;
    // 两栏之外还有更紧的一项(比如某个模型单独的周额度),收起时也要看得到
    const extra = two && tight && !two.includes(tight) && row(tight).level !== 'ok' && two.every((w) => tight.usedPercent > w.usedPercent)
      ? `${tight.label} ${value(tight)}` : '';
    const total = totalOf(a.windows);
    const signedOut = a.error && ['signed_out', 'no_key', 'bad_key'].includes(a.error.code);
    const verify = a.error?.code === 'verify';
    // 平时只在标题那里说一次多久前刷新的;这一轮没查成的账号,数据比别家旧,单独标出来
    const when = a.error && a.fetchedAt ? agoShort(a.fetchedAt, now) : '';
    const shown = head ? head.value : balance ? money(balance.amount, balance.currency) : signedOut ? '未登录' : verify ? '待验证' : '—';
    let note = '';
    let age = ''; // 数据多旧,展开账号才显示
    if (signedOut) note = a.canLogin ? '需要重新登录' : 'Key 不可用';
    else if (verify) note = 'Google 要你验证账号';
    else if (staleOf(a, now)) age = `数据是 ${ago(a.fetchedAt, now)}的`;
    else if (a.error && !a.fetchedAt) note = a.error.message;
    return {
      id: a.id,
      name: a.label,
      title: titleOf(a.label, a.plan, a.scale),
      color: BRAND[a.logo || a.provider] ?? '#f2a600',
      barColor: settings.barColors?.[a.provider] || '', // 空 = 跟皮肤(默认蓝)
      plan: a.plan || '',
      scale: a.scale || '',
      boost: a.boost ? boostText(a.boost) : '',
      ...logoParts(a.logo || a.provider),
      value: shown,
      total: total ? value(total) : shown, // 托盘提示里写的
      openValue: purse ? money(balance.amount, balance.currency) : '',
      level: head ? head.level : signedOut || verify ? 'warn' : balance ? balanceLevel(balance) : 'ok',
      bar: head ? head.bar : null,
      pace: head ? head.pace : null,
      sub: head ? [head.label, head.sub].filter(Boolean).join(' · ') : !balance ? '' : balance.track ? spendText(balance) : balance.label,
      pair,
      aside: anlas ? tight.detail || '' : '', // 收起时放在名字那一行的右边:约多少张
      extra,
      news: newsOf(a.resets, now),
      activity: a.activity || null,
      note,
      age: when ? '' : age,
      when,
      flop: a.flop || null,
      flopOver: !!a.loading || !a.error, // 又在查了,或者已经查成功:提醒不用等满十秒
      rows: [
        ...a.windows.map((w) => ({ ...row(w), sub: subWithRate(w) })),
        ...purse ? balanceRows(a) : a.balances.map((b) => ({ label: b.label, value: amountText(b), mark: markOf(b), level: balanceLevel(b), bar: null, pace: null, sub: b.detail || spendText(b) })),
        ...a.boost ? [{ label: `${boostText(a.boost)}额度`, value: `还有 ${duration(a.boost.to - now)}`, level: 'ok', bar: null, pace: null, sub: '' }] : [],
        ...a.resets ? resetRows(a.resets, now) : [],
      ],
    };
  });
  // 取查成了的里面最早的一个:单独刷新某一家,不会让整块都显得刚刷新过
  const fresh = enabled.filter((a) => !a.error && a.fetchedAt).map((a) => a.fetchedAt);
  const lastAt = fresh.length ? Math.min(...fresh) : 0;
  const level = accounts.reduce((worst, a) => (LEVELS[a.level] > LEVELS[worst] ? a.level : worst), 'ok');
  return {
    title: settings.widget.title || WIDGET_TITLE,
    when: lastAt ? agoShort(lastAt, now) : '', // 上次统一刷新,放在标题右边
    pageTitle: PAGE_TITLE,
    theme: settings.theme,
    window: settings.widget.window,
    tray: settings.widget.tray,
    recall: settings.widget.recall,
    topmost: settings.widget.topmost,
    opacity: settings.widget.opacity,
    zoom: settings.widget.zoom,
    skin: skinFor(settings.widget.skin, settings.widget.clear),
    labels: LABELS,
    busy: enabled.some((a) => a.loading),
    level,
    tooltip: tipText(accounts),
    strip: stripOf(settings, accounts),
    accounts,
    alerts: settings.notify ? alertsFor(enabled, settings.notifyAt, now) : [],
  };
}

// ---------- 进程 ----------
// 悬浮窗、托盘图标和任务栏额度在同一个进程里,有一个开着就要跑
export const wantsWidget = (settings) => settings.widget.window || settings.widget.tray || settings.widget.strip;

let child = null;
let lastError = '';

// 任务栏那一条现在怎么样,悬浮窗进程每次来取数据时带上:shown 显示着,full 放不下先藏起来,error 嵌不进去
let strip = 'off';
export const noteStrip = (state) => { if (['off', 'wait', 'shown', 'full', 'error'].includes(state)) strip = state; };

export const widgetState = () => ({ supported: process.platform === 'win32', running: !!child, error: lastError, strip: child ? strip : 'off' });

export function startWidget(port) {
  if (process.platform !== 'win32' || child || process.env.AIQ_NO_WIDGET) return;
  lastError = '';
  const complaints = path.join(DATA_DIR, 'widget-error.log');
  fs.writeFileSync(complaints, '');
  const script = [path.join(HERE, 'widget.ps1'), '-Port', String(port), '-DataDir', DATA_DIR, '-IconPath', ICON, '-Token', INSTANCE];
  // 安装版:让启动器去开。node 自己开的窗口会跟着它退出,而更新时后台先退出,悬浮窗要留着等新版接手
  if (INSTALL) {
    const starter = spawn(INSTALL.launcher, ['--widget', complaints, ...script], { stdio: 'ignore', env: cleanEnv() });
    child = starter;
    const failed = (why) => { if (child === starter) { child = null; lastError = why; } };
    starter.on('error', (e) => failed(`悬浮窗启动失败(${e.message})`));
    starter.on('exit', (pid) => {
      if (child !== starter) { if (pid > 4) try { process.kill(pid); } catch {} return; } // 这一眨眼的工夫又被关掉了
      if (!(pid > 4)) return failed('悬浮窗启动失败');
      follow(pid, () => {
        const said = (() => { try { return fs.readFileSync(complaints, 'utf8').trim(); } catch { return ''; } })();
        if (said) { lastError = '悬浮窗启动失败'; console.error(lastError, said.slice(-2000)); }
      });
    });
    return;
  }
  const log = fs.openSync(complaints, 'w');
  const mine = spawn(POWERSHELL, ['-NoProfile', '-NoLogo', '-STA', '-ExecutionPolicy', 'RemoteSigned', '-File', ...script], { cwd: DATA_DIR, windowsHide: true, stdio: ['ignore', 'ignore', log], env: cleanEnv() });
  fs.closeSync(log);
  child = mine;
  mine.on('error', (e) => { lastError = e.message; if (child === mine) child = null; });
  mine.on('exit', (code) => {
    if (child !== mine) return; // 是我们自己关的
    child = null;
    if (code) {
      lastError = `悬浮窗启动失败(代码 ${code})`;
      try { console.error(lastError, fs.readFileSync(complaints, 'utf8').slice(-2000)); } catch {}
    }
  });
}

export function stopWidget() {
  const current = child;
  child = null;
  current?.kill();
}

process.on('exit', stopWidget);

/** 重启前等悬浮窗自己收拾好退出(直接结束它,任务栏会留下一个假的托盘图标);卡住了没反应就结束它 */
export async function widgetGone(ms) {
  const pid = child?.pid;
  for (const end = Date.now() + ms; pid && running(pid) && Date.now() < end;) await new Promise((resolve) => setTimeout(resolve, 30));
  stopWidget();
}

/** 更新前交出悬浮窗:让它继续开着,把进程号和暗号告诉新版 */
export function handOverWidget() {
  const given = child && { pid: child.pid, token: INSTANCE, print: widgetPrint() };
  child = null;
  return given;
}

/** 更新后接手旧版留下的悬浮窗。悬浮窗的程序也变了就不接,旧的发现暗号对不上会自己退出,再开新的 */
export function adoptWidget(given) {
  if (!given || given.print !== widgetPrint()) return;
  if (!running(given.pid)) return;
  INSTANCE = given.token;
  follow(given.pid);
}

const running = (pid) => { try { process.kill(pid, 0); return true; } catch { return false; } };
/** 不是自己直接开的悬浮窗:认准进程号,隔几秒看一眼还在不在 */
function follow(pid, gone) {
  const mine = { pid, kill() { try { process.kill(pid); } catch {} } };
  child = mine;
  const watch = setInterval(() => {
    if (child === mine && running(pid)) return;
    clearInterval(watch);
    if (child !== mine) return; // 是我们自己关的
    child = null;
    gone?.();
  }, 3000);
  watch.unref();
}

// ---------- 主页面窗口 ----------
/** 主页面已经开着就拉到前台,返回有没有找到 */
export async function focusMainWindow() {
  if (process.platform !== 'win32') return false;
  const result = await run(POWERSHELL, ['-NoProfile', '-ExecutionPolicy', 'RemoteSigned', '-File', path.join(HERE, 'window.ps1'), '-FocusTitle', PAGE_TITLE], { env: cleanEnv(), timeoutMs: 20000 });
  return result.code === 0;
}

// ---------- 开机自启 ----------
const PLACE = INSTALL?.root || ROOT; // 安装版更新后文件夹会换,启动项认的是外面那一层
const startupDir = () => process.env.AIQ_STARTUP_DIR
  || path.join(process.env.APPDATA || path.join(HOME, 'AppData', 'Roaming'), 'Microsoft', 'Windows', 'Start Menu', 'Programs', 'Startup');
const shortcut = () => path.join(startupDir(), '扣扣米AI额度表(开机自启).lnk');

export const autostartEnabled = () => fs.existsSync(shortcut());

export async function setAutostart(settings, on) {
  if (!on) {
    fs.rmSync(shortcut(), { force: true });
  } else {
    const [target, args, show] = INSTALL ? [INSTALL.launcher, '--background', 1]
      : [POWERSHELL, `-NoProfile -ExecutionPolicy RemoteSigned -WindowStyle Hidden -File "${path.join(HERE, 'autostart.ps1')}" -Node "${process.execPath}"`, 7];
    const result = await run(POWERSHELL, ['-NoProfile', '-NoLogo', '-STA', '-ExecutionPolicy', 'RemoteSigned', '-File', path.join(HERE, 'link.ps1')], {
      env: cleanEnv({ AIQ_LNK: shortcut(), AIQ_TARGET: target, AIQ_ARGS: args, AIQ_ROOT: PLACE, AIQ_SHOW: String(show) }),
      timeoutMs: 30000,
    });
    if (!autostartEnabled()) throw new Error(`没能创建开机启动项:${result.stderr.trim().slice(0, 200) || result.code}`);
  }
  settings.autostart = on;
  settings.autostartFor = on ? PLACE : '';
}

/** 启动时让开机启动项和设置对上,返回设置有没有变。用户手动删掉过就当是关了,不自己建回来 */
export async function syncAutostart(settings) {
  if (process.platform !== 'win32' || !settings.autostart) return false;
  if (settings.autostartFor === PLACE) {
    if (autostartEnabled()) return false;
    await setAutostart(settings, false);
  } else {
    await setAutostart(settings, true);
  }
  return true;
}
