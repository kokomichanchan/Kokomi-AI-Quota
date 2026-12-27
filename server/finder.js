// 在这台电脑上找一找:装了哪些 agent、登着哪些订阅、别的工具里配过哪些 API。
// 订阅直接加上(走各家官方命令行查,不读它们的登录令牌);API Key 只列出来,用户点了才加。
import fs from 'node:fs';
import path from 'node:path';
import { DatabaseSync } from 'node:sqlite';
import { HOME, saveConfig, PROBE_DIR } from './store.js';
import { cleanEnv, findBinary, run } from './exec.js';
import { addAccount } from './accounts.js';
import { shortHash } from './providers/common.js';
import { usageSources } from './usage/scanner.js';

const has = (...parts) => fs.existsSync(path.join(...parts));
const read = (...parts) => { try { return fs.readFileSync(path.join(...parts), 'utf8'); } catch { return ''; } };
const json = (text) => { try { return JSON.parse(text); } catch { return null; } };

// ---------- 订阅 ----------
/** 本机登着的订阅:[{ provider, label, fields }]。只看登录文件在不在,不打开它 */
async function subscriptions({ binaries }) {
  const found = [];
  const both = (provider, bin, home, file, env) => {
    if (!findBinary(bin, binaries[bin])) return;
    if (has(HOME, home, file)) found.push({ provider, useDefault: true });
    const other = process.env[env];
    if (other && path.resolve(other) !== path.join(HOME, home) && has(other, file)) found.push({ provider, fields: { configDir: path.resolve(other) } });
  };
  both('claude', 'claude', '.claude', '.credentials.json', 'CLAUDE_CONFIG_DIR');
  both('codex', 'codex', '.codex', 'auth.json', 'CODEX_HOME');
  const agy = findBinary('agy', binaries.agy);
  if (agy) {
    const status = await run(agy, ['login', '--status'], { env: cleanEnv(), cwd: PROBE_DIR, timeoutMs: 30000 });
    if (/[\w.+-]+@[\w-]+\.[\w.-]+/.test(status.stdout)) found.push({ provider: 'antigravity', useDefault: true });
  }
  return found;
}

const dirOf = (f) => path.resolve(f?.configDir || '.').toLowerCase();
const already = (config, s) => config.accounts.some((a) => a.provider === s.provider && !a.fields.configDir === !s.fields?.configDir && dirOf(a.fields) === dirOf(s.fields));

const loginId = (s) => `login:${s.provider}:${s.fields?.configDir ? shortHash(dirOf(s.fields)) : 'main'}`;

/** 第一次启动:把登着的订阅加进来 */
export async function discover(app) {
  for (const s of await subscriptions(app.config.settings)) {
    if (already(app.config, s)) continue;
    app.quota.refresh(addAccount(app.config, s).id);
    app.changed();
  }
  app.scanner.run();
}

// ---------- API ----------
const ENV = {
  DEEPSEEK_API_KEY: 'deepseek', OPENROUTER_API_KEY: 'openrouter', MOONSHOT_API_KEY: 'moonshot', KIMI_API_KEY: 'kimicode', SILICONFLOW_API_KEY: 'siliconflow',
  ZAI_API_KEY: 'zhipu', ZHIPUAI_API_KEY: 'zhipu', BIGMODEL_API_KEY: 'zhipu', MINIMAX_API_KEY: 'minimax',
};
const HOSTS = [
  [/(^|\.)deepseek\.com$/, 'deepseek'], [/(^|\.)openrouter\.ai$/, 'openrouter'], [/(^|\.)siliconflow\.(cn|com)$/, 'siliconflow'], [/(^|\.)kimi\.com$/, 'kimicode'],
  [/(^|\.)moonshot\.cn$/, 'moonshot', 'cn'], [/(^|\.)moonshot\.ai$/, 'moonshot', 'global'], [/(^|\.)bigmodel\.cn$/, 'zhipu', 'cn'], [/(^|\.)z\.ai$/, 'zhipu', 'global'],
  [/(^|\.)minimaxi\.com$/, 'minimax', 'cn'], [/(^|\.)minimax\.io$/, 'minimax', 'global'],
];
const OFFICIAL = /(^|\.)(openai\.com|anthropic\.com|googleapis\.com|chatgpt\.com|azure\.com|amazonaws\.com)$/; // 没有查余额的接口

