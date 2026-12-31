// 数据目录、配置文件、SQLite
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { DatabaseSync } from 'node:sqlite';
import { BRAND } from './skins.js';

export const HOME = os.homedir();
export const DATA_DIR = process.env.AIQ_HOME || path.join(HOME, '.ai-quota');
export const ACCOUNTS_DIR = path.join(DATA_DIR, 'accounts');
export const PROBE_DIR = path.join(DATA_DIR, 'probe');
export const DB_PATH = path.join(DATA_DIR, 'data.db');
export const CONFIG_PATH = path.join(DATA_DIR, 'config.json');
export const NO_HOOKS_PATH = path.join(PROBE_DIR, 'no-hooks.json');

export const DEFAULT_SETTINGS = {
  port: 47831,
  refreshEvery: 15, // 所有账号一起自动刷新的间隔(分钟)
  display: 'remaining', // remaining | used
  notify: true,
  maskEmail: false, // 截图分享时可以打开
  autoPrices: true, // 每天从 GitHub 下载一次公开价目表
  codexResets: true, // 加了 Codex 账号时,从 tibosay.com 看有没有临时重置的消息
  notifyAt: 90,
  theme: 'auto',
  barColors: { ...BRAND }, // 额度条颜色 { 平台: '#rrggbb' };没写的就是默认蓝。快用完时的黄和红不受影响
  widget: { window: true, tray: true, topmost: false, skin: 'solid', clear: {}, opacity: 90, zoom: 100, recall: 0, title: '', strip: true, stripSide: 'right', stripSkip: [] }, // 桌面悬浮窗、托盘图标和任务栏额度(仅 Windows)
  autostart: true, // 开机自动启动(仅 Windows)
  update: 'silent', // 有新版时:silent 自己悄悄换上 | ask 只提醒 | off 不查
  welcome: false, // 第一次启动后显示“在这台电脑上找到了什么”,看过就关
  autostartFor: '', // 启动项是给哪个目录建的:用来发现它被手动删了,或者文件夹挪了位置
  binaries: { claude: '', codex: '', agy: '' },
  machineId: '', // 第一次启动时生成,同步时用来区分电脑
  sync: { dir: '', name: '' },
  billDir: '', // 官网账单还会下载到哪里;系统的「下载」文件夹总是看着的
  proxy: {
    enabled: false,
    upstreams: [
      { name: 'deepseek', url: 'https://api.deepseek.com' },
      { name: 'openai', url: 'https://api.openai.com' },
      { name: 'anthropic', url: 'https://api.anthropic.com' },
    ],
  },
};

export function ensureDirs() {
  for (const d of [DATA_DIR, ACCOUNTS_DIR, PROBE_DIR]) fs.mkdirSync(d, { recursive: true });
  if (!fs.existsSync(NO_HOOKS_PATH)) fs.writeFileSync(NO_HOOKS_PATH, '{"disableAllHooks":true}');
}

export function loadConfig() {
  let raw = null;
  try {
    raw = JSON.parse(fs.readFileSync(CONFIG_PATH, 'utf8'));
  } catch (e) {
    if (e.code !== 'ENOENT') {
      // 配置损坏时留一份备份,避免直接覆盖
      try { fs.copyFileSync(CONFIG_PATH, CONFIG_PATH + '.broken-' + Date.now()); } catch {}
    }
  }
  const s = raw?.settings || {};
  return {
    firstRun: !raw,
    settings: {
      ...DEFAULT_SETTINGS,
      ...s,
      refreshMinutes: undefined, // 旧版各家分开的间隔,不再使用
      binaries: { ...DEFAULT_SETTINGS.binaries, ...s.binaries },
      sync: { ...DEFAULT_SETTINGS.sync, ...s.sync },
      proxy: { ...DEFAULT_SETTINGS.proxy, ...s.proxy },
      widget: { ...DEFAULT_SETTINGS.widget, ...s.widget },
    },
    accounts: Array.isArray(raw?.accounts) ? raw.accounts : [],
  };
}

export function saveConfig(cfg) {
  const tmp = CONFIG_PATH + '.tmp';
  fs.writeFileSync(tmp, JSON.stringify({ settings: cfg.settings, accounts: cfg.accounts }, null, 2));
  fs.renameSync(tmp, CONFIG_PATH);
}

