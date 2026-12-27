// 哪个账号的 AI 正在这台电脑上干活。只看会话状态、文件名和修改时间,不看对话内容,也不碰登录凭据。
// Claude 会话状态文件和 Codex 记录结尾的判断办法参考 OpenTokenUsage(MIT)
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { HOME } from './store.js';

const TTL = 3000;
const CODEX_BUSY = 10 * 60e3; // 一轮里这么久没写过一行,当成卡住或被关掉了(跑长命令时什么都不写)
const CODEX_DAYS = 7; // 接着聊旧对话时写的是当天开的那个文件,所以往前多看几天
const AG_BUSY = 60e3;

const names = (dir) => { try { return fs.readdirSync(dir); } catch { return []; } };
const stat = (file) => { try { return fs.statSync(file); } catch { return null; } };
const json = (file) => { try { return JSON.parse(fs.readFileSync(file, 'utf8')); } catch { return null; } };
const alive = (pid) => { try { process.kill(pid, 0); return true; } catch (e) { return e.code === 'EPERM'; } };

/** 桌面版 Claude 按账号编号分文件夹存会话:claude-code-sessions/<账号>/<组织>/local_….json */
function desktopRoots() {
  const local = process.env.LOCALAPPDATA || path.join(HOME, 'AppData', 'Local');
  const roaming = process.env.APPDATA || path.join(HOME, 'AppData', 'Roaming');
  return [
    ...names(path.join(local, 'Claude-Data')).map((d) => path.join(local, 'Claude-Data', d)),
    path.join(roaming, 'Claude'),
    ...names(path.join(local, 'Packages')).filter((d) => /^claude_/i.test(d)).map((d) => path.join(local, 'Packages', d, 'LocalCache', 'Roaming', 'Claude')),
    path.join(HOME, 'Library', 'Application Support', 'Claude'),
  ].map((d) => path.join(d, 'claude-code-sessions')).filter((d) => fs.existsSync(d));
}

/** 记录最后几行:这一轮结束了没有 */
function codexFinished(file, size) {
  const length = Math.min(size, 128 * 1024);
  const buffer = Buffer.alloc(length);
  const fd = fs.openSync(file, 'r');
  try { fs.readSync(fd, buffer, 0, length, size - length); } finally { fs.closeSync(fd); }
  for (const line of buffer.toString('utf8').split('\n').reverse()) {
    let p;
    try { p = JSON.parse(line).payload; } catch { continue; }
    if (!p) continue;
    if (['task_complete', 'turn_aborted'].includes(p.type) || p.phase === 'final_answer') return true;
    if (['task_started', 'user_message', 'agent_reasoning', 'reasoning', 'function_call', 'custom_tool_call'].includes(p.type)) return false;
  }
  return false;
}

export class Activity {
  constructor(app) {
    this.app = app;
    this.at = 0;
    this.found = {};
    this.owners = new Map(); // 桌面版会话 → 账号编号
    this.logins = new Map(); // 配置目录 → { at, uuid }
    this.ends = new Map(); // Codex 记录 → { sign, finished }
  }

