// 单独一份 Edge 配置,和用户平时用的浏览器分开。
// 登录:开一个普通窗口,账号密码由用户自己输,本工具不接管这个窗口。
// 读数:用同一份配置无界面打开页面,经调试管道接住页面自己收到的数据;不读 Cookie,也不开调试端口。
import fs from 'node:fs';
import path from 'node:path';
import { spawn } from 'node:child_process';

// 别让新配置自动登录 Edge、同步收藏和密码,也别在关掉窗口后赖在后台
const QUIET = ['--no-first-run', '--no-default-browser-check', '--disable-sync', '--disable-features=msImplicitSignin', '--disable-background-mode'];

export function findBrowser() {
  if (process.env.AIQ_BROWSER) return process.env.AIQ_BROWSER;
  return [process.env['ProgramFiles(x86)'], process.env.ProgramFiles]
    .filter(Boolean)
    .map((root) => path.join(root, 'Microsoft', 'Edge', 'Application', 'msedge.exe'))
    .find((file) => fs.existsSync(file)) || null;
}

/** 这份配置是不是正被一个浏览器开着(Chromium 运行时独占 lockfile) */
export function profileBusy(dir) {
  try {
    fs.closeSync(fs.openSync(path.join(dir, 'lockfile'), 'r+'));
    return false;
  } catch (e) {
    return e.code !== 'ENOENT';
  }
}

export function openWindow(dir, url) {
  const browser = findBrowser();
  if (!browser) throw new Error('没找到 Edge 浏览器');
  fs.mkdirSync(dir, { recursive: true });
  const child = spawn(browser, [`--user-data-dir=${dir}`, ...QUIET, '--new-window', url], { detached: true, stdio: 'ignore' });
  child.unref();
  return child;
}

const sleep = (ms) => new Promise((resolve) => setTimeout(resolve, ms));

const signing = new Set(); // 登录窗口开着(或正要开)的配置:这时后台不能碰它
export const signingIn = (dir) => signing.has(dir);
export const anySigningIn = () => signing.size > 0;

/** 登录窗口还开着时后台重启过:接着等它关掉,再回调 */
export async function awaitSignIn(dir, onClose) {
  signing.add(dir);
  while (profileBusy(dir)) await sleep(1500);
  signing.delete(dir);
  onClose();
}

/** 开登录窗口,关掉后回调。opened(进程):窗口开出来以后要做的事 */
export async function signIn(dir, url, onClose, opened) {
  const already = signing.has(dir);
  signing.add(dir);
  try {
    // 后台可能正在读这份配置:等它读完再开窗口,否则窗口会并进那个看不见的进程里
    for (let i = 0; !already && i < 90 && profileBusy(dir); i++) await sleep(500);
    const child = openWindow(dir, url);
    child.on('exit', () => {
      signing.delete(dir);
      onClose();
    });
    if (!already) opened?.(child);
  } catch (e) {
    if (!already) signing.delete(dir);
    throw e;
  }
}

/** 调试管道:一条消息一个 JSON,用 \0 分隔 */
function connect(child) {
  const [, , , input, output] = child.stdio;
  const pending = new Map();
  const listeners = [];
  let seq = 0;
  let buffer = '';
  let closed = false;
  const fail = () => {
    closed = true;
    for (const p of pending.values()) p.reject(new Error('浏览器提前退出了'));
    pending.clear();
  };
  output.setEncoding('utf8');
  output.on('data', (chunk) => {
    buffer += chunk;
    for (let end = buffer.indexOf('\0'); end >= 0; end = buffer.indexOf('\0')) {
      const message = JSON.parse(buffer.slice(0, end));
      buffer = buffer.slice(end + 1);
      if (!message.id) { listeners.forEach((f) => f(message)); continue; }
      const p = pending.get(message.id);
      pending.delete(message.id);
      if (message.error) p?.reject(new Error(message.error.message));
      else p?.resolve(message.result);
    }
  });
  input.on('error', fail);
  output.on('error', fail);
  child.on('exit', fail);
  child.on('error', fail);
  return {
    on: (f) => listeners.push(f),
    send(method, params = {}, sessionId) {
      if (closed) return Promise.reject(new Error('浏览器提前退出了'));
      return new Promise((resolve, reject) => {
        const id = ++seq;
        pending.set(id, { resolve, reject });
        input.write(`${JSON.stringify({ id, method, params, sessionId })}\0`);
      });
    },
  };
}