/** 一个地址该用哪种平台查;查不了的返回 null */
function byAddress(url) {
  let u;
  try { u = new URL(url); } catch { return null; }
  const host = u.hostname;
  if (!/^https?:$/.test(u.protocol) || OFFICIAL.test(host) || /^(localhost|127\.|0\.0\.0\.0|\[|10\.|192\.168\.)/.test(host)) return null;
  const known = HOSTS.find(([re]) => re.test(host));
  return known ? { provider: known[1], fields: known[2] ? { region: known[2] } : {} } : { provider: 'newapi', fields: { baseUrl: u.origin }, host };
}

/** Codex 配置(TOML)里的 [model_providers.xx]:地址和 Key 所在的环境变量 */
function tomlProviders(text) {
  const list = [];
  let current = null;
  for (const line of text.split(/\r?\n/)) {
    const section = /^\s*\[(.+?)\]\s*(#.*)?$/.exec(line);
    if (section) { current = /^model_providers\./.test(section[1]) ? {} : null; if (current) list.push(current); continue; }
    const pair = current && /^\s*(base_url|env_key|name)\s*=\s*["'](.*?)["']/.exec(line);
    if (pair) current[pair[1]] = pair[2];
  }
  return list;
}

const claudeEnv = (settings) => ({ url: settings?.env?.ANTHROPIC_BASE_URL, key: settings?.env?.ANTHROPIC_AUTH_TOKEN || settings?.env?.ANTHROPIC_API_KEY });

/** 别的工具里配过的 API:[{ provider, fields, from, name }],fields 里带着 Key,只在内存里用 */
function apiKeys() {
  const found = [];
  const put = (url, key, from, name = '') => {
    const kind = url && byAddress(url);
    if (!kind) return;
    if (key?.env ? process.env[key.env] : key) found.push({ provider: kind.provider, fields: { ...kind.fields, ...key.env ? { envKey: key.env } : { apiKey: key } }, from, name: name || kind.host || '' });
  };
  for (const [name, provider] of Object.entries(ENV)) if (process.env[name]) found.push({ provider, fields: { envKey: name }, from: `环境变量 ${name}`, name: '' });
  const claude = claudeEnv(json(read(HOME, '.claude', 'settings.json')));
  put(claude.url, claude.key, 'Claude Code 的设置');
  for (const p of tomlProviders(read(HOME, '.codex', 'config.toml'))) put(p.base_url, p.env_key && { env: p.env_key }, 'Codex 的设置', p.name);
  // CC Switch 存的各套配置
  const store = path.join(HOME, '.cc-switch', 'cc-switch.db');
  if (fs.existsSync(store)) {
    let db;
    try {
      db = new DatabaseSync(store, { readOnly: true });
      for (const row of db.prepare("SELECT app_type, name, settings_config FROM providers WHERE app_type IN ('claude','codex')").all()) {
        const settings = json(row.settings_config);
        if (row.app_type === 'claude') { const c = claudeEnv(settings); put(c.url, c.key, 'CC Switch', row.name); }
        else for (const p of tomlProviders(String(settings?.config || ''))) put(p.base_url, settings?.auth?.OPENAI_API_KEY, 'CC Switch', row.name);
      }
    } catch (e) { console.error('读 CC Switch 的配置:', e.message); } finally { try { db?.close(); } catch {} }
  }
  // OpenCode 登记的 API(登录类的不看)
  const NAMES = { deepseek: 'https://api.deepseek.com', openrouter: 'https://openrouter.ai', moonshotai: 'https://api.moonshot.ai', 'moonshotai-cn': 'https://api.moonshot.cn', zhipuai: 'https://open.bigmodel.cn', zai: 'https://api.z.ai', siliconflow: 'https://api.siliconflow.cn', minimax: 'https://api.minimax.io' };
  for (const [name, entry] of Object.entries(json(read(HOME, '.local', 'share', 'opencode', 'auth.json')) || {})) if (entry?.type === 'api') put(NAMES[name], entry.key, 'OpenCode');
  return found;
}

const valueOf = (f) => String(f.apiKey || process.env[f.envKey] || '').trim();
/** 去掉重复的和已经加过的。id 是 Key 的指纹,页面上只见得到它 */
function newKeys(config) {
  const known = new Set(config.accounts.map((a) => valueOf(a.fields || {})).filter(Boolean).map(shortHash));
  const list = [];
  for (const k of apiKeys()) {
    const id = shortHash(valueOf(k.fields));
    if (!valueOf(k.fields) || known.has(id)) continue;
    known.add(id);
    list.push({ ...k, id });
  }
  return list;
}

/** 给页面看的清单,不含 Key */
export async function findOnThisPc(app) {
  const { config } = app;
  const records = Object.fromEntries(app.db.prepare("SELECT source, count(*) n FROM usage WHERE machine='' GROUP BY source").all().map((r) => [r.source, r.n]));
  const agents = [...new Set(usageSources([]).map((s) => s.source))].map((source) => ({ source, records: records[source] || 0 }));
  const logins = (await subscriptions(config.settings)).filter((s) => !already(config, s));
  return {
    agents,
    logins: logins.map((s) => ({ id: loginId(s), provider: s.provider, from: s.fields?.configDir || '本机登着的账号' })),
    keys: newKeys(config).map(({ id, provider, from, name }) => ({ id, provider, from, name })),
  };
}

/** 加上用户勾选的 */
export async function addFound(app, ids) {
  const wanted = new Set(Array.isArray(ids) ? ids : []);
  const logins = [...wanted].some((id) => id.startsWith('login:')) ? (await subscriptions(app.config.settings)).filter((s) => wanted.has(loginId(s)) && !already(app.config, s)) : [];
  const keys = newKeys(app.config).filter((k) => wanted.has(k.id)).map((k) => ({ provider: k.provider, label: k.provider === 'newapi' ? k.name : '', fields: k.fields }));
  return [...logins, ...keys].map((x) => addAccount(app.config, x).id);
}
