// DeepSeek 官网不让后台浏览器打开用量页,所以没法替用户定时去取账单。能省的是“选文件”这一步:
// 看着下载文件夹,官网导出的 usage_data_*.zip 一出现就导进来。只认这个名字,别的文件不打开,也不改动、不删除任何文件。
import fs from 'node:fs';
import path from 'node:path';
import { run } from './exec.js';
import { HOME } from './store.js';
import { readBill, saveBill } from './bill.js';
import { byType } from './providers/index.js';

const NAME = /^usage_data_\d{4}[-_]\d{1,2}.*\.zip$/i;
const EVERY = 5e3;
const LIMIT = 8 * 1024 * 1024;

/** 系统的「下载」文件夹,用户可能挪过位置 */
async function downloadsDir() {
  if (process.env.AIQ_DOWNLOADS) return process.env.AIQ_DOWNLOADS;
  if (process.platform === 'win32') {
    const reg = path.join(process.env.SystemRoot || 'C:\\Windows', 'System32', 'reg.exe');
    const { stdout } = await run(reg, ['query', 'HKCU\\Software\\Microsoft\\Windows\\CurrentVersion\\Explorer\\User Shell Folders', '/v', '{374DE290-123F-4565-9164-39C4925E467B}'], { timeoutMs: 10000 });
    const found = /REG_(?:EXPAND_)?SZ\s+(.+?)\s*$/m.exec(stdout)?.[1].replace(/%([^%]+)%/g, (all, name) => process.env[name] ?? all);
    if (found && path.isAbsolute(found)) return found;
  }
  return path.join(HOME, 'Downloads');
}

export class BillInbox {
  constructor(app) {
    this.app = app;
    this.seen = new Map(); // 看过的文件 → 大小和时间,变了才再看
    this.notes = new Map(); // 账号 → 没导成时要说的话
    this.rev = 0; // 每导一次加一,页面靠它知道该重新取卡片明细
    this.downloads = '';
    this.busy = false;
  }

  async start() {
    this.downloads = await downloadsDir().catch(() => path.join(HOME, 'Downloads'));
    await this.check();
    setInterval(() => this.check(), EVERY).unref();
  }

  accounts() { return this.app.config.accounts.filter((a) => a.enabled && byType[a.provider]?.billPage); }

  noteOf(id) { return this.notes.get(id) || ''; }

  /** 导进来了(手动或自动):以前没成的话不用再说 */
  done(id) {
    this.notes.delete(id);
    this.rev++;
    this.app.changed?.();
  }

  async check(now = Date.now()) {
    if (this.busy || !this.accounts().length) return;
    this.busy = true;
    try {
      const found = [];
      for (const dir of new Set([this.downloads, this.app.config.settings.billDir].filter(Boolean))) {
        const names = await fs.promises.readdir(dir).catch(() => []);
        for (const name of names) {
          if (!NAME.test(name)) continue;
          const file = path.join(dir, name);
          const st = await fs.promises.stat(file).catch(() => null);
          if (!st?.isFile() || !st.size || st.size > LIMIT || now - st.mtimeMs < 1500) continue; // 可能还没写完
          const mark = `${st.size}|${st.mtimeMs}`;
          if (this.seen.get(file) === mark) continue;
          this.seen.set(file, mark);
          found.push({ name, file, at: st.mtimeMs });
        }
      }
      for (const f of found.sort((a, b) => a.at - b.at)) await this.take(f);
    } finally { this.busy = false; }
  }

  /** 账单里的 Key 是打了码的,只剩尾号;和账号的 Key 尾号对得上才自动导,免得把别的号的账单算进来 */
  async take({ name, file, at }) {
    const accounts = this.accounts();
    const fail = (list, why) => { for (const a of list) this.notes.set(a.id, `「${name}」没有自动导入:${why}`); this.rev++; };
    try {
      const buf = await fs.promises.readFile(file);
      const { tails } = readBill(buf);
      const tailOf = (a) => /^Key …(.{4})$/.exec(this.app.quota.get(a.id).snapshot?.identity?.email || '')?.[1];
      const own = accounts.filter((a) => tails.has(tailOf(a)));
      if (!own.length) return fail(accounts, '里面没有这个 Key 的记录,看不出是不是这个账号的。确定是的话,把它拖到这里');
      for (const a of own) { saveBill(this.app.db, a.id, buf, at); this.done(a.id); }
    } catch (e) { fail(accounts, e.message); }
  }
}