/**
 * 无界面打开 url。wanted(URL) 挑出要看的请求,parse(正文) 认出想要的数据就返回它。
 * 返回 { value, host, text, account, signIn, requests };value 为 null 表示页面没给出认得的数据。
 * stop(页面) 为真就不用再等了(比如看得出没登录)。signIn 是“登录”按钮的选择器。
 * nudge:数据要点一下页面才有时,在页面里执行的一段脚本,返回 true 表示点到了。settleMs:数据到了以后至少等到第几毫秒。
 */
const GOOGLE_SIGN_IN = 'a[href^="https://accounts.google.com/ServiceLogin"]';
export async function readPage(dir, url, { wanted, parse, stop, nudge, signIn: button = GOOGLE_SIGN_IN, settleMs = 6000, args = [], waitMs = 25000 }) {
  const browser = findBrowser();
  const child = spawn(browser, ['--headless=new', `--user-data-dir=${dir}`, ...QUIET, ...args, '--mute-audio', '--remote-debugging-pipe', 'about:blank'],
    { stdio: ['ignore', 'ignore', 'ignore', 'pipe', 'pipe'], windowsHide: true });
  const exited = new Promise((resolve) => { child.on('exit', resolve); child.on('error', resolve); });
  const guard = setTimeout(() => child.kill(), waitMs + 30000);
  const cdp = connect(child);
  try {
    const { targetId } = await cdp.send('Target.createTarget', { url: 'about:blank' });
    const { sessionId } = await cdp.send('Target.attachToTarget', { targetId, flatten: true });
    let value = null;
    const matched = new Set();
    const requests = [];
    cdp.on(async (m) => {
      if (m.sessionId !== sessionId) return;
      if (m.method === 'Network.responseReceived') {
        let at;
        try { at = new URL(m.params.response.url); } catch { return; }
        if (m.params.type === 'XHR' || m.params.type === 'Fetch') requests.push(`${m.params.response.status} ${at.host}${at.pathname} ${at.searchParams.get('rpcids') || ''}`.trim());
        if (wanted(at)) matched.add(m.params.requestId);
      }
      if (m.method === 'Network.loadingFinished' && matched.has(m.params.requestId)) {
        try {
          const res = await cdp.send('Network.getResponseBody', { requestId: m.params.requestId }, sessionId);
          value = parse(res.base64Encoded ? Buffer.from(res.body, 'base64').toString('utf8') : res.body) || value;
        } catch {} // 页面跳走了,这条读不到
      }
    });
    await cdp.send('Network.enable', {}, sessionId);
    await cdp.send('Page.navigate', { url }, sessionId);
    const look = async () => {
      const result = await cdp.send('Runtime.evaluate', {
        returnByValue: true,
        expression: 'JSON.stringify({ host: location.host, text: (document.body?.innerText || "").slice(0, 6000), account: document.querySelector(\'[aria-label*="@"]\')?.getAttribute("aria-label") || "", signIn: !!document.querySelector(' + JSON.stringify(button) + ') })',
      }, sessionId);
      return JSON.parse(result.result.value);
    };
    let page = { host: '', text: '', account: '', signIn: false };
    let nudged = !nudge;
    for (const start = Date.now(); Date.now() - start < waitMs;) {
      await sleep(1000);
      try { page = await look(); } catch {} // 正在跳转
      if (!nudged && !value) {
        try { nudged = (await cdp.send('Runtime.evaluate', { returnByValue: true, expression: nudge }, sessionId)).result.value === true; } catch {}
      }
      // 头几秒页面可能还没画完:数据到了也再等等账号名,看着像没登录也别太早下结论
      if (value ? page.account || Date.now() - start > settleMs : Date.now() - start > 4000 && stop?.(page)) break;
    }
    return { value, ...page, requests, nudged };
  } finally {
    cdp.send('Browser.close').catch(() => {});
    await Promise.race([exited, sleep(5000)]);
    child.kill();
    clearTimeout(guard);
  }
}