  /** { busy, waiting }:各有几个会话;都没有就是 null */
  of(accountId, now = Date.now()) {
    if (now - this.at >= TTL || now < this.at) {
      this.at = now;
      try { this.found = this.#read(now); } catch (e) { this.found = {}; console.error('看运行状态出错', e.message); }
    }
    return this.found[accountId] || null;
  }

  #read(now) {
    const found = {};
    const add = (id, what, count = 1) => { if (id && count) (found[id] ||= { busy: 0, waiting: 0 })[what] += count; };
    const accounts = this.app.config.accounts.filter((a) => a.enabled);
    const of = (provider) => accounts.filter((a) => a.provider === provider);
    this.#claude(of('claude'), now, add);
    for (const a of of('codex')) add(a.id, 'busy', this.#codex(a.fields?.configDir || path.join(HOME, '.codex'), now));
    for (const a of of('antigravity')) add(a.id, 'busy', this.#antigravity(path.join(a.fields?.configDir || HOME, '.gemini'), now));
    return found;
  }

  #claude(accounts, now, add) {
    const logins = accounts.map((a) => ({ id: a.id, dir: a.fields?.configDir || path.join(HOME, '.claude'), own: !!a.fields?.configDir }));
    const booted = now - os.uptime() * 1000;
    for (const dir of new Set(logins.map((l) => l.dir))) {
      for (const name of names(path.join(dir, 'sessions'))) {
        if (!/^\d+\.json$/.test(name)) continue; // 旁边的 .key 是密钥,不读
        const s = json(path.join(dir, 'sessions', name));
        const what = s?.status === 'waiting' ? 'waiting' : ['busy', 'shell'].includes(s?.status) ? 'busy' : '';
        if (!what || !(s.startedAt > booted) || !alive(s.pid)) continue; // 崩溃后留下的文件不算
        const uuid = s.entrypoint === 'claude-desktop' ? this.#ownerOf(s.hostSessionId) : '';
        // 桌面版登录的账号可能和这个目录的不一样;对得上编号就算在那个账号头上,是没加进来的账号就不标
        const login = uuid ? logins.find((l) => this.#uuidOf(l, now) === uuid) : logins.find((l) => l.dir === dir);
        add(login?.id, what);
      }
    }
  }

  #ownerOf(session) {
    if (!/^local_[\w-]+$/.test(session || '')) return '';
    if (!this.owners.has(session)) {
      let best = null;
      for (const root of desktopRoots()) for (const account of names(root)) for (const org of names(path.join(root, account))) {
        const s = stat(path.join(root, account, org, `${session}.json`));
        if (s && (!best || s.mtimeMs > best.at)) best = { at: s.mtimeMs, account };
      }
      if (!best) return ''; // 刚开的会话可能还没写出来,下次再找
      this.owners.set(session, best.account);
    }
    return this.owners.get(session);
  }

  #uuidOf(login, now) {
    const kept = this.logins.get(login.dir);
    if (kept && now - kept.at < 60e3) return kept.uuid;
    const uuid = json(login.own ? path.join(login.dir, '.claude.json') : path.join(HOME, '.claude.json'))?.oauthAccount?.accountUuid || kept?.uuid || '';
    this.logins.set(login.dir, { at: now, uuid });
    return uuid;
  }

  #codex(home, now) {
    const root = path.join(home, 'sessions');
    const days = [];
    const newest = (dir) => names(dir).filter((n) => /^\d+$/.test(n)).sort().reverse();
    for (const y of newest(root)) for (const m of days.length < CODEX_DAYS ? newest(path.join(root, y)) : []) for (const d of days.length < CODEX_DAYS ? newest(path.join(root, y, m)) : []) days.push(path.join(root, y, m, d));
    let busy = 0;
    for (const dir of days.slice(0, CODEX_DAYS)) for (const name of names(dir)) {
      if (!name.endsWith('.jsonl')) continue;
      const file = path.join(dir, name);
      const s = stat(file);
      if (!s || now - s.mtimeMs > CODEX_BUSY) continue;
      const sign = `${s.mtimeMs}|${s.size}`;
      let end = this.ends.get(file);
      if (end?.sign !== sign) this.ends.set(file, (end = { sign, finished: codexFinished(file, s.size) }));
      if (!end.finished) busy++;
    }
    return busy;
  }

  #antigravity(root, now) {
    const busy = new Set();
    for (const kind of ['antigravity', 'antigravity-cli', 'antigravity-ide']) {
      const dir = path.join(root, kind, 'conversations');
      for (const name of names(dir)) {
        if (!/\.db(-wal)?$/.test(name)) continue;
        const s = stat(path.join(dir, name));
        // 空的 -wal 只说明会话被打开过(它会一下子打开全部旧会话),在干活的才往里写
        if (s?.size && now - s.mtimeMs < AG_BUSY) busy.add(name.replace(/-wal$/, ''));
      }
    }
    return busy.size;
  }
}
