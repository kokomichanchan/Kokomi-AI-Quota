// 本地服务入口:只监听 127.0.0.1
import fs from 'node:fs';
import path from 'node:path';
import http from 'node:http';
import os from 'node:os';
import { randomUUID } from 'node:crypto';
import { fileURLToPath } from 'node:url';
import { ensureDirs, loadConfig, saveConfig, openDb, DATA_DIR } from './store.js';
import { openAppWindow, openLoginTerminal } from './exec.js';
import { PROVIDERS, byType } from './providers/index.js';
import { QuotaManager } from './quota.js';
import { Scanner } from './usage/scanner.js';
import { computeStats, exportCsv } from './stats.js';
import { BRAND, SKINS, skinFor } from './skins.js';
import { initPrices, refreshPriceTable, listPrices, setPrice } from './pricing.js';
import { createProxy, checkUpstreams } from './proxy.js';
import { forgetSynced } from './usage/sync.js';
import { checkAccount } from './check.js';
import { saveBill } from './bill.js';
import { BillInbox } from './billinbox.js';
import { forgetWeb, resumeWeb, webOpen } from './providers/takomaweb.js';
import { anySigningIn } from './browser.js';
import { Updater } from './updater.js';
import { ROOT, VERSION, INSTALL, pagePrint } from './place.js';
import { discover, findOnThisPc, addFound } from './finder.js';
import { addAccount, updateAccount, removeAccount } from './accounts.js';
import { Activity } from './activity.js';
import { ResetNews } from './resets.js';
import { INSTANCE, WIDGET_TITLE, widgetModel, widgetState, noteStrip, wantsWidget, startWidget, stopWidget, autostartEnabled, setAutostart, syncAutostart, focusMainWindow, handOverWidget, adoptWidget, widgetGone } from './widget.js';
import { launch, takeOver } from './relay.js';

const APP_ID = 'koukoumi-ai-quota';
const WEB = path.join(path.dirname(fileURLToPath(import.meta.url)), '..', 'web');
const MIME = { '.html': 'text/html', '.js': 'text/javascript', '.css': 'text/css', '.png': 'image/png', '.ico': 'image/x-icon', '.svg': 'image/svg+xml' };
const wantOpen = process.argv.includes('--open');
const PAGE_PRINT = pagePrint();

// 更新和重启时,新的进程先启动到这里候着,等旧的让位
const given = await takeOver();

ensureDirs();
const config = loadConfig();
const app = { config, db: openDb(), changed: () => bump(), touched: 0, proxying: 0, port: () => port, signingIn: anySigningIn, widget: () => widgetState() };
initPrices();
if (config.firstRun) { config.settings.welcome = true; saveConfig(config); }
app.quota = new QuotaManager(app);
app.scanner = new Scanner(app);
app.activity = new Activity(app);
app.bills = new BillInbox(app);
app.updater = new Updater(app);
app.resets = new ResetNews(app);
if (!config.settings.machineId) {
  config.settings.machineId = randomUUID().slice(0, 8);
  saveConfig(config);
}
const proxy = createProxy(app);

let port = given?.port || Number(process.env.AIQ_PORT) || config.settings.port;

// 悬浮窗平时几秒来问一次。它带着上次的版本号来,没变化就先扣着不回,一有变化(改了设置、查到新额度)立刻回
const HOLD_MS = 4000;
let revision = 1;
const waiting = new Set();
const bump = () => {
  revision++;
  for (const wake of [...waiting]) wake();
};
const changed = (res) => new Promise((resolve) => {
  const wake = () => { clearTimeout(timer); waiting.delete(wake); resolve(); };
  const timer = setTimeout(wake, HOLD_MS);
  waiting.add(wake);
  res.on('close', wake);
});

const send = (res, status, body, type = 'application/json') => {
  res.writeHead(status, {
    'Content-Type': type.startsWith('image/') ? type : `${type}; charset=utf-8`,
    'Cache-Control': 'no-store',
    'X-Content-Type-Options': 'nosniff',
    'Content-Security-Policy': "default-src 'self'; style-src 'self' 'unsafe-inline'; img-src 'self' data:; frame-ancestors 'none'",
  });
  res.end(type === 'application/json' ? JSON.stringify(body) : body);
};

const STARTED = Date.now();

