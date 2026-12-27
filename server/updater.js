// 自动更新:查新版 → 下载 → 核对校验码 → 放到旁边 → 找个不打扰人的时候换上(换的过程在 swap.js)。
// 只向 GitHub / Gitee 的公开发布页发一个普通的查询,不带任何用户信息。
import fs from 'node:fs';
import path from 'node:path';
import { spawn } from 'node:child_process';
import { createHash } from 'node:crypto';
import { DATA_DIR } from './store.js';
import { cleanEnv, run } from './exec.js';
import { unzip } from './zip.js';
import { ROOT, VERSION, INSTALL, compareVersions, widgetPrint } from './place.js';

export const REPO = { github: 'kokomichanchan/Kokomi-AI-Quota', gitee: 'kokomichan/Kokomi-AI-Quota' };
const PACK = (v) => `Kokomi-AI-Quota-Update-v${v}.zip`;
const LIMIT = 40 * 1024 * 1024;
const MIN = 60e3;
const HOUR = 60 * MIN;
const STATE = path.join(DATA_DIR, 'update.json');
export const RESULT = path.join(DATA_DIR, 'update-result.json'); // swap.js 写的:上一次换版本成没成
const LOG = path.join(DATA_DIR, 'update.log');

// 测试用:换成本机的假发布页。只认本机地址
const FAKE = /^http:\/\/127\.0\.0\.1:\d+$/.exec(process.env.AIQ_UPDATE_FROM || '')?.[0];
// 国内多半连不上 GitHub,按系统时区认,先问 Gitee
export const inChina = (zone) => /^(?:Asia\/(?:Shanghai|Urumqi|Chongqing|Harbin|Kashgar)|PRC)$/.test(zone || '');
const HOME = inChina(Intl.DateTimeFormat().resolvedOptions().timeZone) ? 'Gitee' : 'GitHub';
const SOURCES = [
  { name: 'GitHub', api: `${FAKE || 'https://api.github.com'}/repos/${REPO.github}/releases/latest`, page: `https://github.com/${REPO.github}/releases` },
  { name: 'Gitee', api: `${FAKE || 'https://gitee.com'}/api/v5/repos/${REPO.gitee}/releases/latest`, page: `https://gitee.com/${REPO.gitee}/releases`,
    spare: `${FAKE ? `${FAKE}/Gitee` : `https://gitee.com/${REPO.gitee}/releases`}/latest`, read: fromGiteePage },
].sort((a, b) => (b.name === HOME) - (a.name === HOME));
export const PAGE = SOURCES[0].page;
const fileUrl = (source, tag, name) => `${FAKE ? `${FAKE}/${source.name}` : source.page}/download/${tag}/${name}`;
const HURRY = FAKE ? Number(process.env.AIQ_UPDATE_EVERY) || 0 : 0; // 测试时不等那么久
const QUIET = HURRY ? 1500 : MIN; // 页面多久没人动才算没在用
const allowed = (url) => {
  const { protocol, hostname, origin } = new URL(url);
  if (FAKE && origin === FAKE) return true;
  return protocol === 'https:' && /(^|\.)(github\.com|githubusercontent\.com|gitee\.com)$/.test(hostname);
};

const readJson = (file) => { try { return JSON.parse(fs.readFileSync(file, 'utf8')); } catch { return null; } };

/** 发布说明里和这个文件写在同一行的校验码(Gitee 的接口不给校验码) */
function shaInNotes(notes, name) {
  const line = notes.split(/\r?\n/).find((l) => l.includes(name) && /(?<![0-9a-f])[0-9a-f]{64}(?![0-9a-f])/i.test(l));
  return line ? /(?<![0-9a-f])[0-9a-f]{64}(?![0-9a-f])/i.exec(line)[0].toLowerCase() : '';
}

/** Gitee 发布页自己用的数据,换成和接口一样的写法 */
function fromGiteePage(data) {
  const { tag, release } = data?.release || {};
  return { tag_name: tag?.name, body: release?.description, assets: (release?.attach_files || []).map((f) => ({ name: f.name })) };
}

async function ask(url, waitMs) {
  const res = await fetch(url, { headers: { 'User-Agent': 'Kokomi-AI-Quota', Accept: 'application/json' }, signal: AbortSignal.timeout(waitMs) });
  if (res.status === 404) return null;
  if (!res.ok) throw new Error(`HTTP ${res.status}`);
  return res.json().catch(() => { throw new Error('返回的内容看不懂'); });
}

/** 一个来源上的最新版;还没发布过返回 null,连不上就抛错 */
async function latestFrom(source, waitMs) {
  let release;
  try { release = await ask(source.api, waitMs); } catch (e) {
    if (!source.spare || !/^HTTP|看不懂/.test(e.message)) throw e;
    release = await ask(source.spare, waitMs); // Gitee 的接口按 IP 限次数,常常 403;发布页不限
    release &&= source.read(release);
  }
  if (release === null) return null;
  const tag = String(release.tag_name || '');
  const version = /^v(\d+\.\d{2})$/.exec(tag)?.[1];
  if (!version) throw new Error('返回的内容看不懂');
  const notes = String(release.body || '');
  const name = PACK(version);
  const asset = (release.assets || []).find((a) => a.name === name);
  const sha = /^sha256:([0-9a-f]{64})$/i.exec(asset?.digest || '')?.[1]?.toLowerCase() || shaInNotes(notes, name);
  return { version, source: source.name, page: `${source.page}/tag/${tag}`, notes: notes.slice(0, 4000), sha, urls: asset && sha ? [source, ...SOURCES.filter((s) => s !== source)].map((s) => fileUrl(s, tag, name)) : [] };
}

export async function findLatest() {
  const failures = [];
  let best = null;
  for (const source of SOURCES) {
    try {
      const found = await latestFrom(source, best ? 5000 : 12000);
      if (found && (!best || compareVersions(found.version, best.version) > 0)) best = found;
    } catch (e) { failures.push(`${source.name} ${e.name === 'TimeoutError' ? '超时' : e.cause?.code || e.message}`); }
    // GitHub 最先发布,它说了算;Gitee 可能还没传过去,没有更新的就再看一眼 GitHub
    if (best && (source.name === 'GitHub' || compareVersions(best.version, VERSION) > 0)) break;
  }
  if (best || !failures.length) return best;
  throw new Error(`查不到新版本:${failures.join(',')}`);
}

async function download(latest) {
  const failures = [];
  for (const url of latest.urls) {
    try {
      if (!allowed(url)) throw new Error('地址不对');
      const res = await fetch(url, { headers: { 'User-Agent': 'Kokomi-AI-Quota' }, signal: AbortSignal.timeout(180e3) });
      if (!res.ok) throw new Error(`HTTP ${res.status}`);
      if (!allowed(res.url)) throw new Error('被转到了别的网站');
      const parts = [];
      let size = 0;
      for await (const chunk of res.body) {
        size += chunk.length;
        if (size > LIMIT) throw new Error('文件太大');
        parts.push(chunk);
      }
      const data = Buffer.concat(parts);
      if (createHash('sha256').update(data).digest('hex') !== latest.sha) throw new Error('校验码对不上');
      return data;
    } catch (e) { failures.push(e.name === 'TimeoutError' ? '超时' : e.cause?.code || e.message); }
  }
  throw new Error(`新版下载失败:${failures.join(',')}`);
}

/** 解开到 versions\版本号。先放在临时名字下,齐了再改名,中途断电也不会留下半份 */
function unpack(data, version) {
  const target = path.join(INSTALL.versions, version);
  const part = path.join(INSTALL.versions, `.new-${version}`);
  for (const dir of [part, target]) fs.rmSync(dir, { recursive: true, force: true });
  for (const { name, data: content } of unzip(data)) {
    const file = path.resolve(part, name);
    if (!file.startsWith(part + path.sep)) throw new Error('更新包里有不该有的路径');
    fs.mkdirSync(path.dirname(file), { recursive: true });
    fs.writeFileSync(file, content);
  }
  const inside = readJson(path.join(part, 'release.json'));
  if (inside?.version !== version || fs.readFileSync(path.join(part, 'version.txt'), 'utf8').trim() !== version || !fs.existsSync(path.join(part, 'server', 'main.js'))) throw new Error('更新包的内容不对');
  if (compareVersions(process.versions.node, inside.node) < 0) {
    fs.rmSync(part, { recursive: true, force: true });
    return false;
  }
  fs.renameSync(part, target);
  return true;
}

export class Updater {
  constructor(app) {
    this.app = app;
    const saved = readJson(STATE) || {};
    this.latest = saved.latest || null;
    this.checkedAt = saved.checkedAt || null;
    this.manual = saved.manual || ''; // 这一版要换运行环境,只能重新下载安装包
    this.error = '';
    this.busy = ''; // check | download | swap
    this.retryAt = 0;
  }

  get mode() { return this.app.config.settings.update; }
  get newer() { return !!this.latest && compareVersions(this.latest.version, VERSION) > 0; }
  get ready() { return !!INSTALL && this.newer && fs.existsSync(path.join(INSTALL.versions, this.latest.version, 'release.json')); }
  /** 这一版试过、没换成功:不再自己去试 */
  get failed() {
    const last = readJson(RESULT);
    return last && !last.ok && last.version === this.latest?.version ? last : null;
  }

  save() {
    const { latest, checkedAt, manual } = this;
    fs.writeFileSync(STATE + '.tmp', JSON.stringify({ latest, checkedAt, manual }));
    fs.renameSync(STATE + '.tmp', STATE);
  }

  view() {
    const last = readJson(RESULT);
    return {
      version: VERSION, mode: this.mode, installed: !!INSTALL, busy: this.busy, error: this.error, checkedAt: this.checkedAt,
      latest: this.newer ? { version: this.latest.version, page: this.latest.page, notes: this.latest.notes } : null,
      ready: this.ready, manual: this.newer && (this.manual === this.latest.version || !this.latest.urls.length),
      failed: this.failed && { version: this.failed.version, reason: this.failed.reason, at: this.failed.at },
      updatedAt: last?.ok && last.version === VERSION ? last.at : null, page: PAGE,
    };
  }

  /** 选了“只提醒”:托盘说一声,同一版只说一次 */
  alerts() {
    if (this.mode !== 'ask' || !this.newer) return [];
    return [{ key: `u|${this.latest.version}`, title: `有新版 ${this.latest.version}`, body: '打开主页面,在「帮助」→「关于」里更新' }];
  }

  async check() {
    if (this.busy) return;
    this.busy = 'check';
    try {
      this.latest = await findLatest();
      this.checkedAt = Date.now();
      this.error = '';
      this.save();
    } catch (e) {
      this.error = e.message;
      this.retryAt = Date.now() + 30 * MIN; // 多半是刚开机还没连上网
    } finally { this.busy = ''; }
  }

  async fetch() {
    if (this.busy || !INSTALL || !this.newer || this.ready || !this.latest.urls.length) return;
    this.busy = 'download';
    try {
      if (!unpack(await download(this.latest), this.latest.version)) this.manual = this.latest.version;
      this.error = '';
      this.save();
    } catch (e) {
      this.error = e.message;
      this.retryAt = Date.now() + HOUR;
    } finally { this.busy = ''; }
  }

  /** 现在换会不会打断什么 */
  occupied(byHand = false) {
    const { app } = this;
    if (app.signingIn()) return '登录窗口还开着';
    if (app.proxying > 0) return '本地代理正在转发';
    if (app.scanner.state.running || app.quota.view().some((a) => a.loading)) return '正在查询';
    return !byHand && Date.now() - app.touched < QUIET ? '页面正在用' : '';
  }

  /** 悬浮窗也有改动的话,换的时候它要重开一下:等人离开几分钟再换 */
  async seen() {
    if (!this.app.widget().running || widgetPrint() === widgetPrint(path.join(INSTALL.versions, this.latest.version))) return false;
    const away = await run('powershell.exe', ['-NoProfile', '-NoLogo', '-ExecutionPolicy', 'RemoteSigned', '-File', path.join(ROOT, 'server', 'idle.ps1')], { env: cleanEnv(), timeoutMs: 20000 });
    return !(away.code === 0 && Number(away.stdout.trim()) >= 180);
  }

  async tick() {
    if (this.mode === 'off' || !INSTALL) return;
    const now = Date.now();
    if (now >= this.retryAt && now - (this.checkedAt || 0) >= 6 * HOUR) await this.check();
    if (this.mode !== 'silent' || !this.newer || this.failed || this.manual === this.latest.version) return;
    if (!this.ready && now >= this.retryAt) await this.fetch();
    if (this.ready && !this.occupied() && !await this.seen() && !this.occupied()) this.swap();
  }

  /** 换上已经下载好的新版。旧的(就是现在这个)等新的能跑了才退出;换不成时返回 false,这边照常运行 */
  swap() {
    if (this.busy || !this.ready) return Promise.resolve(false);
    this.busy = 'swap';
    const log = fs.openSync(LOG, 'w');
    const job = { root: INSTALL.root, from: VERSION, to: this.latest.version, port: this.app.port(), pid: process.pid };
    const helper = spawn(process.execPath, ['--disable-warning=ExperimentalWarning', path.join(ROOT, 'server', 'swap.js'), JSON.stringify(job)], { cwd: INSTALL.root, detached: true, windowsHide: true, stdio: ['ignore', log, log] });
    fs.closeSync(log);
    helper.unref();
    return new Promise((resolve) => {
      const back = () => { this.busy = ''; resolve(false); };
      helper.on('error', back);
      helper.on('exit', back);
    });
  }

  /** 页面上点「现在更新」 */
  async install() {
    if (!INSTALL) throw new Error('这是直接用源码运行的,不能自动更新,去发布页下载');
    await this.check();
    if (!this.newer) throw new Error(this.error || '已经是最新版了');
    if (this.failed) fs.rmSync(RESULT, { force: true });
    await this.fetch();
    if (this.manual === this.latest.version || !this.latest.urls.length) throw new Error('这一版要重新下载安装包,去发布页');
    if (!this.ready) throw new Error(this.error || '新版还没下载好');
    const why = this.occupied(true);
    if (why === '正在查询') await new Promise((done) => setTimeout(done, 8000));
    else if (why) throw new Error(`${why},过一会儿再更新`);
    this.swap();
  }

  /** 刚启动、悬浮窗还没出来的时候最适合换:这时候换没人看得见 */
  atStart() {
    return this.mode === 'silent' && this.ready && !this.failed && this.manual !== this.latest.version ? this.swap() : Promise.resolve(false);
  }

  start() {
    const go = () => this.tick().catch((e) => console.error('自动更新:', e.message));
    setTimeout(go, HURRY || 30e3).unref();
    setInterval(go, HURRY || MIN).unref();
  }
}
