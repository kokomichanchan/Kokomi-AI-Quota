// 决定扫哪些目录,并把扫描丢到后台线程
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { Worker } from 'node:worker_threads';
import { HOME, DB_PATH } from '../store.js';

export function usageSources(accounts) {
  const sources = [];
  const seen = new Set();
  const add = (source, dir, accountId) => {
    const key = `${source}|${path.resolve(dir).toLowerCase()}`;
    if (seen.has(key) || !fs.existsSync(dir)) return;
    seen.add(key);
    sources.push({ source, dir, accountId });
  };
  for (const a of accounts) {
    const dir = a.fields?.configDir;
    if (a.provider === 'claude') add('claude', dir || path.join(HOME, '.claude'), a.id);
    if (a.provider === 'codex') add('codex', dir || path.join(HOME, '.codex'), a.id);
    if (a.provider === 'antigravity') add('antigravity', path.join(dir || HOME, '.gemini'), a.id);
  }
  // 没配成账号的默认目录也统计
  add('claude', path.join(HOME, '.claude'), '');
  add('codex', path.join(HOME, '.codex'), '');
  add('antigravity', path.join(HOME, '.gemini'), '');
  add('dsh', path.join(HOME, '.dsh', 'sessions'), '');
  add('workbuddy', path.join(HOME, '.workbuddy', 'projects'), '');
  add('gemini', path.join(HOME, '.gemini', 'tmp'), '');
  add('zcode', path.join(HOME, '.zcode', 'cli', 'db', 'db.sqlite'), '');
  add('minimax', path.join(HOME, '.minimax', 'v2', 'sqlite', 'runtime-state.sqlite'), '');
  return sources;
}

export class Scanner {
  constructor(app) {
    this.app = app;
    this.state = { running: false, done: 0, total: 0, lastAt: null, warning: null };
  }

  run() {
    if (this.state.running) return;
    Object.assign(this.state, { running: true, done: 0, total: 0, warning: null });
    const { sync, machineId } = this.app.config.settings;
    const worker = new Worker(new URL('./worker.js', import.meta.url), {
      workerData: {
        dbPath: DB_PATH,
        sources: usageSources(this.app.config.accounts),
        sync: sync.dir && fs.existsSync(sync.dir) ? { dir: sync.dir, id: machineId, name: sync.name || os.hostname() } : null,
      },
    });
    if (sync.dir && !fs.existsSync(sync.dir)) this.state.warning = '同步文件夹不存在:' + sync.dir;
    worker.on('message', (m) => {
      if (m.type === 'warn') this.state.warning = m.message;
      else Object.assign(this.state, { done: m.done, total: m.total });
    });
    const end = () => Object.assign(this.state, { running: false, lastAt: Date.now() });
    worker.on('error', (e) => { this.state.warning = e.message; end(); });
    worker.on('exit', end);
  }
}