let restarting = false;
let leaving = false; // 要走了:悬浮窗下次来问时暗号对不上,会自己收拾好退出
/** 重启:先把新的叫起来候着,起得来才让位;起不来就报错,这边照常运行 */
async function restart() {
  if (restarting) return;
  if (app.updater.busy === 'swap') throw new Error('正在换新版,换好会自己重新启动');
  restarting = true;
  const next = launch(process.argv[1], process.cwd());
  try {
    await next.ready;
  } catch (e) {
    restarting = false;
    if (!next.child.died) next.child.kill();
    throw new Error(`没能重启:${e.message}。现在这个还在照常运行`);
  }
  setTimeout(async () => { // 先让页面收到回话
    leaving = true;
    bump();
    await widgetGone(3000);
    const leave = () => { try { app.db.close(); } catch {} process.exit(0); };
    next.child.once('disconnect', leave); // 它收到了
    setTimeout(leave, 3000);
    server.close();
    server.closeAllConnections();
    next.child.send({ port, after: process.pid });
  }, 50);
}

async function readBody(req, limit = 100000) {
  let text = '';
  for await (const chunk of req) {
    text += chunk;
    if (text.length > limit) throw new Error('请求过大');
  }
  return text ? JSON.parse(text) : {};
}

const updatePrices = () => {
  if (config.settings.autoPrices) refreshPriceTable().catch((e) => console.error('价目表更新失败:', e.message));
};

const providerMeta = () => PROVIDERS.map((p) => ({ type: p.type, name: p.pick || p.name, login: !!p.login, isolated: !!p.isolated, fields: p.fields }));