const SCHEMA = `
CREATE TABLE IF NOT EXISTS snapshots(account_id TEXT PRIMARY KEY, data TEXT, fetched_at INTEGER);
CREATE TABLE IF NOT EXISTS holds(account_id TEXT PRIMARY KEY, until INTEGER, failures INTEGER, message TEXT);
CREATE TABLE IF NOT EXISTS spent(account_id TEXT, balance_id TEXT, total REAL, fresh INTEGER, PRIMARY KEY(account_id, balance_id));
CREATE TABLE IF NOT EXISTS pace(account_id TEXT PRIMARY KEY, slow INTEGER, calm INTEGER);
CREATE TABLE IF NOT EXISTS history(account_id TEXT, window_id TEXT, ts INTEGER, used REAL, resets_at INTEGER);
CREATE INDEX IF NOT EXISTS history_idx ON history(account_id, window_id, ts);
CREATE TABLE IF NOT EXISTS usage(
  key TEXT PRIMARY KEY, source TEXT, account_id TEXT, ts INTEGER, model TEXT, project TEXT, session TEXT,
  input INTEGER, cache_write INTEGER, cache_write_1h INTEGER, cache_read INTEGER, output INTEGER,
  reasoning INTEGER, fast INTEGER);
CREATE INDEX IF NOT EXISTS usage_ts ON usage(ts);
CREATE TABLE IF NOT EXISTS bill(account_id TEXT, day TEXT, model TEXT, currency TEXT, cost REAL, hit INTEGER, miss INTEGER, output INTEGER, requests INTEGER);
CREATE INDEX IF NOT EXISTS bill_idx ON bill(account_id, day);
CREATE TABLE IF NOT EXISTS bill_days(account_id TEXT, day TEXT, until INTEGER, taken INTEGER, PRIMARY KEY(account_id, day));
CREATE TABLE IF NOT EXISTS files(path TEXT PRIMARY KEY, size INTEGER, mtime INTEGER, offset INTEGER, state TEXT);
`;

// 扫描、同步、代理三处都用它写用量。同一个请求(同一个 key)再次写入时取较大的值;
// 先被代理记下、后来又在日志里读到的,归属信息以日志为准
export const USAGE_UPSERT = `
INSERT INTO usage(key,source,account_id,ts,model,project,session,input,cache_write,cache_write_1h,cache_read,output,reasoning,fast,ms,ttft,machine)
VALUES(?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?)
ON CONFLICT(key) DO UPDATE SET
  input=max(input,excluded.input), cache_write=max(cache_write,excluded.cache_write),
  cache_write_1h=max(cache_write_1h,excluded.cache_write_1h), cache_read=max(cache_read,excluded.cache_read),
  output=max(output,excluded.output), reasoning=max(reasoning,excluded.reasoning), fast=max(fast,excluded.fast),
  ms=CASE WHEN source='proxy' AND ms>0 THEN ms ELSE max(ms,excluded.ms) END, ttft=max(ttft,excluded.ttft),
  source=CASE WHEN source='proxy' THEN excluded.source ELSE source END,
  account_id=CASE WHEN source='proxy' THEN excluded.account_id ELSE account_id END,
  project=CASE WHEN source='proxy' THEN excluded.project ELSE project END,
  session=CASE WHEN source='proxy' THEN excluded.session ELSE session END,
  model=CASE WHEN source='proxy' THEN excluded.model ELSE model END,
  ts=CASE WHEN source='proxy' THEN excluded.ts ELSE ts END,
  machine=CASE WHEN machine='' OR excluded.machine='' THEN '' ELSE excluded.machine END`;

// 表结构和统计口径的升级。口径变了就丢掉那个来源的旧记录,下次扫描从日志重建
function migrate(db) {
  const version = () => db.prepare('PRAGMA user_version').get().user_version;
  if (version() >= 3) return;
  db.exec('BEGIN IMMEDIATE');
  try {
    if (version() < 2) {
      db.exec(`DELETE FROM usage WHERE source='codex';
        DELETE FROM files WHERE path LIKE '%rollout-%.jsonl%'`);
    }
    if (version() < 3) {
      // ms:整次请求耗时;ttft:首字延迟;machine:从别的电脑同步来的记录填那台的名字,本机的为空
      db.exec(`ALTER TABLE usage ADD COLUMN ms INTEGER NOT NULL DEFAULT 0;
        ALTER TABLE usage ADD COLUMN ttft INTEGER NOT NULL DEFAULT 0;
        ALTER TABLE usage ADD COLUMN machine TEXT NOT NULL DEFAULT ''`);
    }
    db.exec('PRAGMA user_version=3; COMMIT');
  } catch (e) {
    db.exec('ROLLBACK');
    throw e;
  }
}

export function openDb(file = DB_PATH) {
  const db = new DatabaseSync(file);
  db.exec('PRAGMA busy_timeout=8000; PRAGMA journal_mode=WAL; PRAGMA synchronous=NORMAL;');
  db.exec(SCHEMA);
  migrate(db);
  return db;
}