async function api(req, res, url) {
  const { pathname } = url;
  const method = req.method;
  if (method === 'GET') {
    if (pathname === '/api/ping') return send(res, 200, { app: APP_ID, version: VERSION });
    if (pathname === '/api/state') {
      return send(res, 200, {
        instance: PAGE_PRINT, version: VERSION, installed: !!INSTALL, update: app.updater.view(), startedAt: STARTED, refresh: app.quota.rhythm.view(), accounts: app.quota.view(), providers: providerMeta(), scan: app.scanner.state, settings: config.settings, dataDir: config.settings.maskEmail ? DATA_DIR.replace(os.homedir(), '~') : DATA_DIR,
        proxyBase: `http://127.0.0.1:${port}/proxy/`, hostName: os.hostname(), widget: { ...widgetState(), defaultTitle: WIDGET_TITLE }, autostart: autostartEnabled(), nav: app.nav || null, bills: app.bills.rev,
      });
    }
    if (pathname === '/api/widget') {
      noteStrip(url.searchParams.get('strip'));
      if (Number(url.searchParams.get('after')) === revision) await changed(res);
      if (res.destroyed) return;
      res.setHeader('X-Rev', revision);
      const model = widgetModel(config.settings, app.quota.view());
      return send(res, 200, { token: leaving ? 'bye' : INSTANCE, autostart: autostartEnabled(), ...model, alerts: [...model.alerts, ...app.resets.alerts(), ...app.updater.alerts()] });
    }
    if (pathname === '/api/stats') {
      const q = url.searchParams;
      return send(res, 200, computeStats(app.db, { days: Number(q.get('days') ?? 30), source: q.get('source') || '', machine: q.get('machine') || '' }));
    }
    if (pathname === '/api/prices') {
      const models = app.db.prepare('SELECT model, sum(input+cache_write+cache_read+output) tokens FROM usage GROUP BY model ORDER BY tokens DESC').all();
      return send(res, 200, listPrices(models));
    }
    if (pathname === '/api/looks') return send(res, 200, { skins: SKINS.map((k) => skinFor(k.id, config.settings.widget.clear)), brand: BRAND });
    if (pathname === '/api/found') return send(res, 200, await findOnThisPc(app));
    if (pathname === '/api/details') return send(res, 200, app.quota.details());
    if (pathname === '/api/history') return send(res, 200, app.quota.history(url.searchParams.get('id') || ''));
    if (pathname === '/api/export.csv') {
      res.setHeader('Content-Disposition', 'attachment; filename="ai-token-usage.csv"');
      return send(res, 200, exportCsv(app.db), 'text/csv');
    }
    return send(res, 404, { error: 'not found' });
  }

  // 写操作必须来自本页面(自定义头让别的网站无法跨域调用)
  if (req.headers['x-aiq'] !== '1') return send(res, 403, { error: 'forbidden' });
  if (pathname !== '/api/quit') app.touched = Date.now(); // 刚有人在用:更新先等等
  const paper = /^\/api\/accounts\/([\w-]+)\/bill$/.exec(pathname);
  const body = await readBody(req, paper ? 12e6 : undefined);
  // 导入官网下载的账单:{ data: base64, at: 下载时间 }
  if (paper && method === 'POST') {
    const account = config.accounts.find((a) => a.id === paper[1]);
    if (!account || !byType[account.provider]?.billPage) return send(res, 404, { error: '这个账号不能导入账单' });
    const spans = saveBill(app.db, account.id, Buffer.from(String(body.data || ''), 'base64'), body.at);
    app.bills.done(account.id);
    return send(res, 200, { spans });
  }
  const match = /^\/api\/accounts\/([\w-]+)(\/login)?$/.exec(pathname);

  if (pathname === '/api/refresh' && method === 'POST') {
    if (!body.id) app.quota.rhythm.restart();
    const ids = body.id ? [body.id] : config.accounts.filter((a) => a.enabled).map((a) => a.id);
    for (const id of ids) {
      if (!body.id && app.quota.held(id)) app.quota.skip(id);
      else app.quota.refresh(id, { manual: true });
    }
    if (config.accounts.some((a) => a.provider === 'codex' && ids.includes(a.id))) app.resets.check(true).catch(() => {});
    return send(res, 200, { ok: true });
  }
  if (pathname === '/api/open' && method === 'POST') {
    const tab = body.tab === 'settings' ? 'settings' : '';
    if (tab) app.nav = { tab, id: Date.now() }; // 已经开着的页面靠这个切过去
    if (body.window !== false) openAppWindow(url.origin + '/' + (tab && '#' + tab));
    return send(res, 200, { ok: true });
  }
  if (pathname === '/api/autostart' && method === 'POST') {
    await setAutostart(config.settings, body.enabled === true);
    saveConfig(config);
    return send(res, 200, { ok: true });
  }
  if (pathname === '/api/found' && method === 'POST') {
    const added = await addFound(app, body.ids);
    for (const id of added) app.quota.refresh(id);
    return send(res, 200, { added: added.length });
  }
  if (pathname === '/api/update' && method === 'POST') {
    if (body.action === 'install') await app.updater.install();
    else await app.updater.check();
    return send(res, 200, app.updater.view());
  }
  if (pathname === '/api/scan' && method === 'POST') {
    app.scanner.run();
    return send(res, 200, { ok: true });
  }
  if (pathname === '/api/prices' && method === 'POST') {
    setPrice(body.model, body.price);
    return send(res, 200, { ok: true });
  }
  if (pathname === '/api/check' && method === 'POST') return send(res, 200, await checkAccount(config, body));
  if (pathname === '/api/accounts' && method === 'POST') {
    const account = addAccount(config, body);
    app.quota.refresh(account.id);
    return send(res, 200, { id: account.id });
  }
  if (match && match[2] && method === 'POST') {
    const account = config.accounts.find((a) => a.id === match[1]);
    const provider = account && byType[account.provider];
    const web = !!provider?.web?.(account);
    if (!provider?.login && !web) return send(res, 404, { error: '这个账号不需要登录' });
    if (web && !account.web) { account.web = true; saveConfig(config); }
    const recheck = (seconds) => setTimeout(() => {
      app.quota.get(account.id).lastAttempt = 0;
      app.quota.refresh(account.id, { manual: true });
    }, seconds * 1000).unref();
    if (provider.openLogin) {
      provider.openLogin(account, () => recheck(web ? 0.5 : 2), app.quota.get(account.id).snapshot?.web?.state) // 登录窗口一关就去查
        .catch((e) => console.error('打开登录窗口:', e.message));
      recheck(0); // 先把卡片换成“登录窗口还开着”
    } else {
      openLoginTerminal({ id: account.id, ...provider.loginCommand(account, { settings: config.settings }) });
      // 登录过程中每隔一会儿自动重查
      [30, 75, 150, 300].forEach(recheck);
      app.touched = Date.now() + 300e3; // 登完要补查几次,这期间不换版本
    }
    return send(res, 200, { ok: true });
  }
  // 关掉可选的网页登录:删掉那份登录,从此不显示它带来的数
  if (match && match[2] && method === 'DELETE') {
    const account = config.accounts.find((a) => a.id === match[1]);
    if (!account?.web) return send(res, 404, { error: '这个账号没有网页登录' });
    if (webOpen(account.id)) throw new Error('登录窗口还开着,先关掉它');
    delete account.web;
    saveConfig(config);
    await forgetWeb(account.id);
    app.quota.dropWindow(account.id, 'legacy');
    return send(res, 200, { ok: true });
  }
  if (match && !match[2] && method === 'PATCH') {
    const { account, changed } = updateAccount(config, match[1], body);
    if (changed) { app.quota.reset(account.id); app.quota.refresh(account.id); }
    if (body.spent === null || (Number.isFinite(body.spent) && body.spent >= 0)) {
      app.quota.setSpent(account.id, body.spent);
      app.quota.refresh(account.id); // 马上对一次余额,从这一刻往后累计
    }
    return send(res, 200, { ok: true });
  }
  if (match && !match[2] && method === 'DELETE') {
    removeAccount(config, match[1]);
    app.quota.forget(match[1]);
    return send(res, 200, { ok: true });
  }
  if (pathname === '/api/settings' && method === 'POST') {
    const s = config.settings;
    if (['remaining', 'used'].includes(body.display)) s.display = body.display;
    if (['auto', 'light', 'dark'].includes(body.theme)) s.theme = body.theme;
    if (typeof body.notify === 'boolean') s.notify = body.notify;
    if (typeof body.maskEmail === 'boolean') s.maskEmail = body.maskEmail;
    if (typeof body.autoPrices === 'boolean') s.autoPrices = body.autoPrices;
    if (typeof body.codexResets === 'boolean') s.codexResets = body.codexResets;
    if (['silent', 'ask', 'off'].includes(body.update)) s.update = body.update;
    if (body.welcome === false) s.welcome = false;
    if (body.notifyAt >= 50 && body.notifyAt <= 100) s.notifyAt = Number(body.notifyAt);
    if (body.refreshEvery >= 5 && body.refreshEvery <= 240) {
      s.refreshEvery = Number(body.refreshEvery);
      app.quota.rhythm.restart();
    }
    if (body.barPreset === 'blue') s.barColors = {};
    if (body.barPreset === 'brand') s.barColors = { ...BRAND };
    for (const [p, color] of Object.entries(body.barColors || {})) {
      if (Object.hasOwn(byType, p) && /^#[0-9a-f]{6}$/i.test(color)) s.barColors[p] = color.toLowerCase();
    }
    if (body.widget) {
      // recall 变大,悬浮窗就归位(主屏幕右下角)。平时它只待在用户拖到的位置
      if (body.widget.recall === true) s.widget.recall = Date.now();
      if (typeof body.widget.window === 'boolean') s.widget.window = body.widget.window;
      if (body.widget.recall === true) s.widget.window = true;
      if (typeof body.widget.tray === 'boolean') s.widget.tray = body.widget.tray;
      if (typeof body.widget.strip === 'boolean') s.widget.strip = body.widget.strip;
      if (['left', 'right'].includes(body.widget.stripSide)) s.widget.stripSide = body.widget.stripSide;
      if (Array.isArray(body.widget.stripSkip)) s.widget.stripSkip = config.accounts.map((a) => a.id).filter((id) => body.widget.stripSkip.includes(id));
      if (typeof body.widget.title === 'string') s.widget.title = [...body.widget.title.replace(/\s+/g, ' ').trim()].slice(0, 24).join('');
      if (typeof body.widget.topmost === 'boolean') s.widget.topmost = body.widget.topmost;
      if (SKINS.some((k) => k.id === body.widget.skin)) s.widget.skin = body.widget.skin;
      for (const [id, clear] of Object.entries(body.widget.clear || {})) {
        if (!SKINS.some((k) => k.id === id)) continue;
        if (clear === null) delete s.widget.clear[id]; // 恢复这种样式自带的
        else if (clear >= 0 && clear <= 100) s.widget.clear = { ...s.widget.clear, [id]: Math.round(clear) };
      }
      if (body.widget.zoom >= 70 && body.widget.zoom <= 200) s.widget.zoom = Math.round(body.widget.zoom);
      if (body.widget.opacity >= 40 && body.widget.opacity <= 100) s.widget.opacity = Number(body.widget.opacity);
    }
    if (typeof body.billDir === 'string') {
      const dir = body.billDir.trim();
      if (dir && !(path.isAbsolute(dir) && fs.existsSync(dir) && fs.statSync(dir).isDirectory())) throw new Error('要填一个已经存在的完整路径');
      s.billDir = dir;
      app.bills.check();
    }
    let rescan = false;
    if (body.proxy) {
      if (typeof body.proxy.enabled === 'boolean') s.proxy.enabled = body.proxy.enabled;
      if (body.proxy.upstreams) s.proxy.upstreams = checkUpstreams(body.proxy.upstreams, port);
    }
    if (body.sync) {
      const dir = String(body.sync.dir ?? s.sync.dir).trim();
      if (dir && !(path.isAbsolute(dir) && fs.existsSync(dir) && fs.statSync(dir).isDirectory())) throw new Error('同步文件夹要填一个已经存在的完整路径');
      if (dir !== s.sync.dir) forgetSynced(app.db);
      s.sync = { dir, name: String(body.sync.name ?? s.sync.name).trim().slice(0, 60) };
      rescan = true;
    }
    saveConfig(config);
    if (body.widget) wantsWidget(s) ? startWidget(port) : stopWidget();
    if (rescan) app.scanner.run();
    if ('autoPrices' in body) updatePrices();
    if (body.codexResets) app.resets.check(true).catch(() => {});
    return send(res, 200, { ok: true });
  }
  if (pathname === '/api/restart' && method === 'POST') {
    await restart();
    return send(res, 200, { ok: true });
  }
  if (pathname === '/api/quit' && method === 'POST') {
    // handover:更新时让位。悬浮窗留着不关,数据库收好尾再走
    if (body.handover === true) {
      send(res, 200, { ok: true, widget: handOverWidget() });
      setTimeout(() => { try { app.db.close(); } catch {} process.exit(0); }, 30);
      return;
    }
    send(res, 200, { ok: true });
    setTimeout(() => process.exit(0), 200);
    return;
  }
  return send(res, 404, { error: 'not found' });
}

const server = http.createServer(async (req, res) => {
  try {
    // 防 DNS 重绑定:只接受本机地址
    if (!new RegExp(`^(127\\.0\\.0\\.1|localhost):${port}$`).test(req.headers.host || '')) return send(res, 403, { error: 'bad host' });
    const url = new URL(req.url, `http://127.0.0.1:${port}`);
    if (url.pathname.startsWith('/proxy/')) {
      app.proxying++;
      res.on('close', () => { app.proxying--; });
      return await proxy(req, res, url);
    }
    if (url.pathname.startsWith('/api/')) {
      await api(req, res, url);
      if (req.method !== 'GET') bump();
      return;
    }
    if (url.pathname === '/licenses') return send(res, 200, ['LICENSE', '第三方许可.txt'].map((f) => { try { return fs.readFileSync(path.join(ROOT, f), 'utf8'); } catch { return ''; } }).join('\n\n'), 'text/plain');
    const name = url.pathname === '/' ? 'index.html' : url.pathname.slice(1);
    if (!/^(logos\/)?[\w-]+\.(html|js|css|png|ico|svg)$/.test(name)) return send(res, 404, { error: 'not found' });
    const file = path.join(WEB, name);
    if (!fs.existsSync(file)) return send(res, 404, { error: 'not found' });
    return send(res, 200, fs.readFileSync(file), MIME[path.extname(name)]);
  } catch (e) {
    console.error(e);
    if (!res.headersSent) send(res, 400, { error: e.message });
  }
});

const url = () => `http://127.0.0.1:${port}/`;

// 启动时要打开主页面:已经有窗口就用它,没有才新开
async function openMain() {
  const found = await focusMainWindow().catch(() => false);
  if (!found) openAppWindow(url());
}

async function alreadyRunning() {
  try {
    const r = await fetch(`${url()}api/ping`, { signal: AbortSignal.timeout(1500) });
    return (await r.json()).app === APP_ID;
  } catch {
    return false;
  }
}

let attempts = 0;
server.on('error', async (e) => {
  if (e.code !== 'EADDRINUSE') throw e;
  if (await alreadyRunning()) {
    if (wantOpen) await openMain();
    console.log('已经在运行:' + url());
    process.exit(0);
  }
  if (++attempts > 10) throw e;
  port++;
  server.listen(port, '127.0.0.1');
});

server.on('listening', () => {
  console.log('扣扣米 AI 额度表:' + url());
  app.quota.tick();
  setInterval(() => app.quota.tick(), 15e3);
  app.scanner.run();
  setInterval(() => app.scanner.run(), 5 * 60e3);
  app.bills.start();
  app.resets.start();
  updatePrices();
  setInterval(updatePrices, 6 * 3600e3);
  // 上次退出时网页登录窗口还开着:等它关了就去读,不用等到下一轮刷新
  for (const a of config.accounts) if (a.enabled && a.web && app.quota.get(a.id).snapshot?.web?.state === 'open') resumeWeb(a, () => app.quota.refresh(a.id, { manual: true }));
  adoptWidget(given?.widget);
  // 已经下载好的新版,趁悬浮窗还没出来先换上
  app.updater.atStart().then((leaving) => { if (!leaving && wantsWidget(config.settings)) startWidget(port); });
  app.updater.start();
  if (config.firstRun) discover(app).catch((e) => console.error('自动找账号:', e.message));
  syncAutostart(config.settings).then((changed) => changed && saveConfig(config)).catch((e) => console.error('开机启动项:', e.message));
  if (wantOpen) openMain();
});

process.on('unhandledRejection', (e) => console.error('unhandled', e));
server.listen(port, '127.0.0.1');
